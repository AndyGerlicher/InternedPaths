using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Unicode;
using InternedPaths.Internal;

namespace InternedPaths;

/// <summary>
/// Path syntax and normalization rules used by a <see cref="PathTable"/>.
/// </summary>
public enum PathStyle
{
    /// <summary>
    /// Drive (<c>C:\</c>) and UNC (<c>\\server\share\</c>) roots; both <c>\</c> and <c>/</c> separate components.
    /// </summary>
    Windows,

    /// <summary>
    /// A single <c>/</c> root; only <c>/</c> separates components and <c>\</c> is an ordinary character.
    /// </summary>
    Unix,
}

/// <summary>
/// Thread-safe, append-only table of normalized absolute paths.
/// </summary>
/// <remarks>
/// <para>
/// Every path is a node holding its parent node and its final component (an interned atom), so paths share
/// all common prefixes. A path is identified by a 4-byte <see cref="PathId"/>: equality is an integer
/// comparison, the parent, depth and length are O(1), and ancestry checks walk only the depth difference.
/// </para>
/// <para>
/// Normalization is purely lexical: separators are canonicalized, repeated separators and <c>.</c> segments
/// are removed, <c>..</c> segments are resolved (never above the root), and trailing separators are dropped.
/// The file system is never consulted, so symbolic links are not resolved.
/// </para>
/// <para>
/// All members are thread-safe. Lookups of existing paths are lock-free; inserting a new component or node
/// takes a short lock. Paths are never removed.
/// </para>
/// </remarks>
public sealed class PathTable
{
    private const int MaxStackSegments = 64;

    private static readonly SearchValues<char> s_windowsSeparators = SearchValues.Create(@"\/");
    private static readonly SearchValues<char> s_unixSeparators = SearchValues.Create("/");
    private static readonly SearchValues<char> s_windowsInvalidChars = SearchValues.Create(
        "\0\u0001\u0002\u0003\u0004\u0005\u0006\u0007\u0008\u0009\u000A\u000B\u000C\u000D\u000E\u000F" +
        "\u0010\u0011\u0012\u0013\u0014\u0015\u0016\u0017\u0018\u0019\u001A\u001B\u001C\u001D\u001E\u001F" +
        "\"*:<>?|");
    private static readonly SearchValues<char> s_unixInvalidChars = SearchValues.Create("\0");

    private struct Node
    {
        public int Parent;
        public int Atom;

        /// <summary>Depth in the low 16 bits; expanded length in characters in the high 16 bits.</summary>
        private int _depthAndLength;

        /// <summary>Most recently added child; written with release semantics.</summary>
        public int FirstChild;

        /// <summary>Next older sibling; immutable once the node is published.</summary>
        public int NextSibling;

        public Node(int parent, int atom, int depth, int length, int nextSibling)
        {
            Parent = parent;
            Atom = atom;
            _depthAndLength = depth | (length << 16);
            NextSibling = nextSibling;
        }

        public readonly int Depth => _depthAndLength & 0xFFFF;

        /// <summary>Expanded length in characters, cached so formatting needs a single pass.</summary>
        public readonly int Length => _depthAndLength >>> 16;
    }

    /// <summary>
    /// Gets the maximum length of a path in characters. This exceeds the Windows limit of 32,767 and Linux's PATH_MAX.
    /// </summary>
    public const int MaxPathLength = ushort.MaxValue;

    // Node 0 is a sentinel: the parent of every root. 2^11 nodes * 20 bytes keeps chunks off the large object heap.
    private readonly ChunkedList<Node> _nodes = new(chunkShift: 11);
    private readonly HashIndex _index = new();
    private readonly AtomTable _atoms;
    private readonly Lock _writeLock = new();
    private readonly SearchValues<char> _separators;
    private readonly SearchValues<char> _invalidChars;

    // Node ids of drive roots (indexed by letter) or of "/" (index 0), so common roots skip two lookups per parse.
    private readonly int[] _rootCache = new int[26];

    /// <summary>
    /// Creates a table that uses the host operating system's path style and case sensitivity.
    /// </summary>
    public PathTable()
        : this(OperatingSystem.IsWindows() ? PathStyle.Windows : PathStyle.Unix, ignoreCase: OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
    {
    }

    /// <summary>
    /// Creates a table with the given path style and case sensitivity.
    /// </summary>
    /// <param name="style">Path syntax to parse and produce.</param>
    /// <param name="ignoreCase">
    /// Whether components that differ only by case (ordinal, invariant case mapping) are the same.
    /// The first casing inserted is the one that is preserved.
    /// </param>
    public PathTable(PathStyle style, bool ignoreCase)
    {
        if (style is not (PathStyle.Windows or PathStyle.Unix))
        {
            throw new ArgumentOutOfRangeException(nameof(style));
        }

        Style = style;
        IgnoreCase = ignoreCase;
        Separator = style == PathStyle.Windows ? '\\' : '/';
        _separators = style == PathStyle.Windows ? s_windowsSeparators : s_unixSeparators;
        _invalidChars = style == PathStyle.Windows ? s_windowsInvalidChars : s_unixInvalidChars;
        _atoms = new AtomTable(ignoreCase);
        _nodes.Add(default);
        Comparer = new PathIdComparer(this);
    }

    /// <summary>
    /// Gets the process-wide table that uses host conventions. <see cref="NormalizedPath"/> uses it by default.
    /// </summary>
    public static PathTable Default { get; } = new();

    /// <summary>Gets the path syntax this table parses and produces.</summary>
    public PathStyle Style { get; }

    /// <summary>Gets whether path components are compared ignoring case.</summary>
    public bool IgnoreCase { get; }

    /// <summary>Gets the separator used when formatting paths.</summary>
    public char Separator { get; }

    /// <summary>Gets the number of distinct paths in the table, including every prefix of an added path.</summary>
    public int Count => _nodes.Count - 1;

    /// <summary>
    /// Gets a comparer that orders paths component by component without formatting them.
    /// </summary>
    public IComparer<PathId> Comparer { get; }

    internal AtomTable Atoms => _atoms;

    /// <summary>
    /// Adds an absolute path, or finds it if it already exists.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="path"/> is not a valid absolute path.</exception>
    /// <exception cref="PathTooLongException">The normalized path is longer than <see cref="MaxPathLength"/>.</exception>
    public PathId GetOrAdd(ReadOnlySpan<char> path)
    {
        ThrowIfFailed(ResolveAbsolute(path, add: true, out int id), path);
        return new PathId(id);
    }

    /// <summary>
    /// Adds an absolute path, or finds it if it already exists.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> if <paramref name="path"/> is not a valid absolute path or is longer than <see cref="MaxPathLength"/>
    /// once normalized. Nothing is added in that case.
    /// </returns>
    public bool TryGetOrAdd(ReadOnlySpan<char> path, out PathId result)
    {
        bool success = ResolveAbsolute(path, add: true, out int id) == ParseStatus.Success;
        result = new PathId(id);
        return success;
    }

    /// <summary>
    /// Finds an absolute path without adding it or any of its prefixes.
    /// </summary>
    /// <returns><see langword="false"/> if <paramref name="path"/> is invalid or not in the table.</returns>
    public bool TryGet(ReadOnlySpan<char> path, out PathId result)
    {
        bool success = ResolveAbsolute(path, add: false, out int id) == ParseStatus.Success;
        result = new PathId(id);
        return success;
    }

    /// <summary>
    /// Resolves <paramref name="path"/> against <paramref name="basePath"/>, like <see cref="Path.GetFullPath(string, string)"/>
    /// but without consulting the file system. An absolute <paramref name="path"/> is returned as is.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="path"/> is invalid.</exception>
    /// <exception cref="PathTooLongException">The resolved path is longer than <see cref="MaxPathLength"/>.</exception>
    public PathId Combine(PathId basePath, ReadOnlySpan<char> path)
    {
        ThrowIfFailed(CombineCore(Validate(basePath), path, out int id), path);
        return new PathId(id);
    }

    /// <summary>
    /// Resolves <paramref name="path"/> against <paramref name="basePath"/>, adding the result if needed.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> if <paramref name="path"/> is invalid or the result is longer than <see cref="MaxPathLength"/>.
    /// Nothing is added in that case.
    /// </returns>
    public bool TryCombine(PathId basePath, ReadOnlySpan<char> path, out PathId result)
    {
        bool success = CombineCore(Validate(basePath), path, out int id) == ParseStatus.Success;
        result = new PathId(id);
        return success;
    }

    /// <summary>
    /// Resolves <paramref name="path"/> against <paramref name="basePath"/> like <see cref="Combine(PathId, ReadOnlySpan{char})"/>,
    /// but only finds an existing path and never adds anything. An absolute <paramref name="path"/> is looked up as is.
    /// </summary>
    /// <returns><see langword="false"/> if <paramref name="path"/> is invalid or the result is not in the table.</returns>
    public bool TryGet(PathId basePath, ReadOnlySpan<char> path, out PathId result)
    {
        bool success = CombineCore(Validate(basePath), path, out int id, add: false) == ParseStatus.Success;
        result = new PathId(id);
        return success;
    }

    /// <summary>UTF-8 counterpart of <see cref="TryGet(PathId, ReadOnlySpan{char}, out PathId)"/>.</summary>
    /// <returns><see langword="false"/> if <paramref name="utf8Path"/> is not valid UTF-8, is invalid, or the result is not in the table.</returns>
    public bool TryGet(PathId basePath, ReadOnlySpan<byte> utf8Path, out PathId result)
    {
        int start = Validate(basePath);
        using var path = new CharBuffer(stackalloc char[CharBuffer.StackLength], utf8Path.Length);
        int id = 0;
        bool success = TranscodeUtf8(utf8Path, path.Span, out int length)
            && CombineCore(start, path.Span[..length], out id, add: false) == ParseStatus.Success;
        result = new PathId(id);
        return success;
    }

    /// <summary>Adds an absolute UTF-8 path, or finds it if it already exists.</summary>
    /// <exception cref="ArgumentException"><paramref name="utf8Path"/> is not valid UTF-8 or not a valid absolute path.</exception>
    /// <exception cref="PathTooLongException">The normalized path is longer than <see cref="MaxPathLength"/>.</exception>
    public PathId GetOrAdd(ReadOnlySpan<byte> utf8Path)
    {
        using var path = new CharBuffer(stackalloc char[CharBuffer.StackLength], utf8Path.Length);
        int id = 0;
        ParseStatus status = TranscodeUtf8(utf8Path, path.Span, out int length)
            ? ResolveAbsolute(path.Span[..length], add: true, out id)
            : ParseStatus.InvalidUtf8;
        ThrowIfFailed(status, path.Span[..length]);
        return new PathId(id);
    }

    /// <summary>Adds an absolute UTF-8 path, or finds it if it already exists.</summary>
    /// <returns><see langword="false"/> if <paramref name="utf8Path"/> is not valid UTF-8, or as for <see cref="TryGetOrAdd(ReadOnlySpan{char}, out PathId)"/>.</returns>
    public bool TryGetOrAdd(ReadOnlySpan<byte> utf8Path, out PathId result)
    {
        using var path = new CharBuffer(stackalloc char[CharBuffer.StackLength], utf8Path.Length);
        int id = 0;
        bool success = TranscodeUtf8(utf8Path, path.Span, out int length)
            && ResolveAbsolute(path.Span[..length], add: true, out id) == ParseStatus.Success;
        result = new PathId(id);
        return success;
    }

    /// <summary>Finds an absolute UTF-8 path without adding it or any of its prefixes.</summary>
    /// <returns><see langword="false"/> if <paramref name="utf8Path"/> is not valid UTF-8, is invalid, or is not in the table.</returns>
    public bool TryGet(ReadOnlySpan<byte> utf8Path, out PathId result)
    {
        using var path = new CharBuffer(stackalloc char[CharBuffer.StackLength], utf8Path.Length);
        int id = 0;
        bool success = TranscodeUtf8(utf8Path, path.Span, out int length)
            && ResolveAbsolute(path.Span[..length], add: false, out id) == ParseStatus.Success;
        result = new PathId(id);
        return success;
    }

    /// <summary>Resolves a UTF-8 <paramref name="utf8Path"/> against <paramref name="basePath"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="utf8Path"/> is not valid UTF-8 or is invalid.</exception>
    /// <exception cref="PathTooLongException">The resolved path is longer than <see cref="MaxPathLength"/>.</exception>
    public PathId Combine(PathId basePath, ReadOnlySpan<byte> utf8Path)
    {
        int start = Validate(basePath);
        using var path = new CharBuffer(stackalloc char[CharBuffer.StackLength], utf8Path.Length);
        int id = 0;
        ParseStatus status = TranscodeUtf8(utf8Path, path.Span, out int length)
            ? CombineCore(start, path.Span[..length], out id)
            : ParseStatus.InvalidUtf8;
        ThrowIfFailed(status, path.Span[..length]);
        return new PathId(id);
    }

    /// <summary>Resolves a UTF-8 <paramref name="utf8Path"/> against <paramref name="basePath"/>, adding the result if needed.</summary>
    /// <returns><see langword="false"/> if <paramref name="utf8Path"/> is not valid UTF-8, or as for <see cref="TryCombine(PathId, ReadOnlySpan{char}, out PathId)"/>.</returns>
    public bool TryCombine(PathId basePath, ReadOnlySpan<byte> utf8Path, out PathId result)
    {
        int start = Validate(basePath);
        using var path = new CharBuffer(stackalloc char[CharBuffer.StackLength], utf8Path.Length);
        int id = 0;
        bool success = TranscodeUtf8(utf8Path, path.Span, out int length)
            && CombineCore(start, path.Span[..length], out id) == ParseStatus.Success;
        result = new PathId(id);
        return success;
    }

    /// <summary>
    /// Creates an inserter that resolves many paths against <paramref name="basePath"/>, reusing the directories of the
    /// previous path. It is fastest when consecutive paths share directories, as in the sorted output of
    /// <c>git ls-files</c> or a directory walk.
    /// </summary>
    public PathInserter CreateInserter(PathId basePath) => new(this, Validate(basePath));

    /// <summary>
    /// Creates a lookup that finds many paths relative to <paramref name="basePath"/> without adding anything, reusing
    /// the directories of the previous path. It is fastest when consecutive paths share directories, such as the inputs
    /// of one build step.
    /// </summary>
    public PathLookup CreateLookup(PathId basePath) => new(this, Validate(basePath));

    /// <summary>
    /// Adds a single child component under <paramref name="parent"/>, or finds it if it already exists.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="name"/> is not a single valid path component.</exception>
    /// <exception cref="PathTooLongException">The resulting path is longer than <see cref="MaxPathLength"/>.</exception>
    public PathId GetOrAddChild(PathId parent, ReadOnlySpan<char> name)
    {
        int parentIndex = Validate(parent);
        ValidateComponent(name);
        ref Node parentNode = ref _nodes[parentIndex];
        if (parentNode.Length + (parentNode.Depth > 1 ? 1 : 0) + name.Length > MaxPathLength)
        {
            ThrowPathTooLong();
        }

        return new PathId(GetOrAddChild(parentIndex, name, _atoms.ComputeHash(name)));
    }

    /// <summary>
    /// Finds a single child component under <paramref name="parent"/> without adding it.
    /// </summary>
    public bool TryGetChild(PathId parent, ReadOnlySpan<char> name, out PathId child)
    {
        int parentIndex = Validate(parent);
        int id = FindChild(parentIndex, name, _atoms.ComputeHash(name));
        child = new PathId(Math.Max(id, 0));
        return id > 0;
    }

    /// <summary>Gets the parent of a path, or <see cref="PathId.Invalid"/> for a root.</summary>
    public PathId GetParent(PathId path) => new(_nodes[Validate(path)].Parent);

    /// <summary>Gets the root of a path (for example <c>C:\</c> or <c>/</c>).</summary>
    public PathId GetRoot(PathId path) => new(GetRootIndex(Validate(path)));

    /// <summary>Gets the number of components in a path; a root has depth 1.</summary>
    public int GetDepth(PathId path) => _nodes[Validate(path)].Depth;

    /// <summary>Gets whether a path is a root.</summary>
    public bool IsRoot(PathId path) => _nodes[Validate(path)].Depth == 1;

    /// <summary>Gets the final component of a path. For a root, this is the root text (for example <c>C:\</c>).</summary>
    public PathAtom GetName(PathId path) => new(this, _nodes[Validate(path)].Atom);

    /// <summary>Gets the length of the formatted path in characters, or 0 for <see cref="PathId.Invalid"/>.</summary>
    public int GetLength(PathId path)
    {
        int id = ValidateOrInvalid(path);
        return id == 0 ? 0 : _nodes[id].Length;
    }

    /// <summary>Formats a path. Returns an empty string for <see cref="PathId.Invalid"/>.</summary>
    public string GetString(PathId path)
    {
        int id = ValidateOrInvalid(path);
        if (id == 0)
        {
            return string.Empty;
        }

        return string.Create(_nodes[id].Length, (Table: this, Id: id), static (span, state) => state.Table.WriteBackward(state.Id, 0, span));
    }

    /// <summary>Formats a path into <paramref name="destination"/>.</summary>
    /// <returns><see langword="false"/> if <paramref name="destination"/> is too small.</returns>
    public bool TryFormat(PathId path, Span<char> destination, out int charsWritten)
    {
        int length = GetLength(path);
        if (destination.Length < length)
        {
            charsWritten = 0;
            return false;
        }

        if (length > 0)
        {
            WriteBackward(path.Value, 0, destination[..length]);
        }

        charsWritten = length;
        return true;
    }

    /// <summary>Gets the length of the path formatted as UTF-8, or 0 for <see cref="PathId.Invalid"/>.</summary>
    public int GetUtf8Length(PathId path) => Utf8Length(ValidateOrInvalid(path), 0);

    /// <summary>
    /// Formats a path as UTF-8 into <paramref name="destination"/>. ASCII components are copied without transcoding.
    /// </summary>
    /// <returns><see langword="false"/> if <paramref name="destination"/> is too small.</returns>
    public bool TryFormatUtf8(PathId path, Span<byte> destination, out int bytesWritten)
    {
        int length = GetUtf8Length(path);
        if (destination.Length < length)
        {
            bytesWritten = 0;
            return false;
        }

        WriteBackwardUtf8(path.Value, 0, destination[..length]);
        bytesWritten = length;
        return true;
    }

    /// <summary>
    /// Determines whether <paramref name="path"/> equals <paramref name="ancestor"/> or is a descendant of it.
    /// Runs in time proportional to the depth difference.
    /// </summary>
    public bool IsWithin(PathId path, PathId ancestor)
    {
        int id = Validate(path);
        int ancestorId = Validate(ancestor);
        int ancestorDepth = _nodes[ancestorId].Depth;
        ref Node node = ref _nodes[id];
        if (node.Depth < ancestorDepth)
        {
            return false;
        }

        while (node.Depth > ancestorDepth)
        {
            id = node.Parent;
            node = ref _nodes[id];
        }

        return id == ancestorId;
    }

    /// <summary>
    /// Gets the deepest path that contains both paths, or <see cref="PathId.Invalid"/> if they have different roots.
    /// </summary>
    public PathId GetCommonAncestor(PathId x, PathId y) => new(CommonAncestor(Validate(x), Validate(y)));

    /// <summary>
    /// Gets the relative path from <paramref name="relativeTo"/> to <paramref name="path"/>, like
    /// <see cref="Path.GetRelativePath(string, string)"/>. Returns the formatted <paramref name="path"/> if the roots differ.
    /// </summary>
    /// <param name="relativeTo">The path the result is relative to.</param>
    /// <param name="path">The path to format.</param>
    /// <param name="separator">
    /// The separator to write, or <c>'\0'</c> for <see cref="Separator"/>. A Windows-style table also accepts <c>'/'</c>.
    /// </param>
    public string GetRelativePath(PathId relativeTo, PathId path, char separator = '\0')
    {
        RelativePlan plan = PlanRelative(Validate(relativeTo), Validate(path));
        char resolved = ResolveSeparator(separator);
        return string.Create(plan.Length, (Table: this, Plan: plan, Separator: resolved), static (span, state) =>
            state.Table.WriteRelative(state.Plan, span, state.Separator));
    }

    /// <summary>
    /// Gets the length in characters of <see cref="GetRelativePath"/>'s result, without formatting it.
    /// Runs in time proportional to the depth difference between the two paths and their common ancestor.
    /// </summary>
    public int GetRelativeLength(PathId relativeTo, PathId path) => PlanRelative(Validate(relativeTo), Validate(path)).Length;

    /// <summary>
    /// Formats the relative path from <paramref name="relativeTo"/> to <paramref name="path"/> into <paramref name="destination"/>
    /// without allocating. The text is the same as <see cref="GetRelativePath"/>.
    /// </summary>
    /// <param name="relativeTo">The path the result is relative to.</param>
    /// <param name="path">The path to format.</param>
    /// <param name="destination">The buffer to write to.</param>
    /// <param name="charsWritten">The number of characters written.</param>
    /// <param name="separator">
    /// The separator to write, or <c>'\0'</c> for <see cref="Separator"/>. A Windows-style table also accepts <c>'/'</c>.
    /// </param>
    /// <returns><see langword="false"/> if <paramref name="destination"/> is too small.</returns>
    public bool TryFormatRelative(PathId relativeTo, PathId path, Span<char> destination, out int charsWritten, char separator = '\0')
    {
        RelativePlan plan = PlanRelative(Validate(relativeTo), Validate(path));
        char resolved = ResolveSeparator(separator);
        if (destination.Length < plan.Length)
        {
            charsWritten = 0;
            return false;
        }

        WriteRelative(plan, destination[..plan.Length], resolved);
        charsWritten = plan.Length;
        return true;
    }

    /// <summary>
    /// Formats the relative path from <paramref name="relativeTo"/> to <paramref name="path"/> as UTF-8 into
    /// <paramref name="destination"/>. The text is the same as <see cref="GetRelativePath"/>.
    /// </summary>
    /// <param name="relativeTo">The path the result is relative to.</param>
    /// <param name="path">The path to format.</param>
    /// <param name="destination">The buffer to write to.</param>
    /// <param name="bytesWritten">The number of bytes written.</param>
    /// <param name="separator">
    /// The separator to write, or <c>'\0'</c> for <see cref="Separator"/>. A Windows-style table also accepts <c>'/'</c>.
    /// </param>
    /// <returns><see langword="false"/> if <paramref name="destination"/> is too small.</returns>
    public bool TryFormatRelativeUtf8(PathId relativeTo, PathId path, Span<byte> destination, out int bytesWritten, char separator = '\0')
    {
        RelativePlan plan = PlanRelative(Validate(relativeTo), Validate(path));
        char resolved = ResolveSeparator(separator);
        int length = plan.Common == 0
            ? Utf8Length(plan.To, 0)
            : plan.Ups == 0 && plan.DownLength == 0
                ? 1
                : plan.Length - plan.DownLength + (plan.DownLength > 0 ? Utf8Length(plan.To, plan.Common) : 0);
        if (destination.Length < length)
        {
            bytesWritten = 0;
            return false;
        }

        destination = destination[..length];
        if (plan.Common == 0)
        {
            WriteBackwardUtf8(plan.To, 0, destination);
        }
        else if (plan.Ups == 0 && plan.DownLength == 0)
        {
            destination[0] = (byte)'.';
        }
        else
        {
            int position = WriteUps(plan.Ups, destination, (byte)Separator);
            if (position < destination.Length)
            {
                WriteBackwardUtf8(plan.To, plan.Common, destination[position..]);
            }
        }

        if (resolved != Separator)
        {
            destination.Replace((byte)Separator, (byte)resolved);
        }

        bytesWritten = length;
        return true;
    }

    /// <summary>Gets the ancestor of <paramref name="path"/> at <paramref name="depth"/>, where the root has depth 1.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="depth"/> is less than 1 or greater than the depth of <paramref name="path"/>.</exception>
    public PathId GetAncestor(PathId path, int depth)
    {
        int id = Validate(path);
        ref Node node = ref _nodes[id];
        ArgumentOutOfRangeException.ThrowIfLessThan(depth, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(depth, node.Depth);
        while (node.Depth > depth)
        {
            id = node.Parent;
            node = ref _nodes[id];
        }

        return new PathId(id);
    }

    /// <summary>
    /// Orders paths component by component (so a directory sorts immediately before its descendants) using the
    /// table's case sensitivity. Performs at most one component comparison and never formats a path.
    /// <see cref="PathId.Invalid"/> sorts first.
    /// </summary>
    public int Compare(PathId x, PathId y)
    {
        int a = ValidateOrInvalid(x);
        int b = ValidateOrInvalid(y);
        if (a == b)
        {
            return 0;
        }

        if (a == 0)
        {
            return -1;
        }

        if (b == 0)
        {
            return 1;
        }

        ref Node nodeA = ref _nodes[a];
        ref Node nodeB = ref _nodes[b];

        // Siblings (as when sorting a directory's children) have distinct atoms, so one atom comparison decides.
        if (nodeA.Parent == nodeB.Parent)
        {
            return _atoms.Compare(nodeA.Atom, nodeB.Atom);
        }

        while (nodeA.Depth > nodeB.Depth)
        {
            a = nodeA.Parent;
            if (a == b)
            {
                return 1;
            }

            nodeA = ref _nodes[a];
        }

        while (nodeB.Depth > nodeA.Depth)
        {
            b = nodeB.Parent;
            if (b == a)
            {
                return -1;
            }

            nodeB = ref _nodes[b];
        }

        while (nodeA.Parent != nodeB.Parent)
        {
            a = nodeA.Parent;
            b = nodeB.Parent;
            nodeA = ref _nodes[a];
            nodeB = ref _nodes[b];
        }

        int result = _atoms.Compare(nodeA.Atom, nodeB.Atom);
        return result != 0 ? result : a.CompareTo(b);
    }

    /// <summary>
    /// Gets the extension of the final component including the leading period, or an empty string.
    /// Follows <see cref="Path.GetExtension(string)"/>: <c>a.tar.gz</c> has <c>.gz</c>, <c>.gitignore</c> has
    /// <c>.gitignore</c> and <c>a.</c> has none.
    /// </summary>
    public string GetExtension(PathId path)
    {
        int atom = _nodes[Validate(path)].Atom;
        int dot = GetExtensionStart(path.Value, atom);
        return dot < 0 ? string.Empty : _atoms.GetString(atom, dot);
    }

    /// <summary>
    /// Determines whether the final component has <paramref name="extension"/> (with or without a leading period)
    /// under the table's case sensitivity. An empty <paramref name="extension"/> matches a component with no extension.
    /// </summary>
    public bool HasExtension(PathId path, ReadOnlySpan<char> extension)
    {
        int atom = _nodes[Validate(path)].Atom;
        int dot = GetExtensionStart(path.Value, atom);
        if (extension.StartsWith('.'))
        {
            extension = extension[1..];
        }

        if (extension.IsEmpty)
        {
            return dot < 0;
        }

        return dot >= 0 && _atoms.Equals(atom, dot + 1, extension);
    }

    /// <summary>
    /// Replaces the extension of the final component, like <see cref="Path.ChangeExtension(string, string)"/>.
    /// An empty <paramref name="extension"/> removes the extension.
    /// </summary>
    /// <exception cref="ArgumentException">The path is a root, or the result is not a valid component.</exception>
    public PathId ChangeExtension(PathId path, ReadOnlySpan<char> extension)
    {
        int id = Validate(path);
        ref Node node = ref _nodes[id];
        if (node.Depth == 1)
        {
            throw new ArgumentException("A root has no extension.", nameof(path));
        }

        if (extension.StartsWith('.'))
        {
            extension = extension[1..];
        }

        int nameLength = _atoms.GetLength(node.Atom);
        int dot = _atoms.LastIndexOf(node.Atom, '.');
        int stemLength = dot < 0 ? nameLength : dot;
        int newLength = stemLength + (extension.IsEmpty ? 0 : extension.Length + 1);

        using var name = new CharBuffer(stackalloc char[CharBuffer.StackLength], Math.Max(nameLength, newLength));
        Span<char> buffer = name.Span;
        _atoms.CopyTo(node.Atom, buffer);
        if (!extension.IsEmpty)
        {
            buffer[stemLength] = '.';
            extension.CopyTo(buffer[(stemLength + 1)..]);
        }

        return GetOrAddChild(new PathId(node.Parent), buffer[..newLength]);
    }

    /// <summary>
    /// Enumerates the paths in the table whose parent is <paramref name="path"/>, most recently added first.
    /// </summary>
    public ChildEnumerator EnumerateChildren(PathId path) => new(this, Validate(path));

    /// <summary>
    /// Gets the paths in the table whose parent is <paramref name="path"/>, ordered by name under the table's case
    /// sensitivity (as <see cref="Comparer"/> orders them), for deterministic directory listings.
    /// </summary>
    public PathId[] GetSortedChildren(PathId path)
    {
        int parent = Validate(path);
        int count = 0;
        for (int id = Volatile.Read(ref _nodes[parent].FirstChild); id != 0; id = _nodes[id].NextSibling)
        {
            count++;
        }

        if (count == 0)
        {
            return [];
        }

        // Children can be added concurrently; the snapshot is the newest `count` of them (new children are prepended).
        var result = new PathId[count];
        int index = 0;
        int textLength = 0;
        bool ascii = true;
        for (int id = Volatile.Read(ref _nodes[parent].FirstChild); index < count; id = _nodes[id].NextSibling)
        {
            int atom = _nodes[id].Atom;
            result[index++] = new PathId(id);
            textLength += _atoms.GetLength(atom);
            ascii &= _atoms.IsAscii(atom);
        }

        if (ascii)
        {
            SortAsciiSiblings(result, textLength);
        }
        else
        {
            result.AsSpan().Sort(new SiblingComparer(this));
        }

        return result;
    }

    /// <summary>
    /// Sorts ASCII siblings by copying each name once into a scratch buffer (uppercased when ignoring case, which orders
    /// ASCII exactly as <see cref="StringComparison.OrdinalIgnoreCase"/>), so every comparison is a vectorized byte compare.
    /// </summary>
    private void SortAsciiSiblings(PathId[] siblings, int textLength)
    {
        // Padding lets every name's first 8 bytes be read as one big-endian integer.
        byte[] text = ArrayPool<byte>.Shared.Rent(textLength + sizeof(ulong));
        AsciiKey[] keys = ArrayPool<AsciiKey>.Shared.Rent(siblings.Length);
        int offset = 0;
        for (int i = 0; i < siblings.Length; i++)
        {
            int id = siblings[i].Value;
            int length = _atoms.CopyAscii(_nodes[id].Atom, text.AsSpan(offset));
            keys[i] = new AsciiKey(0, offset, length, id);
            offset += length;
        }

        if (IgnoreCase)
        {
            Ascii.ToUpperInPlace(text.AsSpan(0, textLength), out _);
        }

        for (int i = 0; i < siblings.Length; i++)
        {
            // Bytes past the name are zeroed so that a shorter name's prefix sorts first, as in lexicographic order.
            ref AsciiKey key = ref keys[i];
            ulong prefix = BinaryPrimitives.ReadUInt64BigEndian(text.AsSpan(key.Offset, sizeof(ulong)));
            key = key with { Prefix = key.Length >= sizeof(ulong) ? prefix : prefix & ~(ulong.MaxValue >> (key.Length * 8)) };
        }

        keys.AsSpan(0, siblings.Length).Sort(new AsciiKeyComparer(text));
        for (int i = 0; i < siblings.Length; i++)
        {
            siblings[i] = new PathId(keys[i].Id);
        }

        ArrayPool<AsciiKey>.Shared.Return(keys);
        ArrayPool<byte>.Shared.Return(text);
    }

    private readonly record struct AsciiKey(ulong Prefix, int Offset, int Length, int Id);

    private readonly struct AsciiKeyComparer(byte[] text) : IComparer<AsciiKey>
    {
        public int Compare(AsciiKey x, AsciiKey y) =>
            x.Prefix != y.Prefix
                ? x.Prefix.CompareTo(y.Prefix)
                : text.AsSpan(x.Offset, x.Length).SequenceCompareTo(text.AsSpan(y.Offset, y.Length));
    }

    private readonly struct SiblingComparer(PathTable table) : IComparer<PathId>
    {
        public int Compare(PathId x, PathId y) => table._atoms.Compare(table._nodes[x.Value].Atom, table._nodes[y.Value].Atom);
    }

    /// <summary>
    /// Enumerates the roots in the table, most recently added first.
    /// </summary>
    public ChildEnumerator EnumerateRoots() => new(this, 0);

    /// <summary>
    /// Enumerates all paths in the table below <paramref name="path"/>, depth first, using constant space.
    /// </summary>
    public DescendantEnumerator EnumerateDescendants(PathId path) => new(this, Validate(path));

    /// <summary>
    /// Gets approximate size information for the table.
    /// </summary>
    public PathTableStatistics GetStatistics() => new(
        PathCount: Count,
        AtomCount: _atoms.Count,
        AtomTextBytes: _atoms.TextBytes,
        AllocatedBytes: _nodes.AllocatedBytes + _index.AllocatedBytes + _atoms.AllocatedBytes);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int Validate(PathId path, [CallerArgumentExpression(nameof(path))] string? parameterName = null)
    {
        int value = path.Value;
        if ((uint)(value - 1) >= (uint)(_nodes.Count - 1))
        {
            ThrowInvalidPathId(parameterName);
        }

        return value;
    }

    /// <summary>Like <see cref="Validate"/>, but also accepts <see cref="PathId.Invalid"/> (returned as 0).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ValidateOrInvalid(PathId path, [CallerArgumentExpression(nameof(path))] string? parameterName = null) =>
        path.Value == 0 ? 0 : Validate(path, parameterName);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetParentIndex(int id) => _nodes[id].Parent;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetAtom(int id) => _nodes[id].Atom;

    private int GetExtensionStart(int id, int atom)
    {
        if (_nodes[id].Depth == 1)
        {
            return -1;
        }

        int dot = _atoms.LastIndexOf(atom, '.');
        return dot >= 0 && dot < _atoms.GetLength(atom) - 1 ? dot : -1;
    }

    private int GetRootIndex(int id)
    {
        ref Node node = ref _nodes[id];
        while (node.Depth > 1)
        {
            id = node.Parent;
            node = ref _nodes[id];
        }

        return id;
    }

    private int CommonAncestor(int a, int b)
    {
        ref Node nodeA = ref _nodes[a];
        ref Node nodeB = ref _nodes[b];
        while (nodeA.Depth > nodeB.Depth)
        {
            a = nodeA.Parent;
            nodeA = ref _nodes[a];
        }

        while (nodeB.Depth > nodeA.Depth)
        {
            b = nodeB.Parent;
            nodeB = ref _nodes[b];
        }

        while (a != b)
        {
            a = nodeA.Parent;
            b = nodeB.Parent;
            nodeA = ref _nodes[a];
            nodeB = ref _nodes[b];
        }

        return a;
    }

    /// <summary>Length of the text of <paramref name="id"/> that follows its ancestor <paramref name="ancestor"/>.</summary>
    internal int RelativeLength(int ancestor, int id)
    {
        if (ancestor == id)
        {
            return 0;
        }

        ref Node ancestorNode = ref _nodes[ancestor];
        return _nodes[id].Length - ancestorNode.Length - (ancestorNode.Depth > 1 ? 1 : 0);
    }

    /// <summary>
    /// Writes the components after <paramref name="stopAt"/> up to and including <paramref name="id"/>, filling
    /// <paramref name="destination"/> from the end. <paramref name="destination"/> must have exactly the right length.
    /// </summary>
    internal void WriteBackward(int id, int stopAt, Span<char> destination)
    {
        int position = destination.Length;
        while (id != stopAt)
        {
            ref Node node = ref _nodes[id];
            position -= _atoms.CopyTo(node.Atom, destination[(position - _atoms.GetLength(node.Atom))..]);
            if (node.Parent != stopAt && node.Depth > 2)
            {
                destination[--position] = Separator;
            }

            id = node.Parent;
        }

        Debug.Assert(position == 0);
    }

    /// <summary>UTF-8 counterpart of <see cref="WriteBackward"/>.</summary>
    internal void WriteBackwardUtf8(int id, int stopAt, Span<byte> destination)
    {
        int position = destination.Length;
        while (id != stopAt)
        {
            ref Node node = ref _nodes[id];
            position -= _atoms.GetUtf8Length(node.Atom);
            _atoms.CopyToUtf8(node.Atom, destination[position..]);
            if (node.Parent != stopAt && node.Depth > 2)
            {
                destination[--position] = (byte)Separator;
            }

            id = node.Parent;
        }

        Debug.Assert(position == 0);
    }

    /// <summary>UTF-8 length of the components after <paramref name="stopAt"/> up to and including <paramref name="id"/>.</summary>
    internal int Utf8Length(int id, int stopAt)
    {
        int length = 0;
        while (id != stopAt)
        {
            ref Node node = ref _nodes[id];
            length += _atoms.GetUtf8Length(node.Atom) + (node.Parent != stopAt && node.Depth > 2 ? 1 : 0);
            id = node.Parent;
        }

        return length;
    }

    /// <summary>
    /// The shape of a relative path: <see cref="Ups"/> <c>..</c> segments, then the components from <see cref="Common"/>
    /// down to <see cref="To"/>. <see cref="Common"/> is 0 when the roots differ, in which case the text is the full path.
    /// </summary>
    private readonly record struct RelativePlan(int Common, int To, int Ups, int DownLength, int Length);

    private RelativePlan PlanRelative(int from, int to)
    {
        int common = CommonAncestor(from, to);
        if (common == 0)
        {
            return new RelativePlan(0, to, 0, _nodes[to].Length, _nodes[to].Length);
        }

        int ups = _nodes[from].Depth - _nodes[common].Depth;
        int down = RelativeLength(common, to);
        if (ups == 0 && down == 0)
        {
            return new RelativePlan(common, to, 0, 0, 1);
        }

        int length = (ups * 3) - (ups > 0 ? 1 : 0) + (down > 0 ? down + (ups > 0 ? 1 : 0) : 0);
        return new RelativePlan(common, to, ups, down, length);
    }

    /// <summary>Writes a planned relative path; <paramref name="destination"/> must have exactly the planned length.</summary>
    private void WriteRelative(in RelativePlan plan, Span<char> destination, char separator)
    {
        if (plan.Common == 0)
        {
            WriteBackward(plan.To, 0, destination);
        }
        else if (plan.Ups == 0 && plan.DownLength == 0)
        {
            destination[0] = '.';
        }
        else
        {
            int position = WriteUps(plan.Ups, destination, Separator);
            if (position < destination.Length)
            {
                WriteBackward(plan.To, plan.Common, destination[position..]);
            }
        }

        if (separator != Separator)
        {
            // Only a Windows table accepts another separator, and Windows components never contain '\' or '/'.
            destination.Replace(Separator, separator);
        }
    }

    /// <summary>
    /// Writes <paramref name="ups"/> <c>..</c> segments joined by <paramref name="separator"/>, followed by a separator if
    /// <paramref name="destination"/> has room for more. Returns the number of elements written.
    /// </summary>
    private static int WriteUps<T>(int ups, Span<T> destination, T separator)
        where T : unmanaged, IBinaryInteger<T>
    {
        T dot = T.CreateTruncating('.');
        int position = 0;
        for (int i = 0; i < ups; i++)
        {
            if (i > 0)
            {
                destination[position++] = separator;
            }

            destination[position++] = dot;
            destination[position++] = dot;
        }

        if (position > 0 && position < destination.Length)
        {
            destination[position++] = separator;
        }

        return position;
    }

    internal char ResolveSeparator(char separator)
    {
        if (separator == '\0' || separator == Separator)
        {
            return Separator;
        }

        if (separator == '/' && Style == PathStyle.Windows)
        {
            return '/';
        }

        throw new ArgumentOutOfRangeException(nameof(separator), separator, $"A {Style} table can only format with '{Separator}'{(Style == PathStyle.Windows ? " or '/'" : string.Empty)}.");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int HashNode(int parent, int atomHash) => HashCode.Combine(parent, atomHash);

    /// <summary>
    /// Finds the child of <paramref name="parent"/> named <paramref name="name"/> directly in the node index, so looking up
    /// an existing path never touches the atom index. <paramref name="nameHash"/> comes from <see cref="AtomTable.ComputeHash"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int FindChild(int parent, ReadOnlySpan<char> name, int nameHash) =>
        _index.Find(HashNode(parent, nameHash), new ChildMatcher(this, parent, name, nameHash));

    /// <summary>Finds an already-normalized component below <paramref name="parent"/>, or returns -1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int FindChild(int parent, ReadOnlySpan<char> name) => FindChild(parent, name, _atoms.ComputeHash(name));

    private int GetOrAddChild(int parent, ReadOnlySpan<char> name, int nameHash)
    {
        int id = FindChild(parent, name, nameHash);
        return id >= 0 ? id : AddNode(parent, _atoms.GetOrAdd(name, nameHash), nameHash, out _);
    }

    /// <summary>
    /// Adds an already-validated, already-normalized component. <paramref name="parentIsNew"/> says whether
    /// <paramref name="parent"/> was just created by the caller, and on return says the same of the result.
    /// </summary>
    internal int GetOrAddChild(int parent, ReadOnlySpan<char> name, ref bool parentIsNew)
    {
        int hash = _atoms.ComputeHash(name);

        // A node created by this caller has no children unless another thread raced to add them, which
        // AddNode detects under its lock, so the lock-free probe can be skipped.
        int child = parentIsNew ? -1 : FindChild(parent, name, hash);
        if (child < 0)
        {
            return AddNode(parent, _atoms.GetOrAdd(name, hash), hash, out parentIsNew);
        }

        parentIsNew = false;
        return child;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetNodeLength(int id) => _nodes[id].Length;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetNodeDepth(int id) => _nodes[id].Depth;

    internal SearchValues<char> Separators => _separators;

    internal SearchValues<char> InvalidChars => _invalidChars;

    private int AddNode(int parent, int atom, int atomHash, out bool created)
    {
        int hash = HashNode(parent, atomHash);
        lock (_writeLock)
        {
            int id = _index.Find(hash, new NodeMatcher(_nodes, parent, atom));
            if (id >= 0)
            {
                created = false;
                return id;
            }

            // Chunks never move, so this reference stays valid across the Add below.
            ref Node parentNode = ref _nodes[parent];
            int atomLength = _atoms.GetLength(atom);
            int length = parent == 0 ? atomLength : parentNode.Length + (parentNode.Depth > 1 ? 1 : 0) + atomLength;
            if (length > MaxPathLength)
            {
                ThrowPathTooLong();
            }

            id = _nodes.Add(new Node(parent, atom, parentNode.Depth + 1, length, nextSibling: parentNode.FirstChild));
            _index.Add(hash, id, new NodeHasher(this));
            Volatile.Write(ref parentNode.FirstChild, id);
            created = true;
            return id;
        }
    }

    internal enum ParseStatus
    {
        Success,
        Invalid,
        NotFound,
        TooLong,
        InvalidUtf8,
    }

    /// <summary>
    /// Transcodes UTF-8 to UTF-16, rejecting invalid sequences. <paramref name="destination"/> must hold at least
    /// <c>utf8.Length</c> characters.
    /// </summary>
    internal static bool TranscodeUtf8(ReadOnlySpan<byte> utf8, Span<char> destination, out int length) =>
        Utf8.ToUtf16(utf8, destination, out _, out length, replaceInvalidSequences: false) == OperationStatus.Done;

    internal ParseStatus CombineCore(int start, ReadOnlySpan<char> path, out int result, bool add = true)
    {
        result = 0;
        if (LooksFullyQualified(path))
        {
            return ResolveAbsolute(path, add, out result);
        }

        if (Style == PathStyle.Windows && path.Length > 0)
        {
            if (path.Length >= 2 && path[1] == ':')
            {
                // "C:foo" is relative to the current directory of drive C:, which a lexical table cannot know.
                return ParseStatus.Invalid;
            }

            if (IsSeparator(path[0]))
            {
                // "\foo" is relative to the root of the base path.
                start = GetRootIndex(start);
            }
        }

        if (path.ContainsAny(_invalidChars))
        {
            return ParseStatus.Invalid;
        }

        ParseStatus status = Lookup(start, path, out result, out int resumeId, out int resumeOffset);
        return status == ParseStatus.NotFound && add ? Insert(resumeId, path[resumeOffset..], out result) : status;
    }

    internal ParseStatus ResolveAbsolute(ReadOnlySpan<char> path, bool add, out int result)
    {
        result = 0;
        if (!TryParseRoot(path, out Root root))
        {
            return ParseStatus.Invalid;
        }

        if (root.TextLength > MaxPathLength)
        {
            return ParseStatus.TooLong;
        }

        ReadOnlySpan<char> rest = path[root.Consumed..];
        if (rest.ContainsAny(_invalidChars))
        {
            return ParseStatus.Invalid;
        }

        int rootId = GetRootId(path, root, add);
        if (rootId < 0)
        {
            return ParseStatus.NotFound;
        }

        // ".." segments that would climb above the root are ignored, as Path.GetFullPath does.
        ParseStatus status = Lookup(rootId, rest, out result, out int resumeId, out int resumeOffset);
        return status == ParseStatus.NotFound && add ? Insert(resumeId, rest[resumeOffset..], out result) : status;
    }

    private int GetRootId(ReadOnlySpan<char> path, in Root root, bool add)
    {
        int cacheIndex = root.Kind switch
        {
            RootKind.Unix => 0,
            RootKind.Drive => root.Drive - 'A',
            _ => -1,
        };

        int rootId = cacheIndex >= 0 ? Volatile.Read(ref _rootCache[cacheIndex]) : 0;
        if (rootId != 0)
        {
            return rootId;
        }

        using var rootText = new CharBuffer(stackalloc char[CharBuffer.StackLength], root.TextLength);
        WriteRootText(path, root, rootText.Span);
        int hash = _atoms.ComputeHash(rootText.Span);
        rootId = add ? GetOrAddChild(0, rootText.Span, hash) : FindChild(0, rootText.Span, hash);
        if (rootId > 0 && cacheIndex >= 0)
        {
            Volatile.Write(ref _rootCache[cacheIndex], rootId);
        }

        return rootId;
    }

    /// <summary>
    /// Resolves already-validated relative <paramref name="text"/> below <paramref name="start"/> in a single pass,
    /// without adding anything. Because nothing is added, <c>..</c> can simply move to the parent node.
    /// On <see cref="ParseStatus.NotFound"/>, <paramref name="resumeId"/> is the deepest node resolved before a missing
    /// component and <paramref name="resumeOffset"/> is that component's offset in <paramref name="text"/>. Lexical
    /// resolution composes, so inserting <c>text[resumeOffset..]</c> below <paramref name="resumeId"/> yields the same
    /// path without resolving the prefix again.
    /// </summary>
    private ParseStatus Lookup(int start, ReadOnlySpan<char> text, out int result, out int resumeId, out int resumeOffset)
    {
        int id = start;
        resumeId = start;
        resumeOffset = 0;

        // Segments below a component that is not in the table; a later ".." may still cancel them.
        int missing = 0;
        int position = 0;
        while (position < text.Length)
        {
            int segmentStart = position;
            int separator = text[position..].IndexOfAny(_separators);
            int end = separator < 0 ? text.Length : position + separator;
            ReadOnlySpan<char> segment = NormalizeSegment(text[position..end]);
            position = end + 1;

            if (segment.IsEmpty || segment is ".")
            {
                continue;
            }

            if (segment is "..")
            {
                if (missing > 0)
                {
                    missing--;
                }
                else
                {
                    ref Node node = ref _nodes[id];
                    if (node.Depth > 1)
                    {
                        id = node.Parent;
                    }
                }

                continue;
            }

            if (missing > 0)
            {
                missing++;
                continue;
            }

            int child = FindChild(id, segment, _atoms.ComputeHash(segment));
            if (child < 0)
            {
                missing = 1;
                resumeId = id;
                resumeOffset = segmentStart;
                continue;
            }

            id = child;
        }

        result = missing == 0 ? id : 0;
        return missing == 0 ? ParseStatus.Success : ParseStatus.NotFound;
    }

    /// <summary>
    /// Adds already-validated relative <paramref name="text"/> below <paramref name="start"/>. Segments are collected
    /// first so that <c>..</c> is resolved lexically and a path such as <c>a\..\b</c> never adds <c>a</c>, and so that
    /// an overlong result is rejected before anything is added.
    /// </summary>
    private ParseStatus Insert(int start, ReadOnlySpan<char> text, out int result)
    {
        result = 0;
        var segments = new SegmentList(stackalloc Range[MaxStackSegments]);
        try
        {
            int position = 0;
            int ups = 0;
            while (position < text.Length)
            {
                int separator = text[position..].IndexOfAny(_separators);
                int end = separator < 0 ? text.Length : position + separator;
                ReadOnlySpan<char> segment = NormalizeSegment(text[position..end]);

                if (segment is "..")
                {
                    if (!segments.TryPop())
                    {
                        ups++;
                    }
                }
                else if (!segment.IsEmpty && segment is not ".")
                {
                    segments.Push(new Range(position, position + segment.Length));
                }

                position = end + 1;
            }

            int id = start;
            for (; ups > 0 && _nodes[id].Depth > 1; ups--)
            {
                id = _nodes[id].Parent;
            }

            ref Node startNode = ref _nodes[id];
            long length = startNode.Length;
            bool needsSeparator = startNode.Depth > 1;
            for (int i = 0; i < segments.Count; i++)
            {
                length += (needsSeparator ? 1 : 0) + segments[i].GetOffsetAndLength(text.Length).Length;
                needsSeparator = true;
            }

            if (length > MaxPathLength)
            {
                return ParseStatus.TooLong;
            }

            bool parentIsNew = false;
            for (int i = 0; i < segments.Count; i++)
            {
                id = GetOrAddChild(id, text[segments[i]], ref parentIsNew);
            }

            result = id;
            return ParseStatus.Success;
        }
        finally
        {
            segments.Dispose();
        }
    }

    /// <summary>
    /// Win32 trims trailing periods and spaces from the final segment. Trimming every segment instead keeps the
    /// normalized form a fixed point (such names cannot be created through Win32 anyway).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<char> NormalizeSegment(ReadOnlySpan<char> segment) =>
        Style == PathStyle.Windows && !segment.IsEmpty && segment[^1] is '.' or ' ' && segment is not ("." or "..") ? segment.TrimEnd(". ") : segment;

    private void ValidateComponent(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty || name is "." or ".." || name.ContainsAny(_separators) || name.ContainsAny(_invalidChars)
            || (Style == PathStyle.Windows && name[^1] is '.' or ' '))
        {
            throw new ArgumentException($"'{name}' is not a valid path component.", nameof(name));
        }
    }

    private enum RootKind
    {
        Unix,
        Drive,
        Unc,
    }

    private readonly record struct Root(RootKind Kind, int Consumed, int TextLength, char Drive = '\0', Range Server = default, Range Share = default);

    internal bool LooksFullyQualified(ReadOnlySpan<char> path)
    {
        if (Style == PathStyle.Unix)
        {
            return path.StartsWith('/');
        }

        return (path.Length >= 2 && IsSeparator(path[0]) && (IsSeparator(path[1]) || path[1] == '?'))
            || (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && IsSeparator(path[2]));
    }

    private bool TryParseRoot(ReadOnlySpan<char> path, out Root root)
    {
        root = default;
        if (Style == PathStyle.Unix)
        {
            if (!path.StartsWith('/'))
            {
                return false;
            }

            root = new Root(RootKind.Unix, Consumed: 1, TextLength: 1);
            return true;
        }

        int offset = 0;

        // \\?\, \??\ and \\.\ prefixes are accepted for drive and UNC paths and normalized like ordinary paths.
        if (path.Length >= 4 && IsSeparator(path[0]) && IsSeparator(path[3])
            && ((IsSeparator(path[1]) && path[2] is '?' or '.') || (path[1] == '?' && path[2] == '?')))
        {
            ReadOnlySpan<char> rest = path[4..];
            if (rest.Length >= 2 && char.IsAsciiLetter(rest[0]) && rest[1] == ':' && (rest.Length == 2 || IsSeparator(rest[2])))
            {
                root = new Root(RootKind.Drive, Consumed: 6, TextLength: 3, Drive: char.ToUpperInvariant(rest[0]));
                return true;
            }

            if (rest.Length >= 4 && rest.StartsWith("UNC", StringComparison.OrdinalIgnoreCase) && IsSeparator(rest[3]))
            {
                return TryParseUnc(path, 8, out root);
            }

            // Other device paths (\\.\pipe\x, \\?\Volume{...}) have no lexical equivalent.
            return false;
        }

        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && IsSeparator(path[2]))
        {
            root = new Root(RootKind.Drive, Consumed: 2, TextLength: 3, Drive: char.ToUpperInvariant(path[0]));
            return true;
        }

        if (path.Length >= 2 && IsSeparator(path[0]) && IsSeparator(path[1]))
        {
            offset = 2;
            return TryParseUnc(path, offset, out root);
        }

        return false;
    }

    private bool TryParseUnc(ReadOnlySpan<char> path, int offset, out Root root)
    {
        root = default;
        if (!TryReadUncComponent(path, offset, out Range server) || server.End.Value == path.Length)
        {
            return false;
        }

        if (!TryReadUncComponent(path, server.End.Value + 1, out Range share))
        {
            return false;
        }

        int serverLength = server.End.Value - server.Start.Value;
        int shareLength = share.End.Value - share.Start.Value;

        // Canonical text: \\server\share\
        root = new Root(RootKind.Unc, Consumed: share.End.Value, TextLength: 4 + serverLength + shareLength, Server: server, Share: share);
        return true;
    }

    private bool TryReadUncComponent(ReadOnlySpan<char> path, int start, out Range range)
    {
        range = default;
        if (start >= path.Length)
        {
            return false;
        }

        int separator = path[start..].IndexOfAny(_separators);
        int end = separator < 0 ? path.Length : start + separator;
        ReadOnlySpan<char> component = path[start..end];
        if (component.IsEmpty || component is "." or ".." || component.ContainsAny(_invalidChars))
        {
            return false;
        }

        range = new Range(start, end);
        return true;
    }

    private void WriteRootText(ReadOnlySpan<char> path, in Root root, Span<char> destination)
    {
        switch (root.Kind)
        {
            case RootKind.Unix:
                destination[0] = '/';
                break;
            case RootKind.Drive:
                destination[0] = root.Drive;
                destination[1] = ':';
                destination[2] = Separator;
                break;
            default:
                destination[0] = Separator;
                destination[1] = Separator;
                ReadOnlySpan<char> server = path[root.Server];
                server.CopyTo(destination[2..]);
                int position = 2 + server.Length;
                destination[position++] = Separator;
                path[root.Share].CopyTo(destination[position..]);
                destination[^1] = Separator;
                break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsSeparator(char c) => c == '/' || (c == '\\' && Style == PathStyle.Windows);

    internal static void ThrowIfFailed(ParseStatus status, ReadOnlySpan<char> path)
    {
        if (status == ParseStatus.TooLong)
        {
            ThrowPathTooLong();
        }

        if (status == ParseStatus.InvalidUtf8)
        {
            throw new ArgumentException("The path is not valid UTF-8.", nameof(path));
        }

        if (status != ParseStatus.Success)
        {
            ThrowInvalidPath(path);
        }
    }

    [DoesNotReturn]
    private static void ThrowPathTooLong() =>
        throw new PathTooLongException($"Paths longer than {MaxPathLength} characters are not supported.");

    [DoesNotReturn]
    private static void ThrowInvalidPath(ReadOnlySpan<char> path) =>
        throw new ArgumentException($"'{path}' is not a valid absolute path.", nameof(path));

    [DoesNotReturn]
    private static void ThrowInvalidPathId(string? parameterName) =>
        throw new ArgumentException("The path id is invalid or belongs to a different table.", parameterName);

    private readonly struct NodeHasher(PathTable table) : IIndexHasher
    {
        public int GetHash(int id)
        {
            ref Node node = ref table._nodes[id];
            return HashNode(node.Parent, table._atoms.GetHashCode(node.Atom));
        }
    }

    private readonly ref struct ChildMatcher : IIndexMatcher
    {
        private readonly PathTable _table;
        private readonly ReadOnlySpan<char> _name;
        private readonly int _parent;
        private readonly int _nameHash;

        public ChildMatcher(PathTable table, int parent, ReadOnlySpan<char> name, int nameHash)
        {
            _table = table;
            _parent = parent;
            _name = name;
            _nameHash = nameHash;
        }

        public bool Matches(int id)
        {
            ref Node node = ref _table._nodes[id];
            return node.Parent == _parent && _table._atoms.Matches(node.Atom, _nameHash, _name);
        }
    }

    private readonly struct NodeMatcher : IIndexMatcher
    {
        private readonly ChunkedList<Node> _nodes;
        private readonly int _parent;
        private readonly int _atom;

        public NodeMatcher(ChunkedList<Node> nodes, int parent, int atom)
        {
            _nodes = nodes;
            _parent = parent;
            _atom = atom;
        }

        public bool Matches(int id)
        {
            ref Node node = ref _nodes[id];
            return node.Atom == _atom && node.Parent == _parent;
        }
    }

    private sealed class PathIdComparer(PathTable table) : IComparer<PathId>
    {
        public int Compare(PathId x, PathId y) => table.Compare(x, y);
    }

    /// <summary>
    /// Enumerates the immediate children of a path.
    /// </summary>
    public struct ChildEnumerator : IEnumerator<PathId>, IEnumerable<PathId>
    {
        private readonly PathTable _table;
        private int _next;

        internal ChildEnumerator(PathTable table, int parent)
        {
            _table = table;
            _next = Volatile.Read(ref table._nodes[parent].FirstChild);
            Current = default;
        }

        /// <inheritdoc/>
        public PathId Current { get; private set; }

        readonly object IEnumerator.Current => Current;

        /// <inheritdoc/>
        public bool MoveNext()
        {
            if (_next == 0)
            {
                return false;
            }

            Current = new PathId(_next);
            _next = _table._nodes[_next].NextSibling;
            return true;
        }

        /// <summary>Returns this enumerator.</summary>
        public readonly ChildEnumerator GetEnumerator() => this;

        readonly IEnumerator<PathId> IEnumerable<PathId>.GetEnumerator() => this;

        readonly IEnumerator IEnumerable.GetEnumerator() => this;

        /// <inheritdoc/>
        public readonly void Reset() => throw new NotSupportedException();

        /// <inheritdoc/>
        public readonly void Dispose()
        {
        }
    }

    /// <summary>
    /// Enumerates all descendants of a path depth first, using the parent, first-child and next-sibling links
    /// instead of a stack.
    /// </summary>
    public struct DescendantEnumerator : IEnumerator<PathId>, IEnumerable<PathId>
    {
        private readonly PathTable _table;
        private readonly int _start;
        private int _next;

        internal DescendantEnumerator(PathTable table, int start)
        {
            _table = table;
            _start = start;
            _next = Volatile.Read(ref table._nodes[start].FirstChild);
            Current = default;
        }

        /// <inheritdoc/>
        public PathId Current { get; private set; }

        readonly object IEnumerator.Current => Current;

        /// <inheritdoc/>
        public bool MoveNext()
        {
            if (_next == 0)
            {
                return false;
            }

            Current = new PathId(_next);
            ref Node node = ref _table._nodes[_next];
            int firstChild = Volatile.Read(ref node.FirstChild);
            if (firstChild != 0)
            {
                _next = firstChild;
                return true;
            }

            // Leaf: continue with the nearest sibling of this node or of an ancestor below the start.
            int id = _next;
            while (true)
            {
                node = ref _table._nodes[id];
                if (node.NextSibling != 0)
                {
                    _next = node.NextSibling;
                    break;
                }

                id = node.Parent;
                if (id == _start)
                {
                    _next = 0;
                    break;
                }
            }

            return true;
        }

        /// <summary>Returns this enumerator.</summary>
        public readonly DescendantEnumerator GetEnumerator() => this;

        readonly IEnumerator<PathId> IEnumerable<PathId>.GetEnumerator() => this;

        readonly IEnumerator IEnumerable.GetEnumerator() => this;

        /// <inheritdoc/>
        public readonly void Reset() => throw new NotSupportedException();

        /// <inheritdoc/>
        public readonly void Dispose()
        {
        }
    }
}

/// <summary>
/// Approximate size information for a <see cref="PathTable"/>.
/// </summary>
/// <param name="PathCount">Number of distinct paths, including prefixes.</param>
/// <param name="AtomCount">Number of distinct path components.</param>
/// <param name="AtomTextBytes">Bytes of component text stored.</param>
/// <param name="AllocatedBytes">Approximate bytes allocated by the table's arrays.</param>
public readonly record struct PathTableStatistics(int PathCount, int AtomCount, long AtomTextBytes, long AllocatedBytes);

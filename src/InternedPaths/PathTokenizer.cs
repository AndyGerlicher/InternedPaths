using System.Collections.Frozen;
using System.Text;

namespace InternedPaths;

/// <summary>
/// A named root for a <see cref="PathTokenizer"/>.
/// </summary>
/// <param name="Name">
/// The token name, written as <c>%Name%</c>. An empty name marks the default root, whose descendants are written as
/// plain relative paths such as <c>src\a.cs</c>.
/// </param>
/// <param name="Path">The root path.</param>
public readonly record struct PathRoot(string Name, PathId Path);

/// <summary>
/// Formats paths relative to named roots, such as <c>%SourceRoot%\src\a.cs</c>, and parses such text back into paths.
/// </summary>
/// <remarks>
/// <para>
/// Use a tokenizer wherever paths cross a machine or process boundary: cache keys, fingerprints, persisted state and logs.
/// The same file under <c>C:\e1</c> on one machine and <c>D:\e2</c> on another formats to the same text when each machine
/// registers its own location under the same root name, and parsing the text on either machine gives that machine's path.
/// Inside a process, keep using <see cref="PathId"/>s.
/// </para>
/// <para>
/// A path is written relative to the deepest root that contains it, so nested roots (an output root inside a source root)
/// work as expected. A path outside every root is written in full. Finding the root walks from the path only up to the
/// deepest root's depth and then checks at most one node per root depth, and formatting writes the relative text in a
/// single pass, without allocating, in UTF-16 or UTF-8.
/// </para>
/// <para>A tokenizer is immutable and thread-safe.</para>
/// </remarks>
public sealed class PathTokenizer
{
    private readonly PathTable _table;
    private readonly PathRoot[] _roots;
    private readonly int[] _rootIds;
    private readonly string[] _tokens;
    private readonly byte[][] _utf8Tokens;
    private readonly FrozenDictionary<string, int> _byName;
    private readonly FrozenDictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> _byNameSpan;
    private readonly int _defaultRoot = -1;
    private readonly int _minDepth = int.MaxValue;
    private readonly int _maxDepth;
    private readonly char _separator;

    /// <summary>
    /// Creates a tokenizer for paths in <paramref name="table"/>.
    /// </summary>
    /// <param name="table">The table the roots and formatted paths belong to.</param>
    /// <param name="roots">
    /// The roots. Names are compared ignoring case and must be unique; at most one name may be empty (the default root).
    /// Each root path may appear once.
    /// </param>
    /// <param name="separator">
    /// The separator to write, or <c>'\0'</c> for the table's separator. A Windows-style table also accepts <c>'/'</c>.
    /// </param>
    /// <exception cref="ArgumentException">A name is invalid or repeated, or a root path is repeated.</exception>
    public PathTokenizer(PathTable table, ReadOnlySpan<PathRoot> roots, char separator = '\0')
    {
        ArgumentNullException.ThrowIfNull(table);
        _table = table;
        _separator = table.ResolveSeparator(separator);
        _roots = roots.ToArray();
        _rootIds = new int[_roots.Length];
        _tokens = new string[_roots.Length];
        _utf8Tokens = new byte[_roots.Length][];
        var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _roots.Length; i++)
        {
            (string name, PathId path) = _roots[i];
            ArgumentNullException.ThrowIfNull(name, nameof(roots));
            int id = table.Validate(path, nameof(roots));
            if (_rootIds.AsSpan(0, i).Contains(id))
            {
                throw new ArgumentException($"'{table.GetString(path)}' is registered more than once.", nameof(roots));
            }

            if (name.Length == 0)
            {
                if (_defaultRoot >= 0)
                {
                    throw new ArgumentException("Only one root can have an empty name.", nameof(roots));
                }

                _defaultRoot = i;
            }
            else if (name.AsSpan().ContainsAny('%', '\\', '/') || !byName.TryAdd(name, i))
            {
                throw new ArgumentException($"'{name}' is not a valid root name or is registered more than once.", nameof(roots));
            }

            _rootIds[i] = id;
            _tokens[i] = name.Length == 0 ? string.Empty : $"%{name}%";
            _utf8Tokens[i] = Encoding.UTF8.GetBytes(_tokens[i]);
            int depth = table.GetNodeDepth(id);
            _minDepth = Math.Min(_minDepth, depth);
            _maxDepth = Math.Max(_maxDepth, depth);
        }

        _byName = byName.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        _byNameSpan = _byName.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    /// <summary>Gets the table that paths belong to.</summary>
    public PathTable Table => _table;

    /// <summary>Gets the registered roots.</summary>
    public ReadOnlySpan<PathRoot> Roots => _roots;

    /// <summary>Gets the separator written between components.</summary>
    public char Separator => _separator;

    /// <summary>Gets the deepest registered root that contains <paramref name="path"/> (or is <paramref name="path"/>).</summary>
    /// <returns><see langword="false"/> if no root contains <paramref name="path"/>.</returns>
    public bool TryGetRoot(PathId path, out PathRoot root)
    {
        int index = FindRoot(_table.Validate(path));
        root = index < 0 ? default : _roots[index];
        return index >= 0;
    }

    /// <summary>Gets the length in characters of the formatted path.</summary>
    public int GetLength(PathId path)
    {
        int id = _table.Validate(path);
        int index = FindRoot(id);
        return index < 0 ? _table.GetNodeLength(id) : TokenizedLength(index, id);
    }

    /// <summary>Formats <paramref name="path"/> relative to its deepest root.</summary>
    public string GetString(PathId path)
    {
        int id = _table.Validate(path);
        int index = FindRoot(id);
        int length = index < 0 ? _table.GetNodeLength(id) : TokenizedLength(index, id);
        return string.Create(length, (Tokenizer: this, Id: id, Index: index), static (span, state) =>
            state.Tokenizer.Write(state.Index, state.Id, span));
    }

    /// <summary>Formats <paramref name="path"/> relative to its deepest root into <paramref name="destination"/>.</summary>
    /// <returns><see langword="false"/> if <paramref name="destination"/> is too small.</returns>
    public bool TryFormat(PathId path, Span<char> destination, out int charsWritten)
    {
        int id = _table.Validate(path);
        int index = FindRoot(id);
        int length = index < 0 ? _table.GetNodeLength(id) : TokenizedLength(index, id);
        if (destination.Length < length)
        {
            charsWritten = 0;
            return false;
        }

        Write(index, id, destination[..length]);
        charsWritten = length;
        return true;
    }

    /// <summary>Formats <paramref name="path"/> relative to its deepest root as UTF-8 into <paramref name="destination"/>.</summary>
    /// <returns><see langword="false"/> if <paramref name="destination"/> is too small.</returns>
    public bool TryFormatUtf8(PathId path, Span<byte> destination, out int bytesWritten)
    {
        int id = _table.Validate(path);
        int index = FindRoot(id);
        int root = index < 0 ? 0 : _rootIds[index];
        int length;
        if (index < 0)
        {
            length = _table.Utf8Length(id, 0);
        }
        else if (root == id)
        {
            length = index == _defaultRoot ? 1 : _utf8Tokens[index].Length;
        }
        else
        {
            byte[] token = _utf8Tokens[index];
            length = token.Length + (token.Length > 0 ? 1 : 0) + _table.Utf8Length(id, root);
        }

        if (destination.Length < length)
        {
            bytesWritten = 0;
            return false;
        }

        destination = destination[..length];
        if (index < 0)
        {
            _table.WriteBackwardUtf8(id, 0, destination);
        }
        else if (root == id && index == _defaultRoot)
        {
            destination[0] = (byte)'.';
        }
        else
        {
            byte[] token = _utf8Tokens[index];
            token.CopyTo(destination);
            if (root != id)
            {
                int position = token.Length;
                if (position > 0)
                {
                    destination[position++] = (byte)_table.Separator;
                }

                _table.WriteBackwardUtf8(id, root, destination[position..]);
            }
        }

        if (_separator != _table.Separator)
        {
            destination.Replace((byte)_table.Separator, (byte)_separator);
        }

        bytesWritten = length;
        return true;
    }

    /// <summary>
    /// Parses text written by this or an equivalent tokenizer, adding the path if needed. Accepts <c>%Name%</c> followed
    /// by an optional relative path, a relative path (resolved against the default root, if any), or an absolute path.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="text"/> is invalid or names an unknown root.</exception>
    /// <exception cref="PathTooLongException">The resulting path is longer than <see cref="PathTable.MaxPathLength"/>.</exception>
    public PathId Parse(ReadOnlySpan<char> text)
    {
        PathTable.ThrowIfFailed(Resolve(text, add: true, out int id), text);
        return new PathId(id);
    }

    /// <summary>Like <see cref="Parse(ReadOnlySpan{char})"/>, but returns <see langword="false"/> instead of throwing.</summary>
    public bool TryParse(ReadOnlySpan<char> text, out PathId path)
    {
        bool success = Resolve(text, add: true, out int id) == PathTable.ParseStatus.Success;
        path = new PathId(id);
        return success;
    }

    /// <summary>Like <see cref="TryParse(ReadOnlySpan{char}, out PathId)"/>, but only finds an existing path and never adds anything.</summary>
    public bool TryGet(ReadOnlySpan<char> text, out PathId path)
    {
        bool success = Resolve(text, add: false, out int id) == PathTable.ParseStatus.Success;
        path = new PathId(id);
        return success;
    }

    /// <summary>UTF-8 counterpart of <see cref="Parse(ReadOnlySpan{char})"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="utf8Text"/> is not valid UTF-8, is invalid, or names an unknown root.</exception>
    /// <exception cref="PathTooLongException">The resulting path is longer than <see cref="PathTable.MaxPathLength"/>.</exception>
    public PathId Parse(ReadOnlySpan<byte> utf8Text)
    {
        using var text = new Internal.CharBuffer(stackalloc char[Internal.CharBuffer.StackLength], utf8Text.Length);
        int id = 0;
        PathTable.ParseStatus status = PathTable.TranscodeUtf8(utf8Text, text.Span, out int length)
            ? Resolve(text.Span[..length], add: true, out id)
            : PathTable.ParseStatus.InvalidUtf8;
        PathTable.ThrowIfFailed(status, text.Span[..length]);
        return new PathId(id);
    }

    /// <summary>UTF-8 counterpart of <see cref="TryParse(ReadOnlySpan{char}, out PathId)"/>.</summary>
    public bool TryParse(ReadOnlySpan<byte> utf8Text, out PathId path) => TryResolveUtf8(utf8Text, add: true, out path);

    /// <summary>UTF-8 counterpart of <see cref="TryGet(ReadOnlySpan{char}, out PathId)"/>.</summary>
    public bool TryGet(ReadOnlySpan<byte> utf8Text, out PathId path) => TryResolveUtf8(utf8Text, add: false, out path);

    private bool TryResolveUtf8(ReadOnlySpan<byte> utf8Text, bool add, out PathId path)
    {
        using var text = new Internal.CharBuffer(stackalloc char[Internal.CharBuffer.StackLength], utf8Text.Length);
        int id = 0;
        bool success = PathTable.TranscodeUtf8(utf8Text, text.Span, out int length)
            && Resolve(text.Span[..length], add, out id) == PathTable.ParseStatus.Success;
        path = new PathId(id);
        return success;
    }

    private PathTable.ParseStatus Resolve(ReadOnlySpan<char> text, bool add, out int result)
    {
        result = 0;
        if (text.StartsWith('%'))
        {
            int end = text[1..].IndexOf('%');
            if (end < 0 || !_byNameSpan.TryGetValue(text.Slice(1, end), out int index))
            {
                return PathTable.ParseStatus.Invalid;
            }

            ReadOnlySpan<char> rest = text[(end + 2)..];
            if (!rest.IsEmpty)
            {
                if (!_table.IsSeparator(rest[0]))
                {
                    return PathTable.ParseStatus.Invalid;
                }

                // A leading separator would otherwise mean "relative to the drive root".
                rest = rest.TrimStart(_table.Style == PathStyle.Windows ? @"\/" : "/");
            }

            return _table.CombineCore(_rootIds[index], rest, out result, add);
        }

        if (_table.LooksFullyQualified(text))
        {
            return _table.ResolveAbsolute(text, add, out result);
        }

        return _defaultRoot >= 0 ? _table.CombineCore(_rootIds[_defaultRoot], text, out result, add) : PathTable.ParseStatus.Invalid;
    }

    /// <summary>Index of the deepest root containing node <paramref name="id"/>, or -1.</summary>
    private int FindRoot(int id)
    {
        int depth = _table.GetNodeDepth(id);
        if (depth < _minDepth)
        {
            return -1;
        }

        // No root is deeper than _maxDepth, so skip straight past those ancestors without checking them.
        while (depth > _maxDepth)
        {
            id = _table.GetParentIndex(id);
            depth--;
        }

        while (true)
        {
            int index = _rootIds.AsSpan().IndexOf(id);
            if (index >= 0)
            {
                return index;
            }

            if (--depth < _minDepth)
            {
                return -1;
            }

            id = _table.GetParentIndex(id);
        }
    }

    private int TokenizedLength(int index, int id)
    {
        int root = _rootIds[index];
        int tokenLength = _tokens[index].Length;
        if (root == id)
        {
            return index == _defaultRoot ? 1 : tokenLength;
        }

        return tokenLength + (tokenLength > 0 ? 1 : 0) + _table.RelativeLength(root, id);
    }

    /// <summary>Writes the formatted path; <paramref name="destination"/> must have exactly the formatted length.</summary>
    private void Write(int index, int id, Span<char> destination)
    {
        if (index < 0)
        {
            _table.WriteBackward(id, 0, destination);
        }
        else
        {
            int root = _rootIds[index];
            if (root == id && index == _defaultRoot)
            {
                destination[0] = '.';
            }
            else
            {
                string token = _tokens[index];
                token.CopyTo(destination);
                if (root != id)
                {
                    int position = token.Length;
                    if (position > 0)
                    {
                        destination[position++] = _table.Separator;
                    }

                    _table.WriteBackward(id, root, destination[position..]);
                }
            }
        }

        if (_separator != _table.Separator)
        {
            destination.Replace(_table.Separator, _separator);
        }
    }
}

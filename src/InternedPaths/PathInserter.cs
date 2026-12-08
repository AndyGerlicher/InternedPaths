using InternedPaths.Internal;

namespace InternedPaths;

/// <summary>
/// Resolves many paths against a base path, reusing the directories resolved for the previous path.
/// </summary>
/// <remarks>
/// <para>
/// Results are identical to <see cref="PathTable.Combine(PathId, ReadOnlySpan{char})"/>. The inserter remembers the
/// previous input and the node reached at each of its separators, so the next input resumes from the deepest separator
/// within the text both share and only resolves what follows. Listings in which consecutive paths share directories,
/// such as the sorted output of <c>git ls-files</c> or a directory walk, therefore hash and probe each directory once
/// rather than once per file. Input order never affects correctness, only speed.
/// </para>
/// <para>
/// Absolute or root-relative inputs, and inputs with <c>..</c> segments, are resolved without reuse.
/// </para>
/// <para>
/// An inserter is not thread-safe; use one per thread. The underlying <see cref="PathTable"/> remains safe to use
/// concurrently.
/// </para>
/// </remarks>
public sealed class PathInserter
{
    private readonly PathTable _table;
    private readonly int _base;

    private char[] _previous = new char[256];
    private int _previousLength;
    private int _previousResult;

    // Separator offsets in the previous input and the node resolved just before each; entry 0 (offset -1) is the base.
    private int[] _boundaryOffsets = new int[32];
    private int[] _boundaryIds = new int[32];
    private int _boundaryCount;

    private int[] _segmentEnds = new int[32];
    private char[] _utf16 = [];

    internal PathInserter(PathTable table, int basePath)
    {
        _table = table;
        _base = basePath;
        Reset();
    }

    /// <summary>Gets the table that paths are added to.</summary>
    public PathTable Table => _table;

    /// <summary>Gets the path that relative inputs are resolved against.</summary>
    public PathId BasePath => new(_base);

    /// <summary>
    /// Resolves <paramref name="path"/> against <see cref="BasePath"/>, adding the result if needed.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="path"/> is invalid.</exception>
    /// <exception cref="PathTooLongException">The resolved path is longer than <see cref="PathTable.MaxPathLength"/>.</exception>
    public PathId Add(ReadOnlySpan<char> path)
    {
        PathTable.ThrowIfFailed(AddCore(path, out int id), path);
        return new PathId(id);
    }

    /// <summary>
    /// Resolves <paramref name="path"/> against <see cref="BasePath"/>, adding the result if needed.
    /// </summary>
    /// <returns><see langword="false"/> if <paramref name="path"/> is invalid or too long; nothing is added in that case.</returns>
    public bool TryAdd(ReadOnlySpan<char> path, out PathId result)
    {
        bool success = AddCore(path, out int id) == PathTable.ParseStatus.Success;
        result = new PathId(id);
        return success;
    }

    /// <summary>
    /// Resolves a UTF-8 <paramref name="utf8Path"/> against <see cref="BasePath"/>, adding the result if needed.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="utf8Path"/> is not valid UTF-8 or is invalid.</exception>
    /// <exception cref="PathTooLongException">The resolved path is longer than <see cref="PathTable.MaxPathLength"/>.</exception>
    public PathId Add(ReadOnlySpan<byte> utf8Path)
    {
        PathTable.ParseStatus status = AddCore(utf8Path, out int id, out ReadOnlySpan<char> path);
        PathTable.ThrowIfFailed(status, path);
        return new PathId(id);
    }

    /// <summary>
    /// Resolves a UTF-8 <paramref name="utf8Path"/> against <see cref="BasePath"/>, adding the result if needed.
    /// </summary>
    /// <returns><see langword="false"/> if <paramref name="utf8Path"/> is not valid UTF-8, is invalid, or is too long.</returns>
    public bool TryAdd(ReadOnlySpan<byte> utf8Path, out PathId result)
    {
        bool success = AddCore(utf8Path, out int id, out _) == PathTable.ParseStatus.Success;
        result = new PathId(id);
        return success;
    }

    private PathTable.ParseStatus AddCore(ReadOnlySpan<byte> utf8Path, out int result, out ReadOnlySpan<char> path)
    {
        if (_utf16.Length < utf8Path.Length)
        {
            _utf16 = new char[Math.Max(utf8Path.Length, _utf16.Length * 2)];
        }

        if (!PathTable.TranscodeUtf8(utf8Path, _utf16, out int length))
        {
            path = default;
            result = 0;
            return PathTable.ParseStatus.InvalidUtf8;
        }

        path = _utf16.AsSpan(0, length);
        return AddCore(path, out result);
    }

    private PathTable.ParseStatus AddCore(ReadOnlySpan<char> text, out int result)
    {
        if (_table.LooksFullyQualified(text) || (text.Length > 0 && _table.IsSeparator(text[0])))
        {
            return Fallback(text, out result);
        }

        ReadOnlySpan<char> previous = _previous.AsSpan(0, _previousLength);
        int common = text.CommonPrefixLength(previous);
        if (common == text.Length && common == previous.Length)
        {
            result = _previousResult;
            return PathTable.ParseStatus.Success;
        }

        // The deepest separator inside the shared prefix; resolution is deterministic left to right, so the node
        // reached there for the previous input is also the node reached for this one.
        int boundary = _boundaryCount - 1;
        while (_boundaryOffsets[boundary] >= common)
        {
            boundary--;
        }

        int start = _boundaryIds[boundary];
        int resumeAt = _boundaryOffsets[boundary] + 1;
        ReadOnlySpan<char> rest = text[resumeAt..];
        if (rest.ContainsAny(_table.InvalidChars))
        {
            Reset();
            result = 0;
            return PathTable.ParseStatus.Invalid;
        }

        // Collect segment ends first, so that ".." can fall back and an overlong result adds nothing.
        int segmentCount = 0;
        long length = _table.GetNodeLength(start);
        bool needsSeparator = _table.GetNodeDepth(start) > 1;
        int position = resumeAt;
        while (position <= text.Length)
        {
            int separator = position < text.Length ? text[position..].IndexOfAny(_table.Separators) : -1;
            int end = separator < 0 ? text.Length : position + separator;
            ReadOnlySpan<char> segment = _table.NormalizeSegment(text[position..end]);
            if (segment is "..")
            {
                return Fallback(text, out result);
            }

            if (!segment.IsEmpty && segment is not ".")
            {
                length += (needsSeparator ? 1 : 0) + segment.Length;
                needsSeparator = true;
            }

            if (segmentCount == _segmentEnds.Length)
            {
                Array.Resize(ref _segmentEnds, segmentCount * 2);
            }

            _segmentEnds[segmentCount++] = end;
            position = end + 1;
        }

        if (length > PathTable.MaxPathLength)
        {
            Reset();
            result = 0;
            return PathTable.ParseStatus.TooLong;
        }

        _boundaryCount = boundary + 1;
        int id = start;
        bool parentIsNew = false;
        position = resumeAt;
        for (int i = 0; i < segmentCount; i++)
        {
            int end = _segmentEnds[i];
            ReadOnlySpan<char> segment = _table.NormalizeSegment(text[position..end]);
            if (!segment.IsEmpty && segment is not ".")
            {
                id = _table.GetOrAddChild(id, segment, ref parentIsNew);
            }

            if (end < text.Length)
            {
                AddBoundary(end, id);
            }

            position = end + 1;
        }

        if (_previous.Length < text.Length)
        {
            _previous = new char[Math.Max(text.Length, _previous.Length * 2)];
        }

        text.CopyTo(_previous);
        _previousLength = text.Length;
        _previousResult = id;
        result = id;
        return PathTable.ParseStatus.Success;
    }

    private PathTable.ParseStatus Fallback(ReadOnlySpan<char> text, out int result)
    {
        Reset();
        return _table.CombineCore(_base, text, out result);
    }

    private void AddBoundary(int offset, int id)
    {
        if (_boundaryCount == _boundaryOffsets.Length)
        {
            Array.Resize(ref _boundaryOffsets, _boundaryCount * 2);
            Array.Resize(ref _boundaryIds, _boundaryCount * 2);
        }

        _boundaryOffsets[_boundaryCount] = offset;
        _boundaryIds[_boundaryCount] = id;
        _boundaryCount++;
    }

    private void Reset()
    {
        _previousLength = 0;
        _previousResult = _base;
        _boundaryOffsets[0] = -1;
        _boundaryIds[0] = _base;
        _boundaryCount = 1;
    }
}

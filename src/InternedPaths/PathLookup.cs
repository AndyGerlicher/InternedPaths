using System.Buffers;

namespace InternedPaths;

/// <summary>
/// Finds many paths relative to a base path without adding anything, reusing the directories resolved for the previous
/// path. The read-only counterpart of <see cref="PathInserter"/>.
/// </summary>
/// <remarks>
/// <para>
/// Results are identical to <see cref="PathTable.TryGet(PathId, ReadOnlySpan{char}, out PathId)"/>. The lookup remembers
/// the previous input and the node reached at each of its separators, so the next input resumes from the deepest
/// separator within the text both share and only resolves what follows. Queries in which consecutive paths share
/// directories, such as the inputs of one build step or a sorted listing, therefore hash and probe each directory once
/// rather than once per path. Input order never affects correctness, only speed.
/// </para>
/// <para>
/// Absolute or root-relative inputs, and inputs with <c>..</c> segments, are resolved without reuse. After a miss, the
/// directories resolved before the missing component are still reused; misses themselves are never remembered, so a path
/// added to the table later is found by the next query.
/// </para>
/// <para>
/// A lookup is not thread-safe; use one per thread. The underlying <see cref="PathTable"/> remains safe to use
/// concurrently, including adding paths while a lookup is in use.
/// </para>
/// </remarks>
public sealed class PathLookup
{
    private readonly PathTable _table;
    private readonly int _base;

    // The previous input, or its prefix up to the separator before a missing component, and the node it resolves to.
    private char[] _previous = new char[256];
    private int _previousLength;
    private int _previousResult;

    // Separators in the previous input and the node resolved just before each; entry 0 (offset -1) is the base.
    private Boundary[] _boundaries = new Boundary[32];
    private int _boundaryCount;

    private char[] _utf16 = [];

    internal PathLookup(PathTable table, int basePath)
    {
        _table = table;
        _base = basePath;
        Reset();
    }

    /// <summary>Gets the table that paths are looked up in.</summary>
    public PathTable Table => _table;

    /// <summary>Gets the path that relative inputs are resolved against.</summary>
    public PathId BasePath => new(_base);

    /// <summary>
    /// Resolves <paramref name="path"/> against <see cref="BasePath"/> and finds the result without adding anything.
    /// </summary>
    /// <returns><see langword="false"/> if <paramref name="path"/> is invalid or the result is not in the table.</returns>
    public bool TryGet(ReadOnlySpan<char> path, out PathId result)
    {
        bool success = TryGetCore(path, out int id);
        result = new PathId(id);
        return success;
    }

    /// <summary>
    /// Resolves a UTF-8 <paramref name="utf8Path"/> against <see cref="BasePath"/> and finds the result without adding
    /// anything.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> if <paramref name="utf8Path"/> is not valid UTF-8, is invalid, or the result is not in the table.
    /// </returns>
    public bool TryGet(ReadOnlySpan<byte> utf8Path, out PathId result)
    {
        if (_utf16.Length < utf8Path.Length)
        {
            _utf16 = new char[Math.Max(utf8Path.Length, _utf16.Length * 2)];
        }

        int id = 0;
        bool success = PathTable.TranscodeUtf8(utf8Path, _utf16, out int length) && TryGetCore(_utf16.AsSpan(0, length), out id);
        result = new PathId(id);
        return success;
    }

    private bool TryGetCore(ReadOnlySpan<char> text, out int result)
    {
        PathTable table = _table;
        if (table.LooksFullyQualified(text) || (text.Length > 0 && table.IsSeparator(text[0])))
        {
            return Fallback(text, out result);
        }

        ReadOnlySpan<char> previous = _previous.AsSpan(0, _previousLength);
        int common = text.CommonPrefixLength(previous);
        if (common == text.Length && common == previous.Length)
        {
            result = _previousResult;
            return true;
        }

        // The deepest separator inside the shared prefix; resolution is deterministic left to right, so the node
        // reached there for the previous input is also the node reached for this one.
        Boundary[] boundaries = _boundaries;
        int count = _boundaryCount - 1;
        while (boundaries[count].Offset >= common)
        {
            count--;
        }

        int id = boundaries[count].Id;
        int position = boundaries[count].Offset + 1;
        count++;

        // The shared prefix was already validated with the previous input.
        if (text[position..].ContainsAny(table.InvalidChars))
        {
            result = 0;
            return false;
        }

        SearchValues<char> separators = table.Separators;
        while (true)
        {
            int separator = text[position..].IndexOfAny(separators);
            int end = separator < 0 ? text.Length : position + separator;
            ReadOnlySpan<char> segment = table.NormalizeSegment(text[position..end]);
            if (!segment.IsEmpty && segment is not ".")
            {
                if (segment is "..")
                {
                    return Fallback(text, out result);
                }

                int child = table.FindChild(id, segment);
                if (child < 0)
                {
                    // A later ".." could still cancel the missing component.
                    if (text[end..].Contains("..", StringComparison.Ordinal))
                    {
                        return Fallback(text, out result);
                    }

                    // Keep the directories resolved so far: the prefix ending at this component's separator.
                    _boundaryCount = count;
                    Remember(text, common, position, id);
                    result = 0;
                    return false;
                }

                id = child;
            }

            if (end == text.Length)
            {
                break;
            }

            if (count == boundaries.Length)
            {
                Array.Resize(ref _boundaries, count * 2);
                boundaries = _boundaries;
            }

            boundaries[count++] = new Boundary(end, id);
            position = end + 1;
        }

        _boundaryCount = count;
        Remember(text, common, text.Length, id);
        result = id;
        return true;
    }

    private bool Fallback(ReadOnlySpan<char> text, out int result)
    {
        Reset();
        return _table.CombineCore(_base, text, out result, add: false) == PathTable.ParseStatus.Success;
    }

    /// <summary>
    /// Records <c>text[..length]</c>, which resolves to <paramref name="id"/>, as the previous input. Its first
    /// <paramref name="common"/> characters are already in place.
    /// </summary>
    private void Remember(ReadOnlySpan<char> text, int common, int length, int id)
    {
        if (length > common)
        {
            if (_previous.Length < length)
            {
                Array.Resize(ref _previous, Math.Max(length, _previous.Length * 2));
            }

            text[common..length].CopyTo(_previous.AsSpan(common));
        }

        _previousLength = length;
        _previousResult = id;
    }

    private void Reset()
    {
        _previousLength = 0;
        _previousResult = _base;
        _boundaries[0] = new Boundary(-1, _base);
        _boundaryCount = 1;
    }

    private readonly record struct Boundary(int Offset, int Id);
}

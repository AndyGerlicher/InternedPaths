using System.Collections;
using System.Numerics;

namespace InternedPaths;

/// <summary>
/// A set of <see cref="PathId"/>s stored as a bitmap indexed by the id.
/// </summary>
/// <remarks>
/// <para>
/// Each possible id costs one bit, in chunks of <see cref="ChunkSize"/> ids that are allocated the first time one of
/// their ids is added, so a set over a table of a million paths takes at most 128 KB. Membership is a shift and a mask;
/// there is no hashing. Use it for sets such as modified files or visited graph nodes.
/// </para>
/// <para>
/// Enumeration is in ascending id order. Like <see cref="HashSet{T}"/>, a set supports concurrent readers but no writer
/// concurrent with any other access.
/// </para>
/// </remarks>
public sealed class PathSet : IReadOnlyCollection<PathId>
{
    /// <summary>Gets the number of ids in a chunk.</summary>
    public const int ChunkSize = 1 << ChunkShift;

    private const int ChunkShift = 12;
    private const int WordsPerChunk = ChunkSize / 64;

    private ulong[]?[] _chunks = [];
    private int _count;
    private int _version;

    /// <summary>Creates an empty set for ids from <paramref name="table"/>.</summary>
    public PathSet(PathTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        Table = table;
    }

    /// <summary>Gets the table whose ids this set holds.</summary>
    public PathTable Table { get; }

    /// <inheritdoc/>
    public int Count => _count;

    /// <summary>Determines whether the set contains <paramref name="path"/>.</summary>
    public bool Contains(PathId path)
    {
        int id = Table.Validate(path);
        int chunk = id >> ChunkShift;
        return chunk < _chunks.Length && _chunks[chunk] is { } bits && (bits[(id >> 6) & (WordsPerChunk - 1)] & (1UL << id)) != 0;
    }

    /// <summary>Adds <paramref name="path"/>.</summary>
    /// <returns><see langword="false"/> if the set already contained it.</returns>
    public bool Add(PathId path)
    {
        int id = Table.Validate(path);
        int chunk = id >> ChunkShift;
        if (chunk >= _chunks.Length)
        {
            Array.Resize(ref _chunks, Math.Max(chunk + 1, _chunks.Length * 2));
        }

        ref ulong word = ref (_chunks[chunk] ??= new ulong[WordsPerChunk])[(id >> 6) & (WordsPerChunk - 1)];
        ulong mask = 1UL << id;
        if ((word & mask) != 0)
        {
            return false;
        }

        word |= mask;
        _count++;
        _version++;
        return true;
    }

    /// <summary>Removes <paramref name="path"/>.</summary>
    /// <returns><see langword="false"/> if the set did not contain it.</returns>
    public bool Remove(PathId path)
    {
        int id = Table.Validate(path);
        int chunk = id >> ChunkShift;
        if (chunk >= _chunks.Length || _chunks[chunk] is not { } bits)
        {
            return false;
        }

        ref ulong word = ref bits[(id >> 6) & (WordsPerChunk - 1)];
        ulong mask = 1UL << id;
        if ((word & mask) == 0)
        {
            return false;
        }

        word &= ~mask;
        _count--;
        _version++;
        return true;
    }

    /// <summary>Removes all ids and releases their storage.</summary>
    public void Clear()
    {
        _chunks = [];
        _count = 0;
        _version++;
    }

    /// <summary>Enumerates the ids in ascending order.</summary>
    public Enumerator GetEnumerator() => new(this);

    IEnumerator<PathId> IEnumerable<PathId>.GetEnumerator() => GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>Enumerates the ids of a <see cref="PathSet"/> in ascending order.</summary>
    public struct Enumerator : IEnumerator<PathId>
    {
        private readonly PathSet _set;
        private readonly int _version;
        private int _word;
        private ulong _bits;

        internal Enumerator(PathSet set)
        {
            _set = set;
            _version = set._version;
            _word = -1;
            _bits = 0;
            Current = default;
        }

        /// <inheritdoc/>
        public PathId Current { get; private set; }

        readonly object IEnumerator.Current => Current;

        /// <inheritdoc/>
        public bool MoveNext()
        {
            if (_version != _set._version)
            {
                throw new InvalidOperationException("The set was modified during enumeration.");
            }

            int totalWords = _set._chunks.Length * WordsPerChunk;
            while (_bits == 0)
            {
                if (++_word >= totalWords)
                {
                    return false;
                }

                ulong[]? bits = _set._chunks[_word / WordsPerChunk];
                if (bits is null)
                {
                    _word += WordsPerChunk - 1 - (_word % WordsPerChunk);
                    continue;
                }

                _bits = bits[_word % WordsPerChunk];
            }

            Current = new PathId((_word * 64) + BitOperations.TrailingZeroCount(_bits));
            _bits &= _bits - 1;
            return true;
        }

        /// <inheritdoc/>
        public readonly void Reset() => throw new NotSupportedException();

        /// <inheritdoc/>
        public readonly void Dispose()
        {
        }
    }
}

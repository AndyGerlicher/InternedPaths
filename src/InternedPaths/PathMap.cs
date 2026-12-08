using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;

namespace InternedPaths;

/// <summary>
/// A dictionary keyed by <see cref="PathId"/> that stores values in dense arrays indexed by the id.
/// </summary>
/// <remarks>
/// <para>
/// Path ids are small consecutive integers, so values are kept in chunks of <see cref="ChunkSize"/> slots indexed
/// directly by the id, with a presence bit per slot. There are no hashes, buckets or per-entry objects. A chunk is
/// allocated the first time one of its slots is set; memory is proportional to the range of ids used, not to
/// <see cref="Count"/>. This suits data attached to most paths of a table, such as per-file content hashes.
/// </para>
/// <para>
/// Enumeration is in ascending id order. Like <see cref="Dictionary{TKey, TValue}"/>, a map supports concurrent readers
/// but no writer concurrent with any other access.
/// </para>
/// </remarks>
/// <typeparam name="TValue">The type of the values.</typeparam>
public sealed class PathMap<TValue> : IReadOnlyDictionary<PathId, TValue>
{
    /// <summary>Gets the number of slots in a chunk.</summary>
    public const int ChunkSize = 1 << ChunkShift;

    private const int ChunkShift = 10;
    private const int ChunkMask = ChunkSize - 1;
    private const int WordsPerChunk = ChunkSize / 64;

    private TValue[]?[] _values = [];
    private ulong[]?[] _present = [];
    private int _count;
    private int _version;

    /// <summary>
    /// Creates an empty map for ids from <paramref name="table"/>.
    /// </summary>
    public PathMap(PathTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        Table = table;
    }

    /// <summary>Gets the table whose ids key this map.</summary>
    public PathTable Table { get; }

    /// <inheritdoc/>
    public int Count => _count;

    /// <inheritdoc/>
    public IEnumerable<PathId> Keys
    {
        get
        {
            foreach (KeyValuePair<PathId, TValue> entry in this)
            {
                yield return entry.Key;
            }
        }
    }

    /// <inheritdoc/>
    public IEnumerable<TValue> Values
    {
        get
        {
            foreach (KeyValuePair<PathId, TValue> entry in this)
            {
                yield return entry.Value;
            }
        }
    }

    /// <summary>Gets or sets the value for <paramref name="path"/>.</summary>
    /// <exception cref="KeyNotFoundException">Getting a value for a path that has none.</exception>
    public TValue this[PathId path]
    {
        get
        {
            if (!TryGetValue(path, out TValue? value))
            {
                throw new KeyNotFoundException($"{path} has no value in the map.");
            }

            return value;
        }

        set => GetValueRefOrAddDefault(path, out _) = value;
    }

    /// <inheritdoc/>
    public bool ContainsKey(PathId path)
    {
        int id = Table.Validate(path);
        int chunk = id >> ChunkShift;
        return chunk < _present.Length && _present[chunk] is { } present && IsSet(present, id & ChunkMask);
    }

    /// <inheritdoc/>
    public bool TryGetValue(PathId path, [MaybeNullWhen(false)] out TValue value)
    {
        int id = Table.Validate(path);
        int chunk = id >> ChunkShift;
        if (chunk < _present.Length && _present[chunk] is { } present && IsSet(present, id & ChunkMask))
        {
            value = _values[chunk]![id & ChunkMask];
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>Adds a value for <paramref name="path"/> if it has none.</summary>
    /// <returns><see langword="false"/> if <paramref name="path"/> already has a value.</returns>
    public bool TryAdd(PathId path, TValue value)
    {
        ref TValue slot = ref GetValueRefOrAddDefault(path, out bool exists);
        if (exists)
        {
            return false;
        }

        slot = value;
        return true;
    }

    /// <summary>
    /// Gets a reference to the value for <paramref name="path"/>, adding a default value first if it has none.
    /// The reference is valid until the map is cleared.
    /// </summary>
    public ref TValue GetValueRefOrAddDefault(PathId path, out bool exists)
    {
        int id = Table.Validate(path);
        int chunk = id >> ChunkShift;
        int slot = id & ChunkMask;
        if (chunk >= _present.Length)
        {
            int length = Math.Max(chunk + 1, _present.Length * 2);
            Array.Resize(ref _present, length);
            Array.Resize(ref _values, length);
        }

        ulong[] present = _present[chunk] ??= new ulong[WordsPerChunk];
        TValue[] values = _values[chunk] ??= new TValue[ChunkSize];
        exists = IsSet(present, slot);
        if (!exists)
        {
            present[slot >> 6] |= 1UL << slot;
            _count++;
            _version++;
        }

        return ref values[slot];
    }

    /// <summary>Removes the value for <paramref name="path"/>.</summary>
    /// <returns><see langword="false"/> if <paramref name="path"/> had no value.</returns>
    public bool Remove(PathId path)
    {
        int id = Table.Validate(path);
        int chunk = id >> ChunkShift;
        int slot = id & ChunkMask;
        if (chunk >= _present.Length || _present[chunk] is not { } present || !IsSet(present, slot))
        {
            return false;
        }

        present[slot >> 6] &= ~(1UL << slot);
        _values[chunk]![slot] = default!;
        _count--;
        _version++;
        return true;
    }

    /// <summary>Removes all values and releases their storage.</summary>
    public void Clear()
    {
        _values = [];
        _present = [];
        _count = 0;
        _version++;
    }

    /// <summary>Enumerates the entries in ascending id order.</summary>
    public Enumerator GetEnumerator() => new(this);

    IEnumerator<KeyValuePair<PathId, TValue>> IEnumerable<KeyValuePair<PathId, TValue>>.GetEnumerator() => GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private static bool IsSet(ulong[] present, int slot) => (present[slot >> 6] & (1UL << slot)) != 0;

    /// <summary>Enumerates the entries of a <see cref="PathMap{TValue}"/> in ascending id order.</summary>
    public struct Enumerator : IEnumerator<KeyValuePair<PathId, TValue>>
    {
        private readonly PathMap<TValue> _map;
        private readonly int _version;
        private int _word;
        private ulong _bits;

        internal Enumerator(PathMap<TValue> map)
        {
            _map = map;
            _version = map._version;
            _word = -1;
            _bits = 0;
            Current = default;
        }

        /// <inheritdoc/>
        public KeyValuePair<PathId, TValue> Current { get; private set; }

        readonly object IEnumerator.Current => Current;

        /// <inheritdoc/>
        public bool MoveNext()
        {
            if (_version != _map._version)
            {
                throw new InvalidOperationException("The map was modified during enumeration.");
            }

            int totalWords = _map._present.Length * WordsPerChunk;
            while (_bits == 0)
            {
                if (++_word >= totalWords)
                {
                    return false;
                }

                ulong[]? present = _map._present[_word / WordsPerChunk];
                if (present is null)
                {
                    _word += WordsPerChunk - 1 - (_word % WordsPerChunk);
                    continue;
                }

                _bits = present[_word % WordsPerChunk];
            }

            int id = (_word * 64) + BitOperations.TrailingZeroCount(_bits);
            _bits &= _bits - 1;
            Current = new(new PathId(id), _map._values[id >> ChunkShift]![id & ChunkMask]);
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

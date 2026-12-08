using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace InternedPaths.Internal;

/// <summary>
/// Append-only, thread-safe intern table for path components ("atoms").
/// </summary>
/// <remarks>
/// <para>
/// Text is packed into shared 64 KB pages: pure-ASCII atoms take one byte per character and all
/// others are stored as UTF-16. Path components are overwhelmingly ASCII, so this roughly halves the
/// character footprint compared with <see cref="string"/> and removes the per-string object header.
/// </para>
/// <para>
/// Equality follows the table's comparison. In a case-insensitive table, atoms that differ only by case
/// share one id and keep the casing that was inserted first. As a result, two path components are equal
/// exactly when their atom ids are equal, which lets <see cref="PathTable"/> key its nodes on plain integers.
/// </para>
/// </remarks>
internal sealed class AtomTable
{
    private const int PageSize = 1 << PageOffsetBits;
    private const int PageOffsetBits = 16;
    private const int MaxPages = 1 << (31 - PageOffsetBits);
    private const int DedicatedPageThreshold = 4 * 1024;
    private const int Utf16Flag = int.MinValue;

    private struct Entry
    {
        public int Hash;

        /// <summary>Page index in the upper bits, byte offset within the page in the lower <see cref="PageOffsetBits"/>.</summary>
        public int Location;

        public int LengthAndFlags;
    }

    private readonly ChunkedList<Entry> _entries = new(chunkShift: 12);
    private readonly ChunkedList<byte[]> _pages = new(chunkShift: 10);
    private readonly HashIndex _index = new();
    private readonly Lock _writeLock = new();
    private byte[]? _currentPage;
    private int _currentPageIndex;
    private int _currentPageOffset;
    private long _pageBytes;
    private long _textBytes;

    public AtomTable(bool ignoreCase)
    {
        IgnoreCase = ignoreCase;
        Comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    }

    public bool IgnoreCase { get; }

    public StringComparison Comparison { get; }

    public int Count => _entries.Count;

    public long TextBytes => Volatile.Read(ref _textBytes);

    public long AllocatedBytes =>
        _entries.AllocatedBytes + _pages.AllocatedBytes + Volatile.Read(ref _pageBytes) + _index.AllocatedBytes;

    public int TryGet(ReadOnlySpan<char> value) => TryGet(value, ComputeHash(value));

    public int TryGet(ReadOnlySpan<char> value, int hash) => _index.Find(hash, new Matcher(this, value, hash));

    public int GetOrAdd(ReadOnlySpan<char> value) => GetOrAdd(value, ComputeHash(value));

    /// <summary>
    /// Adds or finds <paramref name="value"/>, whose hash from <see cref="ComputeHash"/> is <paramref name="hash"/>.
    /// </summary>
    public int GetOrAdd(ReadOnlySpan<char> value, int hash)
    {
        int id = _index.Find(hash, new Matcher(this, value, hash));
        if (id >= 0)
        {
            return id;
        }

        lock (_writeLock)
        {
            id = _index.Find(hash, new Matcher(this, value, hash));
            if (id < 0)
            {
                id = Append(value, hash);
                _index.Add(hash, id, new Hasher(_entries));
            }

            return id;
        }
    }

    /// <summary>
    /// Hashes text consistently with the table's comparison.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int ComputeHash(ReadOnlySpan<char> value) =>
        IgnoreCase ? string.GetHashCode(value, StringComparison.OrdinalIgnoreCase) : string.GetHashCode(value);

    /// <summary>
    /// Determines whether atom <paramref name="id"/> is <paramref name="value"/>, whose hash is <paramref name="hash"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Matches(int id, int hash, ReadOnlySpan<char> value)
    {
        ref Entry entry = ref _entries[id];
        if (entry.Hash != hash || (entry.LengthAndFlags & int.MaxValue) != value.Length)
        {
            return false;
        }

        byte[] page = _pages[entry.Location >>> PageOffsetBits];
        ref byte data = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(page), entry.Location & (PageSize - 1));
        if (entry.LengthAndFlags < 0)
        {
            return MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<byte, char>(ref data), value.Length).Equals(value, Comparison);
        }

        ReadOnlySpan<byte> ascii = MemoryMarshal.CreateReadOnlySpan(ref data, value.Length);

        // Non-ASCII text never equals ASCII text under OrdinalIgnoreCase, so ASCII rules suffice here.
        return IgnoreCase ? Ascii.EqualsIgnoreCase(ascii, value) : Ascii.Equals(ascii, value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetLength(int id) => _entries[id].LengthAndFlags & int.MaxValue;

    public int GetHashCode(int id) => _entries[id].Hash;

    /// <summary>Gets whether the atom is stored as ASCII.</summary>
    public bool IsAscii(int id) => _entries[id].LengthAndFlags >= 0;

    /// <summary>Copies an ASCII atom's bytes to <paramref name="destination"/>; the atom must be ASCII.</summary>
    public int CopyAscii(int id, Span<byte> destination)
    {
        ReadOnlySpan<byte> data = GetData(id, out _, out _);
        data.CopyTo(destination);
        return data.Length;
    }

    public int CopyTo(int id, Span<char> destination) => CopyTo(id, 0, destination);

    public int CopyTo(int id, int start, Span<char> destination)
    {
        ReadOnlySpan<byte> data = GetData(id, out int length, out bool utf16);
        int count = length - start;
        if (utf16)
        {
            MemoryMarshal.Cast<byte, char>(data).Slice(start, count).CopyTo(destination);
        }
        else
        {
            Ascii.ToUtf16(data.Slice(start, count), destination, out _);
        }

        return count;
    }

    public string GetString(int id, int start = 0)
    {
        int length = GetLength(id) - start;
        return length == 0
            ? string.Empty
            : string.Create(length, (Table: this, Id: id, Start: start), static (span, state) => state.Table.CopyTo(state.Id, state.Start, span));
    }

    public int GetUtf8Length(int id)
    {
        ReadOnlySpan<byte> data = GetData(id, out int length, out bool utf16);
        return utf16 ? Encoding.UTF8.GetByteCount(MemoryMarshal.Cast<byte, char>(data)) : length;
    }

    /// <summary>
    /// Writes the atom as UTF-8. ASCII atoms are copied verbatim, since ASCII is valid UTF-8.
    /// </summary>
    public int CopyToUtf8(int id, Span<byte> destination)
    {
        ReadOnlySpan<byte> data = GetData(id, out _, out bool utf16);
        if (utf16)
        {
            return Encoding.UTF8.GetBytes(MemoryMarshal.Cast<byte, char>(data), destination);
        }

        data.CopyTo(destination);
        return data.Length;
    }

    public int LastIndexOf(int id, char value)
    {
        ReadOnlySpan<byte> data = GetData(id, out _, out bool utf16);
        if (utf16)
        {
            return MemoryMarshal.Cast<byte, char>(data).LastIndexOf(value);
        }

        return char.IsAscii(value) ? data.LastIndexOf((byte)value) : -1;
    }

    public bool Equals(int id, ReadOnlySpan<char> value) => Equals(id, 0, value);

    /// <summary>
    /// Determines whether the atom's characters starting at <paramref name="start"/> equal <paramref name="value"/>
    /// under the table's comparison.
    /// </summary>
    public bool Equals(int id, int start, ReadOnlySpan<char> value)
    {
        ReadOnlySpan<byte> data = GetData(id, out int length, out bool utf16);
        if (length - start != value.Length)
        {
            return false;
        }

        if (utf16)
        {
            return MemoryMarshal.Cast<byte, char>(data)[start..].Equals(value, Comparison);
        }

        data = data[start..];

        // Non-ASCII text never equals ASCII text under OrdinalIgnoreCase, so ASCII rules suffice here.
        return IgnoreCase ? Ascii.EqualsIgnoreCase(data, value) : Ascii.Equals(data, value);
    }

    /// <summary>
    /// Orders two atoms under the table's comparison.
    /// </summary>
    public int Compare(int x, int y)
    {
        if (x == y)
        {
            return 0;
        }

        ReadOnlySpan<byte> xData = GetData(x, out int xLength, out bool xUtf16);
        ReadOnlySpan<byte> yData = GetData(y, out int yLength, out bool yUtf16);
        if (!xUtf16 && !yUtf16)
        {
            // Byte order equals UTF-16 code unit order for ASCII.
            return IgnoreCase ? CompareAsciiIgnoreCase(xData, yData) : xData.SequenceCompareTo(yData);
        }

        using var xBuffer = new CharBuffer(stackalloc char[CharBuffer.StackLength], xLength);
        using var yBuffer = new CharBuffer(stackalloc char[CharBuffer.StackLength], yLength);
        ReadOnlySpan<char> xChars = Widen(xData, xUtf16, xBuffer.Span);
        ReadOnlySpan<char> yChars = Widen(yData, yUtf16, yBuffer.Span);
        return xChars.CompareTo(yChars, Comparison);
    }

    /// <summary>
    /// Orders ASCII text as <see cref="StringComparison.OrdinalIgnoreCase"/> does: by code unit after uppercasing letters.
    /// </summary>
    private static int CompareAsciiIgnoreCase(ReadOnlySpan<byte> x, ReadOnlySpan<byte> y)
    {
        int length = Math.Min(x.Length, y.Length);

        // Skip the identical prefix with a vectorized scan; names that differ usually differ early or only in case.
        for (int i = x[..length].CommonPrefixLength(y[..length]); i < length; i++)
        {
            int a = x[i];
            int b = y[i];
            if (a != b)
            {
                a -= (uint)(a - 'a') <= 'z' - 'a' ? 0x20 : 0;
                b -= (uint)(b - 'a') <= 'z' - 'a' ? 0x20 : 0;
                if (a != b)
                {
                    return a - b;
                }
            }
        }

        return x.Length - y.Length;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ReadOnlySpan<byte> GetData(int id, out int length, out bool utf16)
    {
        ref Entry entry = ref _entries[id];
        length = entry.LengthAndFlags & int.MaxValue;
        utf16 = entry.LengthAndFlags < 0;
        byte[] page = _pages[entry.Location >>> PageOffsetBits];
        return MemoryMarshal.CreateReadOnlySpan(
            ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(page), entry.Location & (PageSize - 1)),
            utf16 ? length * sizeof(char) : length);
    }

    private static ReadOnlySpan<char> Widen(ReadOnlySpan<byte> data, bool utf16, Span<char> buffer)
    {
        if (utf16)
        {
            return MemoryMarshal.Cast<byte, char>(data);
        }

        Ascii.ToUtf16(data, buffer, out int written);
        return buffer[..written];
    }

    private int Append(ReadOnlySpan<char> value, int hash)
    {
        bool ascii = Ascii.IsValid(value);
        int byteCount = ascii ? value.Length : checked(value.Length * sizeof(char));

        int page;
        int offset;
        if (_pages.Count >= MaxPages)
        {
            throw new InvalidOperationException("The path component table is full.");
        }

        if (byteCount > DedicatedPageThreshold)
        {
            page = _pages.Add(new byte[byteCount]);
            offset = 0;
            Volatile.Write(ref _pageBytes, _pageBytes + byteCount);
        }
        else
        {
            // UTF-16 text is 2-byte aligned so it can be reinterpreted as chars.
            offset = ascii ? _currentPageOffset : (_currentPageOffset + 1) & ~1;
            if (_currentPage is null || offset + byteCount > PageSize)
            {
                _currentPage = new byte[PageSize];
                _currentPageIndex = _pages.Add(_currentPage);
                Volatile.Write(ref _pageBytes, _pageBytes + PageSize);
                offset = 0;
            }

            page = _currentPageIndex;
            _currentPageOffset = offset + byteCount;
        }

        Span<byte> destination = _pages[page].AsSpan(offset, byteCount);
        if (ascii)
        {
            Ascii.FromUtf16(value, destination, out _);
        }
        else
        {
            MemoryMarshal.AsBytes(value).CopyTo(destination);
        }

        Volatile.Write(ref _textBytes, _textBytes + byteCount);
        return _entries.Add(new Entry
        {
            Hash = hash,
            Location = (page << PageOffsetBits) | offset,
            LengthAndFlags = value.Length | (ascii ? 0 : Utf16Flag),
        });
    }

    private readonly struct Hasher(ChunkedList<Entry> entries) : IIndexHasher
    {
        public int GetHash(int id) => entries[id].Hash;
    }

    private readonly ref struct Matcher : IIndexMatcher
    {
        private readonly AtomTable _table;
        private readonly ReadOnlySpan<char> _value;
        private readonly int _hash;

        public Matcher(AtomTable table, ReadOnlySpan<char> value, int hash)
        {
            _table = table;
            _value = value;
            _hash = hash;
        }

        public bool Matches(int id) => _table.Matches(id, _hash, _value);
    }
}

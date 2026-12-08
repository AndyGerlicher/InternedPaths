using System.Buffers;

namespace InternedPaths.Internal;

/// <summary>
/// Character scratch buffer that starts on the stack and falls back to <see cref="ArrayPool{T}"/>.
/// </summary>
internal ref struct CharBuffer
{
    public const int StackLength = 256;

    private char[]? _rented;

    public CharBuffer(Span<char> stackBuffer, int length)
    {
        if (length <= stackBuffer.Length)
        {
            Span = stackBuffer[..length];
        }
        else
        {
            _rented = ArrayPool<char>.Shared.Rent(length);
            Span = _rented.AsSpan(0, length);
        }
    }

    public Span<char> Span { get; }

    public void Dispose()
    {
        if (_rented is not null)
        {
            ArrayPool<char>.Shared.Return(_rented);
            _rented = null;
        }
    }
}

/// <summary>
/// Growable list of segment ranges that starts on the stack and falls back to <see cref="ArrayPool{T}"/>.
/// </summary>
internal ref struct SegmentList
{
    private Span<Range> _items;
    private Range[]? _rented;

    public SegmentList(Span<Range> initial)
    {
        _items = initial;
    }

    public int Count { get; private set; }

    public readonly Range this[int index] => _items[index];

    public void Push(Range range)
    {
        if (Count == _items.Length)
        {
            Range[] grown = ArrayPool<Range>.Shared.Rent(Math.Max(16, _items.Length * 2));
            _items.CopyTo(grown);
            if (_rented is not null)
            {
                ArrayPool<Range>.Shared.Return(_rented);
            }

            _rented = grown;
            _items = grown;
        }

        _items[Count++] = range;
    }

    public bool TryPop()
    {
        if (Count == 0)
        {
            return false;
        }

        Count--;
        return true;
    }

    public void Dispose()
    {
        if (_rented is not null)
        {
            ArrayPool<Range>.Shared.Return(_rented);
            _rented = null;
        }
    }
}

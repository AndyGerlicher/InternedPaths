using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace InternedPaths.Internal;

/// <summary>
/// Append-only list stored as fixed-size chunks.
/// </summary>
/// <remarks>
/// Elements never move once added, so a <c>ref</c> to an element stays valid for the lifetime of the
/// list and readers never observe a resize. Appends must be serialized by the caller; reads are lock-free.
/// A reader must obtain an index through an acquiring read (for example from <see cref="HashIndex"/>)
/// so that the chunk holding it is visible.
/// </remarks>
internal sealed class ChunkedList<T>
{
    private readonly int _chunkShift;
    private readonly int _chunkMask;
    private T[]?[] _chunks = new T[]?[4];
    private int _count;
    private int _allocatedChunks;

    public ChunkedList(int chunkShift)
    {
        _chunkShift = chunkShift;
        _chunkMask = (1 << chunkShift) - 1;
    }

    public int Count => Volatile.Read(ref _count);

    public long AllocatedBytes =>
        ((long)Volatile.Read(ref _allocatedChunks) << _chunkShift) * Unsafe.SizeOf<T>()
        + ((long)Volatile.Read(ref _chunks).Length * IntPtr.Size);

    /// <summary>
    /// Gets a reference to the element at <paramref name="index"/>. The index is not range checked; callers
    /// only pass indices that were previously returned by <see cref="Add"/>.
    /// </summary>
    public ref T this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            T[] chunk = _chunks[index >> _chunkShift]!;
            return ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(chunk), index & _chunkMask);
        }
    }

    /// <summary>
    /// Appends an element and returns its index. Callers must serialize calls to this method.
    /// </summary>
    public int Add(in T item)
    {
        int index = _count;
        if (index == int.MaxValue)
        {
            throw new InvalidOperationException("The table is full.");
        }

        int chunkIndex = index >> _chunkShift;
        T[]?[] chunks = _chunks;
        if (chunkIndex == chunks.Length)
        {
            var grown = new T[]?[chunks.Length * 2];
            Array.Copy(chunks, grown, chunks.Length);
            Volatile.Write(ref _chunks, grown);
            chunks = grown;
        }

        T[]? chunk = chunks[chunkIndex];
        if (chunk is null)
        {
            chunk = new T[1 << _chunkShift];
            chunks[chunkIndex] = chunk;
            Volatile.Write(ref _allocatedChunks, _allocatedChunks + 1);
        }

        chunk[index & _chunkMask] = item;
        Volatile.Write(ref _count, index + 1);
        return index;
    }
}

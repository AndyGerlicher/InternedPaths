using System.Numerics;
using System.Runtime.CompilerServices;

namespace InternedPaths.Internal;

/// <summary>
/// Supplies the stored hash of an entry, used when the index is resized.
/// </summary>
internal interface IIndexHasher
{
    int GetHash(int id);
}

/// <summary>
/// Decides whether the entry with a given id matches the key being looked up.
/// </summary>
internal interface IIndexMatcher
{
    bool Matches(int id);
}

/// <summary>
/// Append-only open-addressing hash index from a key to an entry id.
/// </summary>
/// <remarks>
/// <para>
/// Slots hold only <c>id + 1</c> (zero means empty), so the index costs 4 bytes per slot; the owner keeps or
/// recomputes hashes. With a load factor of at most 3/4 this is 5.3 to 10.7 bytes per entry.
/// </para>
/// <para>
/// Reads are lock-free. Writers must be serialized by the caller. A resize publishes a new slot array and
/// never writes to the old one again; a reader still probing the old array can miss a newer entry, in which
/// case the caller falls back to its locked path and probes again.
/// </para>
/// </remarks>
internal sealed class HashIndex
{
    private int[] _slots;
    private int _count;

    public HashIndex(int initialCapacity = 256)
    {
        _slots = new int[BitOperations.RoundUpToPowerOf2((uint)Math.Max(initialCapacity, 16))];
    }

    public long AllocatedBytes => (long)Volatile.Read(ref _slots).Length * sizeof(int);

    /// <summary>
    /// Returns the id of the first entry on <paramref name="hash"/>'s probe sequence accepted by
    /// <paramref name="matcher"/>, or -1.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Find<TMatcher>(int hash, TMatcher matcher)
        where TMatcher : IIndexMatcher, allows ref struct
    {
        int[] slots = Volatile.Read(ref _slots);
        int mask = slots.Length - 1;
        int i = hash & mask;
        while (true)
        {
            int slot = Volatile.Read(ref slots[i]);
            if (slot == 0)
            {
                return -1;
            }

            if (matcher.Matches(slot - 1))
            {
                return slot - 1;
            }

            i = (i + 1) & mask;
        }
    }

    /// <summary>
    /// Adds an entry. The caller must hold the owning table's write lock and must have verified the key is absent.
    /// </summary>
    public void Add<THasher>(int hash, int id, THasher hasher)
        where THasher : IIndexHasher
    {
        int[] slots = _slots;

        // Keep the load factor at or below 3/4 so probe sequences stay short and always terminate.
        if (_count + 1 > (slots.Length >> 1) + (slots.Length >> 2))
        {
            var grown = new int[checked(slots.Length * 2)];
            foreach (int slot in slots)
            {
                if (slot != 0)
                {
                    Insert(grown, hasher.GetHash(slot - 1), slot);
                }
            }

            Volatile.Write(ref _slots, grown);
            slots = grown;
        }

        Insert(slots, hash, id + 1);
        _count++;
    }

    private static void Insert(int[] slots, int hash, int slot)
    {
        int mask = slots.Length - 1;
        int i = hash & mask;
        while (slots[i] != 0)
        {
            i = (i + 1) & mask;
        }

        Volatile.Write(ref slots[i], slot);
    }
}

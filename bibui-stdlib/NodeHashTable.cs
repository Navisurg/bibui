using System.Numerics;

namespace Bibui.Stdlib;

/// <summary>
/// A hash table from a 64-bit key to a node index: how a node is found by a
/// key that is not its index, such as a hash of content or two numbers packed
/// into one. The nodes themselves are the owner's, in a span of their own
/// (see <c>Lists.cs</c>); the table holds only their indices. A node index is
/// greater than 0, and 0, the nil node, is the answer for a key the table does
/// not hold.
///
/// <code>
/// var table = NodeHashTable.Create(arena);
/// NodeHashTable.Set(ref table, key, node);
/// int found = NodeHashTable.NodeFromKey(table, key);   // 0: not there
/// NodeHashTable.Remove(ref table, key);
/// </code>
///
/// <para>Every key is valid, 0 included. A key holds one node: setting it again
/// replaces the node. A key that is a hash is trusted as the node's identity;
/// a caller whose node holds more of its key compares it there, and a
/// mismatch is a miss whose new node replaces the old one under the key.</para>
///
/// <para>Open addressing with linear probing: a key's first slot is the top
/// bits of its product with 2^64 divided by the golden ratio, so keys that
/// differ only in their low bits (small numbers packed together) still spread;
/// a key already there or the slot to put it in is found by stepping one slot
/// on from there. A removed key leaves a tombstone, which lookups step past
/// and a later key reuses. At most half the slots are used, live or
/// tombstone, so every probe ends at an empty slot. When a new key would pass
/// that, the table is rebuilt with no tombstones: into twice the slots when
/// its keys fill more than a quarter of them, otherwise in place.</para>
///
/// <para>The memory is the owner's arena, given to <see cref="Create"/>: the
/// slots are pushed on it, 16 bytes each, a power of two of them. Growing pushes
/// the larger array and leaves the old one on the arena, unused, until the
/// owner pops or releases it: fewer bytes in all than the array in use.
/// Rebuilding in place copies the keys to a scratch arena and pushes nothing,
/// so a table whose keys come and go but whose count stays bounded stops
/// growing, and allocates nothing. The table never pops or releases its arena,
/// and the owner may not pop it below the table's slots while it uses the
/// table. The table is never full: it grows as far as its arena has room, and
/// past that the push throws, as any push past an arena's capacity does (a
/// fault of the program, see <see cref="Arena.Push{T}"/>).</para>
///
/// <para>A table is a value with its state in fields, as a list's heads are:
/// keep it in one place (a field of its owner) and pass it by <c>ref</c> to
/// <see cref="Set"/> and <see cref="Remove"/>. A copy is a snapshot that must
/// not be used once the table has changed. <c>default(NodeHashTable)</c> is
/// a valid, empty table with no arena: every key is 0 in it and removing
/// changes nothing, and setting a key throws, as a push on the zero arena does.
/// A table is used from one thread at a time.</para>
/// </summary>
public struct NodeHashTable
{
    // A slot: a key and its node. Node 0 is an empty slot, which ends a probe;
    // Tombstone is a removed key's, which a probe steps past.
    internal struct Slot
    {
        public ulong Key;
        public int Node;
    }

    internal const int Tombstone = -1;

    // The fewest slots a table has once it has any.
    internal const int MinSlots = 16;

    // The most keys Create takes: 2^30 slots, 16 GiB of them.
    internal const int MaxKeys = 1 << 29;

    // Where the slots are pushed: the owner's.
    internal Arena Arena;

    // The slots in use: a power of two of them, or none before the first Set.
    internal ArenaSlice<Slot> Slots;

    // 64 minus log2 of the slot count: a key's first slot is its product's top bits.
    internal int Shift;

    // Slots of removed keys, until the next rebuild clears them.
    internal int Tombstones;

    /// <summary>How many keys the table holds.</summary>
    public int Count { readonly get; private set; }

    /// <summary>
    /// A table on <paramref name="arena"/>, which the owner keeps and releases.
    /// With <paramref name="keys"/> above 0 its slots are pushed now, enough to
    /// hold that many keys before it first grows; otherwise the first
    /// <see cref="Set"/> pushes them.
    /// </summary>
    public static NodeHashTable Create(Arena arena, int keys = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(keys);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(keys, MaxKeys);
        var table = new NodeHashTable { Arena = arena };
        if (keys > 0)
        {
            int length = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(MinSlots, 2 * keys));
            table.Slots = arena.PushSlice<Slot>(length);
            table.Shift = 64 - BitOperations.Log2((uint)length);
        }
        return table;
    }

    /// <summary>The node <paramref name="key"/> holds; 0 when the table does not hold it.</summary>
    public static int NodeFromKey(in NodeHashTable table, ulong key)
    {
        Span<Slot> slots = table.Arena.Span(table.Slots);
        if (slots.Length == 0) return 0;
        int mask = slots.Length - 1;
        for (int i = SlotFromKey(key, table.Shift); ; i = (i + 1) & mask)
        {
            ref Slot slot = ref slots[i];
            if (slot.Node == 0) return 0;
            if (slot.Node > 0 && slot.Key == key) return slot.Node;
        }
    }

    /// <summary>
    /// Makes <paramref name="key"/> hold <paramref name="node"/>, an index above
    /// 0, in place of any node it held. May push a larger array of slots on the
    /// table's arena (see <see cref="NodeHashTable"/>).
    /// </summary>
    public static void Set(ref NodeHashTable table, ulong key, int node)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(node);
        Span<Slot> slots = table.Arena.Span(table.Slots);

        // ---- The key's probe: where it is, or the first tombstone on its way ----

        int tombstone = -1, empty = -1;
        if (slots.Length > 0)
        {
            int mask = slots.Length - 1;
            for (int i = SlotFromKey(key, table.Shift); ; i = (i + 1) & mask)
            {
                ref Slot slot = ref slots[i];
                if (slot.Node == 0)
                {
                    empty = i;
                    break;
                }
                if (slot.Node == Tombstone)
                {
                    if (tombstone < 0) tombstone = i;
                }
                else if (slot.Key == key)
                {
                    slot.Node = node;
                    return;
                }
            }
        }

        // ---- A new key: in the tombstone, which uses no more slots ----

        if (tombstone >= 0)
        {
            slots[tombstone] = new Slot { Key = key, Node = node };
            table.Tombstones--;
            table.Count++;
            return;
        }

        // ---- Or in the empty slot, after a rebuild when it would pass half ----

        if ((table.Count + table.Tombstones + 1) * 2 > slots.Length)
        {
            Rebuild(ref table);
            slots = table.Arena.Span(table.Slots);
            empty = EmptySlotFromKey(slots, key, table.Shift);
        }
        slots[empty] = new Slot { Key = key, Node = node };
        table.Count++;
    }

    /// <summary>Removes <paramref name="key"/> and returns the node it held; 0, changing nothing, when the table does not hold it.</summary>
    public static int Remove(ref NodeHashTable table, ulong key)
    {
        Span<Slot> slots = table.Arena.Span(table.Slots);
        if (slots.Length == 0) return 0;
        int mask = slots.Length - 1;
        for (int i = SlotFromKey(key, table.Shift); ; i = (i + 1) & mask)
        {
            ref Slot slot = ref slots[i];
            if (slot.Node == 0) return 0;
            if (slot.Node > 0 && slot.Key == key)
            {
                int node = slot.Node;
                slot.Node = Tombstone;
                table.Count--;
                table.Tombstones++;
                return node;
            }
        }
    }

    // The table's keys put again into slots with no tombstones, and room for
    // the key being set: twice the slots when its keys would fill more than a
    // quarter of these, otherwise these, through a copy on a scratch arena.
    private static void Rebuild(ref NodeHashTable table)
    {
        Span<Slot> old = table.Arena.Span(table.Slots);
        if ((table.Count + 1) * 4 > old.Length)
        {
            int length = Math.Max(MinSlots, old.Length * 2);
            var slots = table.Arena.PushSlice<Slot>(length);
            int shift = 64 - BitOperations.Log2((uint)length);
            Span<Slot> into = table.Arena.Span(slots);
            foreach (Slot slot in old)
                if (slot.Node > 0) into[EmptySlotFromKey(into, slot.Key, shift)] = slot;
            table.Slots = slots;
            table.Shift = shift;
        }
        else
        {
            using var scratch = Scratch.Begin(table.Arena);
            Span<Slot> live = scratch.Arena.Push<Slot>(table.Count);
            int n = 0;
            foreach (Slot slot in old)
                if (slot.Node > 0) live[n++] = slot;
            old.Clear();
            foreach (Slot slot in live) old[EmptySlotFromKey(old, slot.Key, table.Shift)] = slot;
        }
        table.Tombstones = 0;
    }

    // The first empty slot on key's probe, in slots with no tombstones (a
    // rebuild's), where every key is new.
    private static int EmptySlotFromKey(Span<Slot> slots, ulong key, int shift)
    {
        int mask = slots.Length - 1;
        int i = SlotFromKey(key, shift);
        while (slots[i].Node != 0) i = (i + 1) & mask;
        return i;
    }

    // Where key's probe starts: the top bits of key × 2^64/φ (Fibonacci hashing).
    internal static int SlotFromKey(ulong key, int shift) => (int)((key * 0x9E3779B97F4A7C15UL) >> shift);
}

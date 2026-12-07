// Tests of bibui-stdlib: the arena (push, slices, pop, alignment, capacity,
// the zero arena), scratch scopes, the intrusive lists, over indices and
// of class nodes (push, pop, remove, iterate, reuse through a free list), and
// the node hash table (collisions, tombstones, growth, rebuilding in place,
// the zero table and key). Run with:
// dotnet run --project tests/stdlib-tests
//
// Prints what failed and exits non-zero. The tests use the safe API only,
// except Address, which reads where a span starts to check its alignment. The
// table's tests read its internals (which keys share a first slot, its slot
// and tombstone counts) to check what the public API cannot show.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Bibui.Stdlib;

int passed = 0, failed = 0;

void Run(string name, Action test)
{
    try
    {
        test();
        Console.WriteLine($"  [PASS] {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"  [FAIL] {name}");
        Console.WriteLine($"         {ex.Message}");
        failed++;
    }
}

void Eq<T>(T expected, T actual, string what)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"{what}: expected {expected} but got {actual}");
}

void True(bool condition, string what)
{
    if (!condition) throw new Exception(what);
}

void Throws<E>(Action action, string what) where E : Exception
{
    try { action(); }
    catch (E) { return; }
    throw new Exception($"{what}: did not throw {typeof(E).Name}");
}

// ---- Arena: push and pop ----------------------------------------------------

Console.WriteLine("Arena");

Run("a new arena is empty, with the capacity asked for", () =>
{
    var arena = Arena.Create(4096);
    Eq((nuint)0, arena.Pos, "Pos");
    Eq((nuint)4096, arena.Capacity, "Capacity");
    arena.Release();
});

Run("pushes come one after another and move Pos", () =>
{
    var arena = Arena.Create(4096);
    var a = arena.Push<byte>(10);
    var b = arena.Push<byte>(20);
    Eq((nuint)10, Address(b) - Address(a), "distance from the first push to the second");
    Eq(10, a.Length, "length of the first push");
    Eq((nuint)30, arena.Pos, "Pos after 30 bytes");
    arena.Release();
});

Run("a push is zeroed", () =>
{
    var arena = Arena.Create(4096);
    foreach (byte b in arena.Push<byte>(256)) Eq((byte)0, b, "byte of a fresh push");
    arena.Release();
});

Run("PopTo frees what came after, and the next push reuses it, zeroed", () =>
{
    var arena = Arena.Create(4096);
    arena.Push<byte>(16);
    nuint mark = arena.Pos;
    var first = arena.Push<byte>(64);
    first.Fill(0xAB);
    arena.Push<byte>(100);
    arena.PopTo(mark);
    Eq(mark, arena.Pos, "Pos after PopTo");
    var again = arena.Push<byte>(64);
    Eq(Address(first), Address(again), "address of the push after PopTo");
    foreach (byte b in again) Eq((byte)0, b, "byte of the reused push");
    arena.Release();
});

Run("BytesSince: bytes pushed a piece at a time are one slice", () =>
{
    var arena = Arena.Create(4096);
    arena.Push<long>(1);
    nuint mark = arena.Pos;
    "abc"u8.CopyTo(arena.Push<byte>(3));
    "de"u8.CopyTo(arena.Push<byte>(2));
    var all = arena.BytesSince(mark);
    Eq(5, all.Count, "count");
    Eq(mark, all.Offset, "offset");
    Eq("abcde", System.Text.Encoding.ASCII.GetString(arena.Span(all)), "the pieces, in order");
    Eq(0, arena.BytesSince(arena.Pos).Count, "nothing since now");
    arena.Release();
});

Run("PopTo a position at Pos changes nothing; PopTo(0) frees everything", () =>
{
    var arena = Arena.Create(4096);
    var first = arena.Push<long>(1);
    arena.Push<byte>(40);
    arena.PopTo(arena.Pos);
    Eq((nuint)48, arena.Pos, "Pos after PopTo(Pos)");
    arena.PopTo(0);
    Eq((nuint)0, arena.Pos, "Pos after PopTo(0)");
    Eq(Address(first), Address(arena.Push<long>(1)), "address of the first push again");
    arena.Release();
});

// ---- Arena: slices ----------------------------------------------------------

Run("a slice gives the same memory again, after other pushes", () =>
{
    var arena = Arena.Create(4096);
    arena.Push<byte>(3);
    ArenaSlice<int> slice = arena.PushSlice<int>(4);
    Eq(4, slice.Count, "Count");
    Eq((nuint)4, slice.Offset, "Offset, after 3 bytes and padding to an int");
    arena.Span(slice)[2] = 1234;
    arena.Push<byte>(100);
    var span = arena.Span(slice);
    Eq(4, span.Length, "length of the span");
    Eq(1234, span[2], "a value written through the first span");
    arena.Release();
});

Run("the zero slice is empty on any arena", () =>
{
    var arena = Arena.Create(64);
    Eq(0, arena.Span(default(ArenaSlice<int>)).Length, "on an arena");
    Eq(0, default(Arena).Span(default(ArenaSlice<int>)).Length, "on the zero arena");
    arena.Release();
});

Run("a slice that is not in the arena throws", () =>
{
    var big = Arena.Create(4096);
    var small = Arena.Create(64);
    big.Push<byte>(1000);
    var slice = big.PushSlice<long>(8);
    Throws<ArgumentOutOfRangeException>(() => small.Span(slice), "a slice past the capacity");
    Throws<ArgumentOutOfRangeException>(() => default(Arena).Span(slice), "a slice on the zero arena");
    big.Release();
    small.Release();
});

// ---- Arena: alignment -------------------------------------------------------

Run("Push aligns to every power of two up to a page", () =>
{
    var arena = Arena.Create(1 << 20);
    for (int align = 1; align <= 4096; align <<= 1)
    {
        arena.Push<byte>(1); // knock the position off any alignment
        var span = arena.Push<byte>(3, align);
        Eq((nuint)0, Address(span) % (nuint)align, $"address modulo {align}");
    }
    arena.Release();
});

Run("the padding an alignment needs counts in Pos", () =>
{
    var arena = Arena.Create(4096);
    arena.Push<byte>(1);
    arena.Push<byte>(8, 8);
    Eq((nuint)16, arena.Pos, "Pos after 1 byte, then 8 aligned to 8");
    arena.Release();
});

Run("Push<T> aligns as T is aligned when align is 0", () =>
{
    var arena = Arena.Create(4096);
    arena.Push<byte>(1);
    var ints = arena.Push<int>(1);
    Eq((nuint)0, Address(ints) % 4, "address of an int modulo 4");
    arena.Push<byte>(1);
    var mixed = arena.Push<Mixed>(3);
    Eq((nuint)0, Address(mixed) % 8, "address of a Mixed modulo 8");
    Eq((nuint)(16 + 3 * Unsafe.SizeOf<Mixed>()), arena.Pos, "Pos after a byte, an int, a byte and three Mixed");
    mixed[2] = new Mixed { A = 1, B = 2, C = 3 };
    Eq(2L, mixed[2].B, "a Mixed written through the span");
    arena.Release();
});

// ---- Arena: capacity and the zero arena -------------------------------------

Run("a push that fills the arena exactly fits", () =>
{
    var arena = Arena.Create(64);
    arena.Push<byte>(64);
    Eq((nuint)64, arena.Pos, "Pos");
    arena.Release();
});

Run("a push past the capacity throws and leaves Pos as it was", () =>
{
    var arena = Arena.Create(64);
    arena.Push<byte>(60);
    Throws<OutOfMemoryException>(() => arena.Push<byte>(8), "a push past the capacity");
    Eq((nuint)60, arena.Pos, "Pos after the failed push");
    Throws<OutOfMemoryException>(() => arena.Push<byte>(1, 8), "a push that fits only without its padding");
    arena.Release();
});

Run("the zero arena has no room, pushes nothing and releases as nothing", () =>
{
    Arena arena = default;
    Eq((nuint)0, arena.Pos, "Pos");
    Eq((nuint)0, arena.Capacity, "Capacity");
    Eq(0, arena.Push<int>(0).Length, "length of a push of nothing");
    Eq(0, arena.PushSlice<int>(0).Count, "count of a slice of nothing");
    arena.PopTo(0);
    Throws<OutOfMemoryException>(() => arena.Push<byte>(1), "a push of a byte on the zero arena");
    arena.Release();
});

Run("a copy of an arena is the same arena", () =>
{
    var arena = Arena.Create(4096);
    var copy = arena;
    copy.Push<byte>(32);
    Eq((nuint)32, arena.Pos, "Pos seen through the original");
    True(copy.Is(arena), "the copy is not the same arena");
    True(!arena.Is(default), "an arena is the zero arena");
    arena.Release();
});

Run("memory from an arena stays put across a GC", () =>
{
    var arena = Arena.Create(4096);
    var slice = arena.PushSlice<int>(4);
    arena.Span(slice)[2] = 1234;
    nuint before = Address(arena.Span(slice));
    GC.Collect();
    GC.WaitForPendingFinalizers();
    Eq(before, Address(arena.Span(slice)), "address");
    Eq(1234, arena.Span(slice)[2], "value");
    arena.Release();
});

// ---- Scratch ----------------------------------------------------------------

Console.WriteLine("Scratch");

Run("a scratch scope frees what was pushed in it", () =>
{
    nuint before;
    Arena arena;
    using (var scratch = Scratch.Begin())
    {
        arena = scratch.Arena;
        before = arena.Pos;
        scratch.Arena.Push<byte>(1000);
        True(arena.Pos >= before + 1000, "Pos did not move inside the scope");
    }
    Eq(before, arena.Pos, "Pos after the scope");
});

Run("nested scopes on one arena each pop back to where they began", () =>
{
    using var outer = Scratch.Begin();
    outer.Arena.Push<byte>(100);
    nuint afterOuterPush = outer.Arena.Pos;
    using (var inner = Scratch.Begin())
    {
        True(inner.Arena.Is(outer.Arena), "a second Begin() took another arena");
        inner.Arena.Push<byte>(500);
    }
    Eq(afterOuterPush, outer.Arena.Pos, "Pos after the inner scope");
});

Run("a scope that conflicts with an arena gets the other scratch arena", () =>
{
    using var output = Scratch.Begin();
    var result = output.Arena.PushSlice<byte>(16);
    output.Arena.Span(result)[0] = 42;
    using (var temp = Scratch.Begin(output.Arena))
    {
        True(!temp.Arena.Is(output.Arena), "the conflicting arena was handed out");
        temp.Arena.Push<byte>(256);
    }
    Eq((byte)42, output.Arena.Span(result)[0], "the result after the scratch scope ended");
});

Run("a scope that conflicts with the second arena gets the first", () =>
{
    using var first = Scratch.Begin();
    using var second = Scratch.Begin(first.Arena);
    using var third = Scratch.Begin(second.Arena);
    True(third.Arena.Is(first.Arena), "the second arena was handed out against itself");
});

Run("a scope that conflicts with an unrelated arena gets the first", () =>
{
    var mine = Arena.Create(64);
    using var plain = Scratch.Begin();
    using var scratch = Scratch.Begin(mine);
    True(scratch.Arena.Is(plain.Arena), "Begin(unrelated) did not take the first arena");
    mine.Release();
});

Run("each thread has its own scratch arenas", () =>
{
    Arena here;
    using (var scratch = Scratch.Begin()) here = scratch.Arena;
    Arena there = default;
    var thread = new Thread(() =>
    {
        using var scratch = Scratch.Begin();
        there = scratch.Arena;
    });
    thread.Start();
    thread.Join();
    True(there.Capacity != 0, "the other thread had no scratch arena");
    True(!there.Is(here), "two threads shared a scratch arena");
});

// ---- Lists ------------------------------------------------------------------

Console.WriteLine("Lists");

// The values of a list from first to last, by Sll.Each.
string Values(Span<Item> nodes, int first)
{
    var s = "";
    foreach (int i in Sll.Each(nodes, first)) s += (s.Length == 0 ? "" : ",") + nodes[i].Value;
    return s;
}

// The values of a doubly linked list from last to first, by Prev: checks the back links.
string ValuesBackward(Span<Item> nodes, int last)
{
    var s = "";
    for (int i = last; i != 0; i = nodes[i].Prev) s += (s.Length == 0 ? "" : ",") + nodes[i].Value;
    return s;
}

Run("the zero list is empty", () =>
{
    var nodes = new Item[4];
    Eq("", Values(nodes, 0), "Each over the zero list");
    int free = 0;
    Eq(0, Sll.Pop(nodes, ref free), "Pop of the zero stack");
});

Run("Dll.PushBack appends, and Each walks in order", () =>
{
    var nodes = new Item[8];
    int first = 0, last = 0;
    for (int i = 1; i <= 4; i++)
    {
        nodes[i].Value = i * 10;
        Dll.PushBack(nodes, ref first, ref last, i);
    }
    Eq("10,20,30,40", Values(nodes, first), "forward");
    Eq("40,30,20,10", ValuesBackward(nodes, last), "backward");
    Eq(default, nodes[0], "the nil node");
});

Run("Dll.Remove unlinks the first, a middle, the last and the only node", () =>
{
    var nodes = new Item[6];
    int first = 0, last = 0;
    for (int i = 1; i <= 5; i++)
    {
        nodes[i].Value = i;
        Dll.PushBack(nodes, ref first, ref last, i);
    }

    Dll.Remove(nodes, ref first, ref last, 3);
    Eq("1,2,4,5", Values(nodes, first), "after removing a middle node");
    Eq("5,4,2,1", ValuesBackward(nodes, last), "backward after removing a middle node");
    True(nodes[3].Next == 0 && nodes[3].Prev == 0, "a removed node kept its links");

    Dll.Remove(nodes, ref first, ref last, 1);
    Eq("2,4,5", Values(nodes, first), "after removing the first");
    Eq(2, first, "first");

    Dll.Remove(nodes, ref first, ref last, 5);
    Eq("2,4", Values(nodes, first), "after removing the last");
    Eq(4, last, "last");
    Eq("4,2", ValuesBackward(nodes, last), "backward after removing the last");

    Dll.Remove(nodes, ref first, ref last, 2);
    Dll.Remove(nodes, ref first, ref last, 4);
    True(first == 0 && last == 0, "the list is not empty after removing every node");
    Eq(default, nodes[0], "the nil node");
});

Run("Sll.Push and Sll.Pop are last in, first out", () =>
{
    var nodes = new Item[4];
    int stack = 0;
    for (int i = 1; i <= 3; i++)
    {
        nodes[i].Value = i;
        Sll.Push(nodes, ref stack, i);
    }
    Eq("3,2,1", Values(nodes, stack), "the stack");
    int popped = Sll.Pop(nodes, ref stack);
    Eq(3, popped, "the popped node");
    Eq(0, nodes[popped].Next, "a popped node's Next");
    Eq("2,1", Values(nodes, stack), "the stack after a pop");
    Sll.Pop(nodes, ref stack);
    Sll.Pop(nodes, ref stack);
    Eq(0, Sll.Pop(nodes, ref stack), "a pop of an empty stack");
});

Run("Each lets the loop move the node it is on to another list", () =>
{
    var nodes = new Item[5];
    int first = 0, last = 0, free = 0;
    for (int i = 1; i <= 4; i++)
    {
        nodes[i].Value = i;
        Dll.PushBack(nodes, ref first, ref last, i);
    }
    foreach (int i in Sll.Each<Item>(nodes, first))
    {
        if (nodes[i].Value % 2 == 0)
        {
            Dll.Remove(nodes, ref first, ref last, i);
            Sll.Push(nodes, ref free, i);
        }
    }
    Eq("1,3", Values(nodes, first), "the live list");
    Eq("4,2", Values(nodes, free), "the free list");
});

Run("a freed node is reused, zeroed, before a new slot is taken", () =>
{
    var nodes = new Item[4];
    int first = 0, last = 0, free = 0, used = 0;
    int a = Sll.NodeFromFreeList(nodes, ref free, ref used);
    nodes[a].Value = 1;
    Dll.PushBack(nodes, ref first, ref last, a);
    int b = Sll.NodeFromFreeList(nodes, ref free, ref used);
    nodes[b].Value = 2;
    Dll.PushBack(nodes, ref first, ref last, b);
    Eq(1, a, "the first node handed out (slot 0 is nil)");
    Eq(2, b, "the second node handed out");
    Eq(2, used, "slots used");

    Dll.Remove(nodes, ref first, ref last, a);
    nodes[a].Value = 99;
    Sll.Push(nodes, ref free, a);

    int reused = Sll.NodeFromFreeList(nodes, ref free, ref used);
    Eq(a, reused, "the reused node");
    Eq(default, nodes[reused], "the reused node, zeroed");
    Eq(2, used, "slots used after a reuse");
    Eq(0, free, "the free list");

    Eq(3, Sll.NodeFromFreeList(nodes, ref free, ref used), "a fresh node");
    Throws<OutOfMemoryException>(() => { int f = 0, u = 3; Sll.NodeFromFreeList<Item>(nodes, ref f, ref u); }, "a node past the span");
    Eq(default, nodes[0], "the nil node");
});

Run("nodes on an arena, kept by a slice across scopes", () =>
{
    var arena = Arena.Create(4096);
    ArenaSlice<Item> pool = arena.PushSlice<Item>(16);
    int first = 0, last = 0, free = 0, used = 0;
    for (int round = 0; round < 3; round++)
    {
        Span<Item> nodes = arena.Span(pool);
        int n = Sll.NodeFromFreeList(nodes, ref free, ref used);
        nodes[n].Value = round;
        Dll.PushBack(nodes, ref first, ref last, n);
    }
    Eq("0,1,2", Values(arena.Span(pool), first), "the list");
    arena.Release();
});

// ---- Class lists ------------------------------------------------------------

Console.WriteLine("Class lists");

string Names(Box? first)
{
    var s = "";
    foreach (Box node in Sll.Each(first)) s += (s.Length == 0 ? "" : ",") + node.Value;
    return s;
}

string NamesBackward(Box? last)
{
    var s = "";
    for (Box? node = last; node is not null; node = node.Prev) s += (s.Length == 0 ? "" : ",") + node.Value;
    return s;
}

Box[] MakeBoxes(int n)
{
    var boxes = new Box[n];
    for (int i = 0; i < n; i++) boxes[i] = new Box { Value = i + 1 };
    return boxes;
}

Run("the empty class list is null", () =>
{
    Box? first = null;
    Eq("", Names(first), "Each over null");
    True(Sll.Pop(ref first) is null, "Pop of an empty stack returned a node");
});

Run("Dll.PushBack appends class nodes, and Next.Next reads directly", () =>
{
    Box? first = null, last = null;
    foreach (var box in MakeBoxes(4)) Dll.PushBack(ref first, ref last, box);
    Eq("1,2,3,4", Names(first), "forward");
    Eq("4,3,2,1", NamesBackward(last), "backward");
    Eq(3, first?.Next?.Next?.Value ?? 0, "first.Next.Next");
    True(first!.Prev is null && last!.Next is null, "the ends are not null");
});

Run("Dll.Remove unlinks the first, a middle, the last and the only class node", () =>
{
    Box? first = null, last = null;
    var boxes = MakeBoxes(5);
    foreach (var box in boxes) Dll.PushBack(ref first, ref last, box);

    Dll.Remove(ref first, ref last, boxes[2]);
    Eq("1,2,4,5", Names(first), "after removing a middle node");
    Eq("5,4,2,1", NamesBackward(last), "backward after removing a middle node");
    True(boxes[2].Next is null && boxes[2].Prev is null, "a removed node kept its links");

    Dll.Remove(ref first, ref last, boxes[0]);
    Eq("2,4,5", Names(first), "after removing the first");
    True(first == boxes[1], "first");

    Dll.Remove(ref first, ref last, boxes[4]);
    Eq("2,4", Names(first), "after removing the last");
    True(last == boxes[3], "last");
    Eq("4,2", NamesBackward(last), "backward after removing the last");

    Dll.Remove(ref first, ref last, boxes[1]);
    Dll.Remove(ref first, ref last, boxes[3]);
    True(first is null && last is null, "the list is not empty after removing every node");
});

Run("Sll.Push and Sll.Pop of class nodes are last in, first out", () =>
{
    Box? stack = null;
    foreach (var box in MakeBoxes(3)) Sll.Push(ref stack, box);
    Eq("3,2,1", Names(stack), "the stack");
    Box? popped = Sll.Pop(ref stack);
    Eq(3, popped?.Value ?? 0, "the popped node");
    True(popped!.Next is null, "a popped node kept its Next");
    Eq("2,1", Names(stack), "the stack after a pop");
});

Run("Each lets the loop move the class node it is on to another list", () =>
{
    Box? first = null, last = null, free = null;
    foreach (var box in MakeBoxes(4)) Dll.PushBack(ref first, ref last, box);
    foreach (Box node in Sll.Each(first))
    {
        if (node.Value % 2 == 0)
        {
            Dll.Remove(ref first, ref last, node);
            Sll.Push(ref free, node);
        }
    }
    Eq("1,3", Names(first), "the live list");
    Eq("4,2", Names(free), "the free list");
});

Run("a class node from the free list is the freed one; a new one only when it is empty", () =>
{
    Box? first = null, last = null, free = null;
    Box a = Sll.NodeFromFreeList(ref free);
    a.Value = 1;
    Dll.PushBack(ref first, ref last, a);
    Box b = Sll.NodeFromFreeList(ref free);
    Dll.PushBack(ref first, ref last, b);
    True(a != b, "two nodes from an empty free list are the same");

    Dll.Remove(ref first, ref last, a);
    Sll.Push(ref free, a);
    Box reused = Sll.NodeFromFreeList(ref free);
    True(reused == a, "the node from the free list is not the freed one");
    True(reused.Next is null && reused.Prev is null, "the reused node kept links");
    True(free is null, "the free list is not empty");
    True(Sll.NodeFromFreeList(ref free) != a, "an empty free list handed out a live node");
});

Run("class-list push, pop, remove, iterate and reuse allocate no managed memory", () =>
{
    Box? first = null, last = null, free = null;
    foreach (var box in MakeBoxes(100)) Sll.Push(ref free, box);

    void Work()
    {
        for (int i = 0; i < 100; i++)
        {
            Box node = Sll.NodeFromFreeList(ref free);
            node.Value = i;
            Dll.PushBack(ref first, ref last, node);
        }
        int sum = 0;
        foreach (Box node in Sll.Each(first)) sum += node.Value;
        while (first is not null)
        {
            Box node = first;
            Dll.Remove(ref first, ref last, node);
            Sll.Push(ref free, node);
        }
        Box? stack = null;
        Sll.Push(ref stack, Sll.Pop(ref free)!);
        Sll.Push(ref free, Sll.Pop(ref stack)!);
        if (sum != 4950) throw new Exception($"sum {sum}");
    }

    Work();
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 10; i++) Work();
    Eq(0L, GC.GetAllocatedBytesForCurrentThread() - before, "bytes allocated");
});

// ---- Node hash table --------------------------------------------------------

Console.WriteLine("Node hash table");

// Keys whose probes start at `slot` in a table of `length` slots, the first `count` from 1 up.
ulong[] KeysAtSlot(int slot, int length, int count)
{
    int shift = 64 - System.Numerics.BitOperations.Log2((uint)length);
    var keys = new ulong[count];
    int n = 0;
    for (ulong key = 1; n < count; key++)
        if (NodeHashTable.SlotFromKey(key, shift) == slot) keys[n++] = key;
    return keys;
}

Run("the zero table is empty: every key is 0, removing changes nothing, setting throws", () =>
{
    NodeHashTable table = default;
    Eq(0, table.Count, "Count");
    Eq(0, NodeHashTable.NodeFromKey(table, 0), "key 0");
    Eq(0, NodeHashTable.NodeFromKey(table, 12345), "key 12345");
    Eq(0, NodeHashTable.Remove(ref table, 12345), "Remove");
    Throws<OutOfMemoryException>(() => NodeHashTable.Set(ref table, 1, 1), "Set on the zero table, which has no arena");
    Eq(0, table.Count, "Count after the failed Set");
});

Run("a table made with no keys pushes nothing until its first Set", () =>
{
    var arena = Arena.Create(1 << 16);
    var table = NodeHashTable.Create(arena);
    Eq((nuint)0, arena.Pos, "Pos after Create");
    Eq(0, NodeHashTable.NodeFromKey(table, 7), "a key of the empty table");
    Eq(0, NodeHashTable.Remove(ref table, 7), "Remove from the empty table");
    NodeHashTable.Set(ref table, 7, 70);
    Eq(NodeHashTable.MinSlots, table.Slots.Count, "slots after the first Set");
    Eq(70, NodeHashTable.NodeFromKey(table, 7), "the key set");
    arena.Release();
});

Run("Set, NodeFromKey, Set again to replace, Remove", () =>
{
    var arena = Arena.Create(1 << 16);
    var table = NodeHashTable.Create(arena);
    NodeHashTable.Set(ref table, 10, 1);
    NodeHashTable.Set(ref table, 20, 2);
    NodeHashTable.Set(ref table, 30, 3);
    Eq(3, table.Count, "Count after three keys");
    Eq(2, NodeHashTable.NodeFromKey(table, 20), "key 20");
    Eq(0, NodeHashTable.NodeFromKey(table, 40), "a key never set");
    NodeHashTable.Set(ref table, 20, 22);
    Eq(3, table.Count, "Count after replacing a key's node");
    Eq(22, NodeHashTable.NodeFromKey(table, 20), "key 20 replaced");
    Eq(22, NodeHashTable.Remove(ref table, 20), "Remove returns the node");
    Eq(0, NodeHashTable.NodeFromKey(table, 20), "key 20 after Remove");
    Eq(0, NodeHashTable.Remove(ref table, 20), "Remove again");
    Eq(2, table.Count, "Count after Remove");
    Eq(1, NodeHashTable.NodeFromKey(table, 10), "key 10");
    Eq(3, NodeHashTable.NodeFromKey(table, 30), "key 30");
    arena.Release();
});

Run("the zero key and the largest key are keys like any other", () =>
{
    var arena = Arena.Create(1 << 16);
    var table = NodeHashTable.Create(arena);
    NodeHashTable.Set(ref table, 0, 5);
    NodeHashTable.Set(ref table, ulong.MaxValue, 6);
    Eq(5, NodeHashTable.NodeFromKey(table, 0), "key 0");
    Eq(6, NodeHashTable.NodeFromKey(table, ulong.MaxValue), "the largest key");
    Eq(5, NodeHashTable.Remove(ref table, 0), "Remove key 0");
    Eq(0, NodeHashTable.NodeFromKey(table, 0), "key 0 after Remove");
    Eq(6, NodeHashTable.NodeFromKey(table, ulong.MaxValue), "the largest key after key 0 went");
    arena.Release();
});

Run("a node index of 0 or below is refused", () =>
{
    var arena = Arena.Create(1 << 16);
    var table = NodeHashTable.Create(arena);
    Throws<ArgumentOutOfRangeException>(() => NodeHashTable.Set(ref table, 1, 0), "node 0, the nil node");
    Throws<ArgumentOutOfRangeException>(() => NodeHashTable.Set(ref table, 1, -1), "node -1");
    Throws<ArgumentOutOfRangeException>(() => NodeHashTable.Create(arena, -1), "a negative count of keys");
    Eq(0, table.Count, "Count");
    arena.Release();
});

Run("keys that share a first slot are each found, and a removed one's tombstone is stepped past", () =>
{
    var arena = Arena.Create(1 << 16);
    var table = NodeHashTable.Create(arena, 4);
    Eq(16, table.Slots.Count, "slots for 4 keys");
    ulong[] keys = KeysAtSlot(3, 16, 4);
    for (int i = 0; i < 4; i++) NodeHashTable.Set(ref table, keys[i], i + 1);
    for (int i = 0; i < 4; i++) Eq(i + 1, NodeHashTable.NodeFromKey(table, keys[i]), $"colliding key {i}");

    Eq(2, NodeHashTable.Remove(ref table, keys[1]), "Remove the second");
    Eq(1, table.Tombstones, "tombstones after a Remove");
    Eq(0, NodeHashTable.NodeFromKey(table, keys[1]), "the removed key");
    Eq(3, NodeHashTable.NodeFromKey(table, keys[2]), "the key after the tombstone");
    Eq(4, NodeHashTable.NodeFromKey(table, keys[3]), "the last key");

    NodeHashTable.Set(ref table, keys[3], 44);
    Eq(1, table.Tombstones, "setting a key past the tombstone replaces it there, not in the tombstone");
    Eq(44, NodeHashTable.NodeFromKey(table, keys[3]), "the last key, replaced");
    Eq(3, table.Count, "Count");

    ulong another = KeysAtSlot(3, 16, 5)[4];
    NodeHashTable.Set(ref table, another, 5);
    Eq(0, table.Tombstones, "a new key on the same probe reuses the tombstone");
    Eq(5, NodeHashTable.NodeFromKey(table, another), "the new key");
    Eq(4, table.Count, "Count");
    arena.Release();
});

Run("a probe that starts at the last slot wraps to the first", () =>
{
    var arena = Arena.Create(1 << 16);
    var table = NodeHashTable.Create(arena, 4);
    ulong[] keys = KeysAtSlot(15, 16, 3);
    for (int i = 0; i < 3; i++) NodeHashTable.Set(ref table, keys[i], i + 1);
    NodeHashTable.Remove(ref table, keys[0]);
    Eq(2, NodeHashTable.NodeFromKey(table, keys[1]), "the second, in slot 0");
    Eq(3, NodeHashTable.NodeFromKey(table, keys[2]), "the third, in slot 1");
    arena.Release();
});

Run("a table grows to twice its slots, keeps every key, and leaves the old slots on the arena", () =>
{
    var arena = Arena.Create(1 << 20);
    var table = NodeHashTable.Create(arena);
    int lastSlots = 0;
    nuint pushed = 0;
    for (int i = 1; i <= 1000; i++)
    {
        NodeHashTable.Set(ref table, (ulong)i * 7919, i);
        if (table.Slots.Count != lastSlots)
        {
            True(lastSlots == 0 || table.Slots.Count == 2 * lastSlots, $"grew from {lastSlots} to {table.Slots.Count} slots");
            pushed += (nuint)table.Slots.Count * 16;
            lastSlots = table.Slots.Count;
        }
        True(table.Count * 2 <= table.Slots.Count, $"{table.Count} keys in {table.Slots.Count} slots");
    }
    Eq(1000, table.Count, "Count");
    Eq(2048, table.Slots.Count, "slots for 1000 keys");
    Eq(pushed, arena.Pos, "bytes pushed: every array grown through, and nothing else");
    True(arena.Pos < 2 * (nuint)table.Slots.Count * 16, "the old arrays together are smaller than the one in use");
    for (int i = 1; i <= 1000; i++) Eq(i, NodeHashTable.NodeFromKey(table, (ulong)i * 7919), $"key {i}");
    arena.Release();
});

Run("a table made for n keys holds n without pushing more", () =>
{
    var arena = Arena.Create(1 << 20);
    var table = NodeHashTable.Create(arena, 1024);
    nuint pos = arena.Pos;
    for (int i = 1; i <= 1024; i++) NodeHashTable.Set(ref table, (ulong)i, i);
    Eq(pos, arena.Pos, "Pos after 1024 keys");
    Eq(2048, table.Slots.Count, "slots");
    arena.Release();
});

Run("growth drops the tombstones", () =>
{
    var arena = Arena.Create(1 << 16);
    var table = NodeHashTable.Create(arena, 4);
    for (int i = 1; i <= 7; i++) NodeHashTable.Set(ref table, (ulong)i, i);
    for (int i = 1; i <= 3; i++) NodeHashTable.Remove(ref table, (ulong)i);
    Eq(3, table.Tombstones, "tombstones before growing");
    int key = 1000, tombstonesBefore = 0;
    while (table.Slots.Count == 16)
    {
        tombstonesBefore = table.Tombstones;
        key += 1000;
        NodeHashTable.Set(ref table, (ulong)key, key);
    }
    Eq(32, table.Slots.Count, "slots after growing");
    True(tombstonesBefore > 0, "every tombstone was reused before the table grew, so this tests nothing");
    Eq(0, table.Tombstones, "tombstones after growing");
    for (int i = 4; i <= 7; i++) Eq(i, NodeHashTable.NodeFromKey(table, (ulong)i), $"key {i}");
    for (int k = 2000; k <= key; k += 1000) Eq(k, NodeHashTable.NodeFromKey(table, (ulong)k), $"key {k}");
    for (int i = 1; i <= 3; i++) Eq(0, NodeHashTable.NodeFromKey(table, (ulong)i), $"removed key {i}");
    arena.Release();
});

Run("keys that come and go, a few at a time, rebuild in place: the table stops growing", () =>
{
    var arena = Arena.Create(1 << 16);
    var table = NodeHashTable.Create(arena, 16);
    nuint pos = arena.Pos;
    int slots = table.Slots.Count;
    var random = new Random(2);
    var keys = new ulong[4];
    for (int i = 0; i < 4; i++)
    {
        keys[i] = (ulong)random.NextInt64();
        NodeHashTable.Set(ref table, keys[i], i + 1);
    }
    int rebuilds = 0;
    for (int step = 0; step < 100_000; step++)
    {
        int oldest = step % 4;
        Eq(oldest + 1, NodeHashTable.Remove(ref table, keys[oldest]), $"Remove the oldest at step {step}");
        keys[oldest] = (ulong)random.NextInt64();
        int tombstones = table.Tombstones;
        NodeHashTable.Set(ref table, keys[oldest], oldest + 1);
        if (table.Tombstones < tombstones - 1) rebuilds++; // reusing a tombstone takes one away; a rebuild, all
    }
    Eq(4, table.Count, "Count");
    Eq(pos, arena.Pos, "Pos: nothing pushed after Create");
    Eq(slots, table.Slots.Count, "slots");
    True(rebuilds > 1000, $"only {rebuilds} rebuilds in place");
    for (int i = 0; i < 4; i++) Eq(i + 1, NodeHashTable.NodeFromKey(table, keys[i]), $"key {i}");
    arena.Release();
});

Run("a table on a scratch arena rebuilds in place without popping its own slots", () =>
{
    using var scratch = Scratch.Begin();
    var table = NodeHashTable.Create(scratch.Arena, 8);
    nuint pos = scratch.Arena.Pos;
    var random = new Random(3);
    var keys = new ulong[2];
    int rebuilds = 0;
    for (int step = 0; step < 1000; step++)
    {
        int i = step % 2;
        if (step >= 2) NodeHashTable.Remove(ref table, keys[i]);
        keys[i] = (ulong)random.NextInt64();
        int tombstones = table.Tombstones;
        NodeHashTable.Set(ref table, keys[i], step + 1);
        if (table.Tombstones < tombstones - 1) rebuilds++;
    }
    True(rebuilds > 0, "no rebuild in place");
    Eq(pos, scratch.Arena.Pos, "Pos of the scratch arena");
    Eq(2, table.Count, "Count");
    Eq(999, NodeHashTable.NodeFromKey(table, keys[0]), "the last key but one");
    Eq(1000, NodeHashTable.NodeFromKey(table, keys[1]), "the last key");
});

Run("100,000 random steps agree with a dictionary", () =>
{
    var arena = Arena.Create(1 << 22);
    var table = NodeHashTable.Create(arena);
    var model = new Dictionary<ulong, int>();
    var random = new Random(144);
    for (int step = 0; step < 100_000; step++)
    {
        // Keys from a small range, so they are set, found and removed again;
        // half of them packed pairs that differ only in their high bits.
        ulong key = random.Next(2) == 0 ? (ulong)random.Next(600) : (ulong)random.Next(300) << 40 | 5;
        int op = random.Next(10);
        if (op < 4)
        {
            int node = random.Next(1, int.MaxValue);
            NodeHashTable.Set(ref table, key, node);
            model[key] = node;
        }
        else if (op < 7)
        {
            int expected = model.Remove(key, out int node) ? node : 0;
            Eq(expected, NodeHashTable.Remove(ref table, key), $"Remove {key} at step {step}");
        }
        else
        {
            Eq(model.GetValueOrDefault(key), NodeHashTable.NodeFromKey(table, key), $"key {key} at step {step}");
        }
        if (table.Count != model.Count) throw new Exception($"Count at step {step}: expected {model.Count} but got {table.Count}");
        if ((table.Count + table.Tombstones) * 2 > table.Slots.Count) throw new Exception($"more than half the slots used at step {step}");
    }
    foreach (var (key, node) in model) Eq(node, NodeHashTable.NodeFromKey(table, key), $"key {key} at the end");
    arena.Release();
});

Run("steady use, rebuilds in place included, allocates no managed memory", () =>
{
    var arena = Arena.Create(1 << 16);
    var table = NodeHashTable.Create(arena, 64);
    var random = new Random(4);
    var keys = new ulong[32];
    int step = 0, found = 0, rebuilds = 0;

    void Work()
    {
        for (int i = 0; i < 1000; i++, step++)
        {
            int k = step % keys.Length;
            if (step >= keys.Length) NodeHashTable.Remove(ref table, keys[k]);
            keys[k] = (ulong)random.NextInt64();
            int tombstones = table.Tombstones;
            NodeHashTable.Set(ref table, keys[k], k + 1);
            if (table.Tombstones < tombstones - 1) rebuilds++;
            if (NodeHashTable.NodeFromKey(table, keys[k]) == k + 1) found++;
        }
    }

    Work(); // the first run makes the thread's scratch arenas and JITs the code
    nuint pos = arena.Pos;
    rebuilds = 0;
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 10; i++) Work();
    long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
    Eq(0L, allocated, "bytes allocated");
    True(rebuilds > 0, "no rebuild in place while measured");
    Eq(pos, arena.Pos, "Pos");
    Eq(11_000, found, "keys found just after they were set");
    arena.Release();
});

// ---- No garbage -------------------------------------------------------------

Console.WriteLine("Allocation");

Run("pushes, slices, pops, scratch scopes and list operations allocate no managed memory", () =>
{
    var arena = Arena.Create(1 << 16);
    var pool = arena.PushSlice<Item>(101);
    int first = 0, last = 0, free = 0, used = 0;

    void Work()
    {
        nuint mark = arena.Pos;
        Span<Item> nodes = arena.Span(pool);
        for (int i = 0; i < 100; i++)
        {
            int node = Sll.NodeFromFreeList(nodes, ref free, ref used);
            nodes[node].Value = i;
            Dll.PushBack(nodes, ref first, ref last, node);
        }
        int sum = 0;
        foreach (int node in Sll.Each(nodes, first)) sum += nodes[node].Value;
        while (first != 0)
        {
            int node = first;
            Dll.Remove(nodes, ref first, ref last, node);
            Sll.Push(nodes, ref free, node);
        }
        using (var scratch = Scratch.Begin(arena))
        {
            scratch.Arena.Push<long>(64)[0] = sum;
            arena.Push<byte>(32);
        }
        arena.PopTo(mark);
    }

    Work(); // the first run makes the thread's scratch arenas and JITs the code
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 10; i++) Work();
    long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
    Eq(0L, allocated, "bytes allocated");
    arena.Release();
});

Console.WriteLine();
Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;

// Where a span starts, to check its alignment.
static unsafe nuint Address<T>(Span<T> span) where T : unmanaged => (nuint)Unsafe.AsPointer(ref MemoryMarshal.GetReference(span));

/// <summary>A doubly linked node, as a node type of bibui's declares itself: links are indices, 0 is none.</summary>
record struct Item : IDllNode<Item>
{
    public int Next;
    public int Prev;
    public int Value;

    public static ref int NextOf(ref Item node) => ref node.Next;
    public static ref int PrevOf(ref Item node) => ref node.Prev;
}

/// <summary>A class node, as TextureNode would declare itself: sealed, links as auto-properties, null for none.</summary>
sealed class Box : IDllClassNode<Box>
{
    public Box? Next { get; set; }
    public Box? Prev { get; set; }
    public int Value;
}

/// <summary>A struct aligned to 8 whose fields do not add up to a multiple of 8.</summary>
struct Mixed
{
    public byte A;
    public long B;
    public byte C;
}

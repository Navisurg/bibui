// Tests of bibui-stdlib: the arena (push, slices, pop, alignment, capacity,
// the zero arena), scratch scopes, the intrusive lists, over indices and
// of class nodes (push, pop, remove, iterate, reuse through a free list), and
// the hash chains (find, insert, remove, collisions, a random sequence against
// a Dictionary, no garbage), and the shelf packer (classes, packing, LRU order,
// eviction and its owners, reuse of freed cells, shelves changing class, a long
// random sequence). Run with:
// dotnet run --project tests/stdlib-tests
//
// Prints what failed and exits non-zero. The tests use the safe API only,
// except Address, which reads where a span starts to check its alignment.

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

Run("Dll.PushFront puts class nodes before the first, onto an empty list too", () =>
{
    Box? first = null, last = null;
    var boxes = MakeBoxes(3);
    Dll.PushFront(ref first, ref last, boxes[1]);
    True(first == boxes[1] && last == boxes[1], "the only node is first and last");
    Dll.PushBack(ref first, ref last, boxes[2]);
    Dll.PushFront(ref first, ref last, boxes[0]);
    Eq("1,2,3", Names(first), "forward");
    Eq("3,2,1", NamesBackward(last), "backward");
    True(first!.Prev is null && last == boxes[2], "the ends");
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

// ---- Hash chains ------------------------------------------------------------

Console.WriteLine("Hash chains");

// Keys whose chains start at `slot` among `slotCount` heads, the first `count` from 1 up.
ulong[] KeysAtSlot(int slot, int slotCount, int count)
{
    var keys = new ulong[count];
    int n = 0;
    for (ulong key = 1; n < count; key++)
        if (Hash.SlotFromKey(key, slotCount) == slot) keys[n++] = key;
    return keys;
}

// The keys on the chain at `slot`, front to back.
string Chain(Entry?[] heads, int slot)
{
    var s = "";
    for (Entry? e = heads[slot]; e is not null; e = e.HashNext) s += (s.Length == 0 ? "" : ",") + e.Key;
    return s;
}

Run("SlotFromKey: within the slot count, one slot is slot 0, and small keys spread", () =>
{
    Eq(0, Hash.SlotFromKey(12345, 1), "a single slot");
    Eq(0, Hash.SlotFromKey(ulong.MaxValue, 1), "a single slot, the largest key");
    var used = new bool[64];
    for (ulong key = 0; key < 64; key++)
    {
        int slot = Hash.SlotFromKey(key, 64);
        True(slot >= 0 && slot < 64, $"key {key} at slot {slot}");
        used[slot] = true;
    }
    int distinct = 0;
    foreach (bool u in used) if (u) distinct++;
    True(distinct >= 40, $"keys 0..63 fill only {distinct} of 64 slots");
    for (int bits = 0; bits <= 30; bits++)
    {
        int slot = Hash.SlotFromKey(ulong.MaxValue, 1 << bits);
        True(slot >= 0 && slot < 1 << bits, $"the largest key at slot {slot} of {1 << bits}");
    }
});

Run("empty heads hold no node: Find is null, Remove is false", () =>
{
    Entry?[] none = [];
    True(Hash.Find<Entry>(none, 7) is null, "Find over no heads");
    True(!Hash.Remove<Entry>(none, new Entry { Key = 7 }), "Remove over no heads");
    var heads = new Entry?[16];
    True(Hash.Find<Entry>(heads, 0) is null, "Find of key 0 over empty heads");
    True(!Hash.Remove<Entry>(heads, new Entry { Key = 7 }), "Remove of a node never inserted");
});

Run("Insert, Find and Remove; key 0 and the largest key are keys like any other", () =>
{
    var heads = new Entry?[16];
    var a = new Entry { Key = 10, Value = 1 };
    var b = new Entry { Key = 0, Value = 2 };
    var c = new Entry { Key = ulong.MaxValue, Value = 3 };
    Hash.Insert<Entry>(heads, a);
    Hash.Insert<Entry>(heads, b);
    Hash.Insert<Entry>(heads, c);
    True(Hash.Find<Entry>(heads, 10) == a, "key 10");
    True(Hash.Find<Entry>(heads, 0) == b, "key 0");
    True(Hash.Find<Entry>(heads, ulong.MaxValue) == c, "the largest key");
    True(Hash.Find<Entry>(heads, 11) is null, "a key never inserted");
    True(Hash.Remove<Entry>(heads, b), "Remove key 0");
    True(b.HashNext is null, "a removed node kept its link");
    True(Hash.Find<Entry>(heads, 0) is null, "key 0 after Remove");
    True(!Hash.Remove<Entry>(heads, b), "Remove again");
    True(Hash.Find<Entry>(heads, 10) == a && Hash.Find<Entry>(heads, ulong.MaxValue) == c, "the others after key 0 went");
});

Run("colliding keys share a chain, newest first, and each is found", () =>
{
    var heads = new Entry?[16];
    ulong[] keys = KeysAtSlot(5, 16, 4);
    foreach (ulong key in keys) Hash.Insert<Entry>(heads, new Entry { Key = key });
    Eq($"{keys[3]},{keys[2]},{keys[1]},{keys[0]}", Chain(heads, 5), "the chain");
    foreach (ulong key in keys) Eq(key, Hash.Find<Entry>(heads, key)?.Key ?? 0, $"key {key}");
    for (int i = 0; i < 16; i++) if (i != 5) True(heads[i] is null, $"slot {i} is not empty");
    ulong other = KeysAtSlot(5, 16, 5)[4];
    True(Hash.Find<Entry>(heads, other) is null, "a key of the same chain never inserted");
});

Run("Remove unlinks the head, a middle and the last node of a chain", () =>
{
    var heads = new Entry?[16];
    ulong[] keys = KeysAtSlot(9, 16, 5);
    var nodes = new Entry[5];
    for (int i = 0; i < 5; i++)
    {
        nodes[i] = new Entry { Key = keys[i] };
        Hash.Insert<Entry>(heads, nodes[i]);
    }
    // The chain is 4,3,2,1,0 by insertion order.
    True(Hash.Remove<Entry>(heads, nodes[4]), "remove the head");
    Eq($"{keys[3]},{keys[2]},{keys[1]},{keys[0]}", Chain(heads, 9), "after removing the head");
    True(Hash.Remove<Entry>(heads, nodes[2]), "remove a middle node");
    Eq($"{keys[3]},{keys[1]},{keys[0]}", Chain(heads, 9), "after removing a middle node");
    True(Hash.Remove<Entry>(heads, nodes[0]), "remove the last node");
    Eq($"{keys[3]},{keys[1]}", Chain(heads, 9), "after removing the last node");
    foreach (int i in new[] { 4, 2, 0 })
    {
        True(nodes[i].HashNext is null, $"removed node {i} kept its link");
        True(Hash.Find<Entry>(heads, keys[i]) is null, $"removed key {i} is found");
        True(!Hash.Remove<Entry>(heads, nodes[i]), $"removed node {i} removed again");
    }
    True(Hash.Remove<Entry>(heads, nodes[3]) && Hash.Remove<Entry>(heads, nodes[1]), "remove the rest");
    True(heads[9] is null, "the chain is not empty");
});

Run("a node is on its chain, an LRU list and a free list at once, through links of its own", () =>
{
    var heads = new Entry?[8];
    Entry? first = null, last = null, free = null;
    var a = new Entry { Key = 1 };
    var b = new Entry { Key = 2 };
    Hash.Insert<Entry>(heads, a);
    Hash.Insert<Entry>(heads, b);
    Dll.PushBack(ref first, ref last, a);
    Dll.PushBack(ref first, ref last, b);
    // Evict the least recently used: off the LRU, onto the free list, still found until it leaves its chain.
    Entry evicted = first!;
    Dll.Remove(ref first, ref last, evicted);
    Sll.Push(ref free, evicted);
    True(Hash.Find<Entry>(heads, evicted.Key) == evicted, "the evicted node left its chain with the LRU");
    True(Hash.Remove<Entry>(heads, evicted), "remove the evicted node from its chain");
    True(Hash.Find<Entry>(heads, 1) is null && Hash.Find<Entry>(heads, 2) == b, "the chains after eviction");
    True(first == b && last == b && free == evicted, "the lists after eviction");
});

Run("100 000 random inserts, finds and removes agree with a Dictionary", () =>
{
    var heads = new Entry?[256];
    var model = new Dictionary<ulong, Entry>();
    var rng = new Random(164);
    Entry? free = null;
    for (int step = 0; step < 100_000; step++)
    {
        // Keys from a small range collide and come back; a few from the whole range test spread.
        ulong key = rng.Next(8) == 0 ? (ulong)rng.NextInt64() * 3 : (ulong)rng.Next(2048);
        Entry? found = Hash.Find<Entry>(heads, key);
        model.TryGetValue(key, out Entry? expected);
        if (found != expected) throw new Exception($"step {step}: key {key} found {found?.Key} but the model has {expected?.Key}");
        if (found is null)
        {
            Entry node = Sll.NodeFromFreeList(ref free);
            node.Key = key;
            node.Value = step;
            Hash.Insert<Entry>(heads, node);
            model[key] = node;
        }
        else if (rng.Next(3) != 0)
        {
            if (!Hash.Remove<Entry>(heads, found)) throw new Exception($"step {step}: key {key} not removed");
            model.Remove(key);
            Sll.Push(ref free, found);
        }
    }
    int onChains = 0;
    foreach (Entry? head in heads)
        for (Entry? e = head; e is not null; e = e.HashNext)
        {
            onChains++;
            True(model.TryGetValue(e.Key, out Entry? m) && m == e, $"key {e.Key} is on a chain but not in the model");
            Eq(Hash.SlotFromKey(e.Key, heads.Length), Array.IndexOf(heads, head), $"key {e.Key}'s chain");
        }
    Eq(model.Count, onChains, "nodes on the chains");
});

Run("steady find, insert and remove allocate no managed memory", () =>
{
    var heads = new Entry?[64];
    Entry? free = null, first = null, last = null;
    for (int i = 0; i < 64; i++) Sll.Push(ref free, new Entry());
    int live = 0, hits = 0, evictions = 0;
    ulong round = 0;

    // A cache of at most 48 nodes: find a key, insert it when missed, evict the oldest past 48.
    void Work()
    {
        for (int i = 0; i < 1000; i++)
        {
            // 40 keys a round, new each round: the first finds of a round miss and evict, the rest hit.
            ulong key = (ulong)(i % 40) * 0x1_0000_0001UL + round;
            if (Hash.Find<Entry>(heads, key) is not null)
            {
                hits++;
                continue;
            }
            Entry node = Sll.NodeFromFreeList(ref free);
            node.Key = key;
            Hash.Insert<Entry>(heads, node);
            Dll.PushBack(ref first, ref last, node);
            if (++live > 48)
            {
                Entry old = first!;
                Dll.Remove(ref first, ref last, old);
                Hash.Remove<Entry>(heads, old);
                Sll.Push(ref free, old);
                live--;
                evictions++;
            }
        }
        round++;
    }

    Work(); // the first run JITs the code
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 10; i++) Work();
    Eq(0L, GC.GetAllocatedBytesForCurrentThread() - before, "bytes allocated");
    True(hits > 0 && evictions > 0, $"{hits} hits and {evictions} evictions");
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

// ---- ShelfPacker ------------------------------------------------------------

Console.WriteLine("ShelfPacker");

// Takes every cell the packer evicted out of cellOf, checking each owner had one.
void Forget(ShelfPacker packer, ShelfCell?[] cellOf)
{
    foreach (int owner in packer.Evicted())
    {
        True(cellOf[owner] is not null, $"owner {owner} evicted twice, or never held a cell");
        cellOf[owner] = null;
    }
}

// The owners the packer evicted, in ascending order: the order is not part of the contract.
string EvictedList(ShelfPacker packer)
{
    int[] owners = packer.Evicted().ToArray();
    Array.Sort(owners);
    return string.Join(",", owners);
}

// A cell as a value, to compare: where it is, its size and its owner.
(int X, int Y, int Width, int Height, int Owner) At(ShelfCell? cell)
    => cell is null ? default : (cell.X, cell.Y, cell.Width, cell.Height, cell.Owner);

Run("cell classes: steps of 4 to 32, of 8 to 64, of 16 to 128, of 32 to 255", () =>
{
    int[] sides = [0, 1, 4, 5, 31, 32, 33, 40, 41, 64, 65, 80, 128, 129, 160, 161, 224, 225, 255, 256, 1000];
    int[] cells = [4, 4, 4, 8, 32, 32, 40, 40, 48, 64, 80, 80, 128, 160, 160, 192, 224, 255, 255, 0, 0];
    for (int i = 0; i < sides.Length; i++) Eq(cells[i], ShelfPacker.CellSideFromSide(sides[i]), $"the cell side for {sides[i]}");
    int classes = 0;
    for (int side = 0, last = 0; side <= ShelfPacker.MaxSide; side++)
    {
        int cell = ShelfPacker.CellSideFromSide(side);
        True(cell >= side, $"side {side} rounds down to {cell}");
        if (cell != last) classes++;
        last = cell;
    }
    Eq(20, classes, "classes per side");
    Throws<ArgumentOutOfRangeException>(() => ShelfPacker.CellSideFromSide(-1), "a negative side");
});

Run("packing: a class's cells side by side on a shelf, a new shelf below when it is full", () =>
{
    var packer = ShelfPacker.Create(64, 64);
    var at = new List<(int, int, int, int, int)>();
    for (int i = 1; i <= 6; i++)
    {
        ShelfCell? cell = packer.CellFromSize(10, 9, i);
        True(cell is not null, $"no cell for owner {i}");
        Eq(0, packer.Evicted().Length, "evicted with room on the page");
        at.Add(At(cell));
    }
    for (int i = 0; i < 5; i++) Eq((i * 12, 0, 12, 12, i + 1), at[i], $"cell {i}");
    Eq((0, 12, 12, 12, 6), at[5], "the sixth cell, on a second shelf (64 / 12 = 5 across)");
    Eq((0, 24, 4, 4, 7), At(packer.CellFromSize(3, 4, 7)), "another class's cell, on a shelf of its own");
    Eq((0, 28, 64, 4, 8), At(packer.CellFromSize(64, 4, 8)), "a cell the page's width");
    packer.Release();
});

Run("Holds: sides over 255, or a class larger than the page, are not packed", () =>
{
    var packer = ShelfPacker.Create(300, 100);
    True(packer.Holds(255, 96), "255 by 96 on a page of 300 by 100");
    True(!packer.Holds(256, 10), "a side of 256");
    True(!packer.Holds(10, 99), "99 rounds up to 112, taller than the page");
    True(packer.CellFromSize(256, 10, 1) is null, "a cell for a side of 256");
    True(packer.CellFromSize(10, 99, 1) is null, "a cell taller than the page");
    True(packer.CellFromSize(255, 96, 1) is not null, "no cell for the largest size the page holds");
    packer.Release();
});

Run("LRU: the class's least recently touched cell is evicted, and its owner reported", () =>
{
    var packer = ShelfPacker.Create(24, 12); // one shelf of two 12 by 12 cells
    ShelfCell? a = packer.CellFromSize(12, 12, 1);
    ShelfCell? b = packer.CellFromSize(12, 12, 2);
    packer.Advance();
    packer.Touch(a);
    ShelfCell? c = packer.CellFromSize(12, 12, 3);
    True(b == c, "the cell evicted is b, touched less recently than a");
    Eq("2", EvictedList(packer), "evicted owners");
    Eq(3, c!.Owner, "the cell's new owner");
    Eq(1, a!.Owner, "a's owner");

    True(packer.CellFromSize(12, 12, 4) is null, "a cell while every cell was touched since Advance");
    Eq(0, packer.Evicted().Length, "evicted when no cell could be taken");
    Eq(1, a.Owner, "a, touched since Advance, kept its owner");

    packer.Advance();
    ShelfCell? d = packer.CellFromSize(12, 12, 4);
    True(a == d, "after Advance, the oldest cell (a, touched before c was taken)");
    Eq("1", EvictedList(packer), "evicted owners");
    packer.Release();
});

Run("Touch moves a cell to the end of its class's order, once per Advance", () =>
{
    var packer = ShelfPacker.Create(48, 12); // four 12 by 12 cells
    var cells = new ShelfCell?[5];
    for (int i = 1; i <= 4; i++) cells[i] = packer.CellFromSize(12, 12, i);
    packer.Advance();
    packer.Touch(cells[2]);
    packer.Touch(cells[1]);
    packer.Touch(cells[2]); // again in the same mark: no change of order
    packer.Advance();
    // Order now, oldest first: 3, 4, 2, 1.
    int[] expected = [3, 4, 2, 1];
    foreach (int owner in expected)
    {
        packer.CellFromSize(12, 12, 10 + owner);
        Eq(owner.ToString(), EvictedList(packer), "the owner evicted next");
    }
    packer.Release();
});

Run("a freed cell is reused before anything else, and nothing is evicted for it", () =>
{
    var packer = ShelfPacker.Create(36, 12); // three 12 by 12 cells
    ShelfCell a = packer.CellFromSize(12, 12, 1)!;
    ShelfCell b = packer.CellFromSize(12, 12, 2)!;
    ShelfCell c = packer.CellFromSize(12, 12, 3)!;
    var place = At(b);
    packer.Free(b);
    Eq(0, b.Owner, "a freed cell's owner");
    packer.Free(b); // freeing it again does nothing
    packer.Free(null);
    packer.Touch(b); // touching a free cell does nothing
    packer.Touch(null);
    packer.Advance();
    ShelfCell? again = packer.CellFromSize(11, 12, 4);
    True(b == again, "the cell handed out after a free is b's");
    Eq(place with { Owner = 4 }, At(again), "its place and size");
    Eq(0, packer.Evicted().Length, "evicted for a freed cell");
    Eq(1, a.Owner, "a's owner");
    Eq(3, c.Owner, "c's owner");

    // A cell freed and taken again is in use: the next eviction can take it.
    packer.Free(a);
    ShelfCell? d = packer.CellFromSize(12, 12, 5);
    True(a == d, "a's cell, freed and taken again");
    packer.Advance();
    packer.Touch(c);
    packer.Touch(again);
    packer.Touch(d);
    packer.Advance();
    packer.CellFromSize(12, 12, 6);
    Eq("3", EvictedList(packer), "the oldest of the three in use");
    packer.Release();
});

Run("shelves change class: the oldest shelf is emptied and given to another class", () =>
{
    var packer = ShelfPacker.Create(24, 24); // two shelves of two 12 by 12 cells fill it
    var cellOf = new ShelfCell?[10];
    for (int i = 1; i <= 4; i++) cellOf[i] = packer.CellFromSize(12, 12, i);
    Eq(12, cellOf[3]!.Y, "the second shelf");
    packer.Advance();
    packer.Touch(cellOf[4]); // the second shelf is newer

    // No room and no cell of the class: the first shelf (owners 1 and 2) goes.
    ShelfCell? small = packer.CellFromSize(4, 4, 5);
    Eq((0, 0, 4, 4, 5), At(small), "the small cell, at the top of the emptied shelf");
    Eq("1,2", EvictedList(packer), "the emptied shelf's owners");
    Forget(packer, cellOf);
    cellOf[5] = small;
    True(cellOf[1] is null && cellOf[2] is null, "cells of owners 1 and 2 forgotten");

    // The rest of the emptied shelf, 8 px, is room: another 4 by 4 shelf fits below.
    Eq((0, 4, 4, 8, 6), At(packer.CellFromSize(4, 8, 6)), "a class of 4 by 8, in the room left");
    Eq(0, packer.Evicted().Length, "evicted while there was room");
    Eq(5, small!.Owner, "the small cell's owner");
    packer.Release();
});

Run("shelves change class: room is joined until it is tall enough", () =>
{
    var packer = ShelfPacker.Create(24, 24);
    for (int i = 1; i <= 4; i++) packer.CellFromSize(12, 12, i);
    packer.Advance();
    ShelfCell? tall = packer.CellFromSize(20, 20, 9); // 20 tall: one 12 px shelf is not enough
    Eq((0, 0, 20, 20, 9), At(tall), "the tall cell, over both shelves");
    Eq("1,2,3,4", EvictedList(packer), "both shelves' owners");
    Eq((0, 20, 4, 4, 10), At(packer.CellFromSize(4, 4, 10)), "a small cell in the 4 px of room below");
    packer.Release();
});

Run("a shelf touched since Advance is never emptied: null, then Advance, then a cell", () =>
{
    var packer = ShelfPacker.Create(24, 24);
    for (int i = 1; i <= 4; i++) packer.CellFromSize(12, 12, i);
    True(packer.CellFromSize(4, 4, 5) is null, "a cell while every shelf was touched since Advance");
    Eq(0, packer.Evicted().Length, "evicted");
    packer.Advance();
    True(packer.CellFromSize(4, 4, 5) is not null, "no cell after Advance");
    packer.Release();
});

Run("a released packer and a page of 0 by 0 hold nothing, and every ask is total", () =>
{
    var packer = ShelfPacker.Create(24, 24);
    ShelfCell kept = packer.CellFromSize(12, 12, 1)!;
    packer.Release();
    True(!packer.Holds(4, 4), "a released packer holds a 4 by 4 cell");
    True(packer.CellFromSize(4, 4, 1) is null, "a cell from a released packer");
    Eq(0, packer.Evicted().Length, "evicted");
    packer.Touch(kept); // a cell kept past Release does nothing
    packer.Free(kept);
    packer.Advance();
    packer.Release(); // again: nothing

    var empty = ShelfPacker.Create(0, 0);
    True(empty.CellFromSize(0, 0, 1) is null, "a cell from a page of 0 by 0");
    empty.Touch(null);
    empty.Free(null);
    empty.Release();
});

Run("a cell of another packer does nothing when touched or freed", () =>
{
    var one = ShelfPacker.Create(24, 12);
    var other = ShelfPacker.Create(24, 12);
    ShelfCell a = one.CellFromSize(12, 12, 1)!;
    ShelfCell b = other.CellFromSize(12, 12, 2)!;
    other.Free(a);
    Eq(1, a.Owner, "a's owner, freed through another packer");
    one.Advance();
    other.Touch(a);
    // a was not touched by its own packer since Advance, so a full class takes it first.
    one.CellFromSize(12, 12, 3);
    True(one.CellFromSize(12, 12, 4) is not null, "the class's oldest cell");
    Eq("1", EvictedList(one), "a, never touched through its own packer, evicted");
    Eq(2, b.Owner, "b's owner");
    // The other packer's lists are as they were: its oldest cell, b, is taken alone.
    other.Advance();
    other.CellFromSize(12, 12, 5);
    other.CellFromSize(12, 12, 6);
    Eq("2", EvictedList(other), "the other packer's oldest cell");
    one.Release();
    other.Release();
});

Run("a long random sequence never hands out overlapping cells, and reports every eviction", () =>
{
    const int Owners = 400, Width = 256, Height = 384, Steps = 40_000;
    var rng = new Random(144);
    var packer = ShelfPacker.Create(Width, Height);
    var cellOf = new ShelfCell?[Owners + 1];
    var touchedAt = new ulong[Owners + 1]; // the mark each owner's cell was last touched at
    ulong mark = 0;
    int evictions = 0, flushes = 0, frees = 0, hits = 0;

    for (int step = 0; step < Steps; step++)
    {
        if (step % 25 == 0) { packer.Advance(); mark++; }
        int owner = rng.Next(1, Owners + 1);
        if (cellOf[owner] is ShelfCell held)
        {
            Eq(owner, held.Owner, "a live owner's cell's owner");
            if (rng.Next(4) == 0)
            {
                packer.Free(held);
                cellOf[owner] = null;
                frees++;
            }
            else
            {
                packer.Touch(held);
                touchedAt[owner] = mark;
                hits++;
            }
            continue;
        }

        // Mostly glyph-like sizes in a few classes, some of any size up to 89,
        // a few the page does not hold.
        bool any = rng.Next(10) == 0;
        int w = any ? rng.Next(0, 90) : rng.Next(0, 17);
        int h = any ? rng.Next(0, 90) : rng.Next(10, 23);
        if (rng.Next(50) == 0) w = 256;
        ShelfCell? cell = packer.CellFromSize(w, h, owner);
        foreach (int e in packer.Evicted()) True(touchedAt[e] != mark, $"owner {e}, touched since Advance, evicted");
        evictions += packer.Evicted().Length;
        Forget(packer, cellOf);
        if (cell is null && packer.Holds(w, h))
        {
            packer.Advance();
            mark++;
            flushes++;
            cell = packer.CellFromSize(w, h, owner);
            evictions += packer.Evicted().Length;
            Forget(packer, cellOf);
            True(cell is not null, $"no cell for {w} by {h} after Advance");
        }
        if (cell is null)
        {
            True(!packer.Holds(w, h), $"no cell for {w} by {h}, which the page holds");
            continue;
        }

        var c = At(cell);
        Eq(owner, c.Owner, "the new cell's owner");
        True(c.Width >= w && c.Height >= h, $"a cell of {c.Width} by {c.Height} for {w} by {h}");
        True(c.X >= 0 && c.Y >= 0 && c.X + c.Width <= Width && c.Y + c.Height <= Height, $"a cell off the page: {c}");
        for (int other = 1; other <= Owners; other++)
        {
            if (cellOf[other] is not ShelfCell live) continue;
            True(live != cell, $"owner {other}'s cell handed to {owner} without an eviction");
            var o = At(live);
            Eq(other, o.Owner, "a live owner's cell's owner");
            bool apart = c.X + c.Width <= o.X || o.X + o.Width <= c.X || c.Y + c.Height <= o.Y || o.Y + o.Height <= c.Y;
            True(apart, $"{c} overlaps {o}");
        }
        cellOf[owner] = cell;
        touchedAt[owner] = mark;
    }
    Console.WriteLine($"         ({evictions} evictions, {flushes} flushes, {frees} frees, {hits} hits)");
    True(evictions > 1000 && flushes > 0 && frees > 1000 && hits > 1000,
        $"the sequence did not exercise every path: {evictions} evictions, {flushes} flushes, {frees} frees, {hits} hits");
    packer.Release();
});

Run("steady use (cells taken, evicted, touched, freed) allocates no managed memory", () =>
{
    var packer = ShelfPacker.Create(256, 128);
    var cellOf = new ShelfCell?[2001];
    uint seed = 1;
    int Next(int n) { seed = seed * 1664525 + 1013904223; return (int)((seed >> 8) % (uint)n); }

    void Work()
    {
        for (int i = 0; i < 4000; i++)
        {
            if (i % 50 == 0) packer.Advance();
            int owner = 1 + Next(2000);
            if (cellOf[owner] is ShelfCell held)
            {
                if (Next(6) == 0) { packer.Free(held); cellOf[owner] = null; }
                else packer.Touch(held);
                continue;
            }
            int w = Next(40), h = 4 + Next(40);
            ShelfCell? cell = packer.CellFromSize(w, h, owner);
            foreach (int e in packer.Evicted()) cellOf[e] = null;
            if (cell is null)
            {
                packer.Advance();
                cell = packer.CellFromSize(w, h, owner);
                foreach (int e in packer.Evicted()) cellOf[e] = null;
            }
            cellOf[owner] = cell;
        }
    }

    // A node is made only when its free list is empty: when more cells are on
    // the page at once than ever before. Every cell is at least 4 by 4, so a
    // page filled with 4 by 4 cells has made every cell node it can ever need.
    // Owner 0: evicting them reports nothing.
    while (packer.CellFromSize(4, 4, 0) is not null) { }
    packer.Advance();
    Work(); // JITs the code
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 300; i++) Work();
    Eq(0L, GC.GetAllocatedBytesForCurrentThread() - before, "bytes allocated");
    packer.Release();
});

Console.WriteLine("UriList");

Run("local file URIs become paths, in order; the rest is left out", () =>
{
    const string list = "# a comment file:///not\r\nfile:///tmp/a%20b.png\r\n"
        + "https://example.com/c.png\r\nfile://localhost/tmp/%C3%A6.png\r\n"
        + "file://elsewhere/tmp/d.png\nfile://here/tmp/e.png\r\nfile:///tmp/%FF.png\r\n"
        + "file:/tmp/no-slashes.png\r\nfile:///tmp/f.png?x#y file:///tmp/g%2.png";
    string got = string.Join("|", UriList.PathsFromText(list, "here"));
    const string expected = "/tmp/a b.png|/tmp/æ.png|/tmp/e.png|/tmp/no-slashes.png"
        + "|/tmp/f.png|/tmp/g%2.png";
    Eq(expected, got, "paths");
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

/// <summary>A class node found by key, as a cache's node declares itself: on a hash chain, an LRU list and a free list through links of its own.</summary>
sealed class Entry : IDllClassNode<Entry>, IHashClassNode<Entry>
{
    public Entry? Next { get; set; }
    public Entry? Prev { get; set; }
    public Entry? HashNext { get; set; }
    public ulong Key { get; set; }
    public int Value;
}

/// <summary>A struct aligned to 8 whose fields do not add up to a multiple of 8.</summary>
struct Mixed
{
    public byte A;
    public long B;
    public byte C;
}

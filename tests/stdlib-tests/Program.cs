// Tests of bibui-stdlib: the arena (push, slices, pop, alignment, capacity,
// the zero arena), scratch scopes, and the intrusive lists over indices (push,
// pop, remove, iterate, reuse through a free list). Run with:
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

/// <summary>A struct aligned to 8 whose fields do not add up to a multiple of 8.</summary>
struct Mixed
{
    public byte A;
    public long B;
    public byte C;
}

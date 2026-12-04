// Tests of bibui-stdlib: the arena (push, pop, alignment, capacity, the zero
// arena), scratch scopes, and the intrusive lists (push, pop, remove, iterate,
// reuse through a free list). Run with: dotnet run --project tests/stdlib-tests
//
// Prints what failed and exits non-zero.

using Bibui.Stdlib;

unsafe
{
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

    // Writes a byte pattern over a node, so a test can see that reuse zeroes it.
    void Scribble(void* p, int size) => new Span<byte>(p, size).Fill(0xAB);

    // ---- Arena: push and pop ------------------------------------------------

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
        byte* a = arena.Push(10, 1);
        byte* b = arena.Push(20, 1);
        Eq((nuint)10, (nuint)(b - a), "distance from the first push to the second");
        Eq((nuint)30, arena.Pos, "Pos after 30 bytes");
        arena.Release();
    });

    Run("a push is zeroed", () =>
    {
        var arena = Arena.Create(4096);
        var span = arena.PushSpan<byte>(256);
        foreach (byte b in span) Eq((byte)0, b, "byte of a fresh push");
        arena.Release();
    });

    Run("PopTo frees what came after, and the next push reuses it, zeroed", () =>
    {
        var arena = Arena.Create(4096);
        arena.Push(16, 1);
        nuint mark = arena.Pos;
        byte* first = arena.Push(64, 1);
        Scribble(first, 64);
        arena.Push(100, 1);
        arena.PopTo(mark);
        Eq(mark, arena.Pos, "Pos after PopTo");
        byte* again = arena.Push(64, 1);
        Eq((nuint)first, (nuint)again, "address of the push after PopTo");
        for (int i = 0; i < 64; i++) Eq((byte)0, again[i], "byte of the reused push");
        arena.Release();
    });

    Run("PopTo a position at or after Pos changes nothing", () =>
    {
        var arena = Arena.Create(4096);
        arena.Push(40, 1);
        arena.PopTo(40);
        Eq((nuint)40, arena.Pos, "Pos");
        arena.Release();
    });

    Run("PopTo(0) frees everything", () =>
    {
        var arena = Arena.Create(4096);
        byte* first = arena.Push(8, 8);
        arena.Push(1000, 1);
        arena.PopTo(0);
        Eq((nuint)0, arena.Pos, "Pos");
        Eq((nuint)first, (nuint)arena.Push(8, 8), "address of the first push again");
        arena.Release();
    });

    // ---- Arena: alignment ---------------------------------------------------

    Run("Push aligns the address to every power of two up to a page", () =>
    {
        var arena = Arena.Create(1 << 20);
        for (nuint align = 1; align <= 4096; align <<= 1)
        {
            arena.Push(1, 1); // knock the position off any alignment
            byte* p = arena.Push(3, align);
            Eq((nuint)0, (nuint)p % align, $"address modulo {align}");
        }
        arena.Release();
    });

    Run("the padding an alignment needs counts in Pos", () =>
    {
        var arena = Arena.Create(4096);
        arena.Push(1, 1);
        arena.Push(8, 8);
        Eq((nuint)16, arena.Pos, "Pos after 1 byte, then 8 aligned to 8");
        arena.Release();
    });

    Run("Push<T> aligns as T is aligned", () =>
    {
        Eq((nuint)1, Arena.AlignOf<byte>(), "AlignOf<byte>");
        Eq((nuint)4, Arena.AlignOf<int>(), "AlignOf<int>");
        Eq((nuint)8, Arena.AlignOf<long>(), "AlignOf<long>");
        Eq((nuint)8, Arena.AlignOf<Mixed>(), "AlignOf<Mixed>");
        var arena = Arena.Create(4096);
        arena.Push(1, 1);
        Mixed* m = arena.Push<Mixed>(3);
        Eq((nuint)0, (nuint)m % 8, "address of a Mixed modulo 8");
        m[2] = new Mixed { A = 1, B = 2, C = 3 };
        Eq(2L, m[2].B, "a Mixed written through the pointer");
        Eq((nuint)(8 + 3 * sizeof(Mixed)), arena.Pos, "Pos after a byte and three Mixed");
        arena.Release();
    });

    // ---- Arena: capacity and the zero arena ---------------------------------

    Run("a push that fills the arena exactly fits", () =>
    {
        var arena = Arena.Create(64);
        arena.Push(64, 1);
        Eq((nuint)64, arena.Pos, "Pos");
        arena.Release();
    });

    Run("a push past the capacity throws and leaves Pos as it was", () =>
    {
        var arena = Arena.Create(64);
        arena.Push(60, 1);
        bool threw = false;
        try { arena.Push(8, 1); }
        catch (OutOfMemoryException) { threw = true; }
        True(threw, "a push past the capacity did not throw");
        Eq((nuint)60, arena.Pos, "Pos after the failed push");
        threw = false;
        try { arena.Push(1, 8); } // fits by size, not after the padding
        catch (OutOfMemoryException) { threw = true; }
        True(threw, "a push that fits only without its padding did not throw");
        arena.Release();
    });

    Run("the zero arena has no room, pushes nothing and releases as nothing", () =>
    {
        Arena arena = default;
        Eq((nuint)0, arena.Pos, "Pos");
        Eq((nuint)0, arena.Capacity, "Capacity");
        Eq(0, arena.PushSpan<int>(0).Length, "length of a push of nothing");
        arena.PopTo(0);
        bool threw = false;
        try { arena.Push(1, 1); }
        catch (OutOfMemoryException) { threw = true; }
        True(threw, "a push of a byte on the zero arena did not throw");
        arena.Release();
    });

    Run("a copy of an arena is the same arena", () =>
    {
        var arena = Arena.Create(4096);
        var copy = arena;
        copy.Push(32, 1);
        Eq((nuint)32, arena.Pos, "Pos seen through the original");
        True(copy.Is(arena), "the copy is not the same arena");
        True(!arena.Is(default), "an arena is the zero arena");
        arena.Release();
    });

    Run("memory from an arena stays put across a GC", () =>
    {
        var arena = Arena.Create(4096);
        int* p = arena.Push<int>(4);
        p[2] = 1234;
        nuint before = (nuint)p;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Eq(before, (nuint)p, "address");
        Eq(1234, p[2], "value");
        arena.Release();
    });

    // ---- Scratch ------------------------------------------------------------

    Console.WriteLine("Scratch");

    Run("a scratch scope frees what was pushed in it", () =>
    {
        nuint before;
        Arena arena;
        using (var scratch = Scratch.Begin())
        {
            arena = scratch.Arena;
            before = arena.Pos;
            scratch.Arena.PushSpan<byte>(1000);
            True(arena.Pos >= before + 1000, "Pos did not move inside the scope");
        }
        Eq(before, arena.Pos, "Pos after the scope");
    });

    Run("nested scopes on one arena each pop back to where they began", () =>
    {
        using var outer = Scratch.Begin();
        outer.Arena.Push(100, 1);
        nuint afterOuterPush = outer.Arena.Pos;
        using (var inner = Scratch.Begin())
        {
            True(inner.Arena.Is(outer.Arena), "a second Begin() took another arena");
            inner.Arena.Push(500, 1);
        }
        Eq(afterOuterPush, outer.Arena.Pos, "Pos after the inner scope");
    });

    Run("a scope that conflicts with an arena gets the other scratch arena", () =>
    {
        using var output = Scratch.Begin();
        byte* result = output.Arena.Push(16, 1);
        result[0] = 42;
        using (var temp = Scratch.Begin(output.Arena))
        {
            True(!temp.Arena.Is(output.Arena), "the conflicting arena was handed out");
            temp.Arena.Push(256, 1);
        }
        Eq((byte)42, result[0], "the result after the scratch scope ended");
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

    // ---- Lists --------------------------------------------------------------

    Console.WriteLine("Lists");

    // The values of a list from first to last, by Sll.Each.
    string Values(Item* first)
    {
        var s = "";
        foreach (Item* node in Sll.Each(first)) s += (s.Length == 0 ? "" : ",") + node->Value;
        return s;
    }

    // The values of a doubly linked list from last to first, by Prev: checks the back links.
    string ValuesBackward(Item* last)
    {
        var s = "";
        for (Item* node = last; node != null; node = node->Prev) s += (s.Length == 0 ? "" : ",") + node->Value;
        return s;
    }

    Item* NewItem(Arena arena, int value)
    {
        Item* item = arena.Push<Item>(1);
        item->Value = value;
        return item;
    }

    Run("Dll.PushBack appends, and Each walks in order", () =>
    {
        var arena = Arena.Create(4096);
        Item* first = null, last = null;
        Eq("", Values(first), "an empty list");
        for (int i = 1; i <= 4; i++) Dll.PushBack(ref first, ref last, NewItem(arena, i));
        Eq("1,2,3,4", Values(first), "forward");
        Eq("4,3,2,1", ValuesBackward(last), "backward");
        arena.Release();
    });

    Run("Dll.Remove unlinks the first, a middle, the last and the only node", () =>
    {
        var arena = Arena.Create(4096);
        Item* first = null, last = null;
        var items = new Item*[5];
        for (int i = 0; i < 5; i++) Dll.PushBack(ref first, ref last, items[i] = NewItem(arena, i + 1));

        Dll.Remove(ref first, ref last, items[2]);
        Eq("1,2,4,5", Values(first), "after removing a middle node");
        Eq("5,4,2,1", ValuesBackward(last), "backward after removing a middle node");
        True(items[2]->Next == null && items[2]->Prev == null, "a removed node kept its links");

        Dll.Remove(ref first, ref last, items[0]);
        Eq("2,4,5", Values(first), "after removing the first");
        Eq((nuint)items[1], (nuint)first, "first");

        Dll.Remove(ref first, ref last, items[4]);
        Eq("2,4", Values(first), "after removing the last");
        Eq((nuint)items[3], (nuint)last, "last");
        Eq("4,2", ValuesBackward(last), "backward after removing the last");

        Dll.Remove(ref first, ref last, items[1]);
        Dll.Remove(ref first, ref last, items[3]);
        True(first == null && last == null, "the list is not empty after removing every node");
        arena.Release();
    });

    Run("Sll.Push and Sll.Pop are last in, first out", () =>
    {
        var arena = Arena.Create(4096);
        Item* stack = null;
        for (int i = 1; i <= 3; i++) Sll.Push(ref stack, NewItem(arena, i));
        Eq("3,2,1", Values(stack), "the stack");
        Item* popped = Sll.Pop(ref stack);
        Eq(3, popped->Value, "the popped node");
        True(popped->Next == null, "a popped node kept its Next");
        Eq("2,1", Values(stack), "the stack after a pop");
        Sll.Pop(ref stack);
        Sll.Pop(ref stack);
        True(Sll.Pop(ref stack) == null, "a pop of an empty stack returned a node");
        arena.Release();
    });

    Run("Each lets the loop move the node it is on to another list", () =>
    {
        var arena = Arena.Create(4096);
        Item* first = null, last = null, free = null;
        for (int i = 1; i <= 4; i++) Dll.PushBack(ref first, ref last, NewItem(arena, i));
        foreach (Item* node in Sll.Each(first))
        {
            if (node->Value % 2 == 0)
            {
                Dll.Remove(ref first, ref last, node);
                Sll.Push(ref free, node);
            }
        }
        Eq("1,3", Values(first), "the live list");
        Eq("4,2", Values(free), "the free list");
        arena.Release();
    });

    Run("a freed node is reused, zeroed, before the arena grows", () =>
    {
        var arena = Arena.Create(4096);
        Item* first = null, last = null, free = null;
        Item* a = Sll.NodeFromFreeList(ref free, arena);
        a->Value = 1;
        Dll.PushBack(ref first, ref last, a);
        Item* b = Sll.NodeFromFreeList(ref free, arena);
        b->Value = 2;
        Dll.PushBack(ref first, ref last, b);
        nuint pos = arena.Pos;

        Dll.Remove(ref first, ref last, a);
        Scribble(&a->Value, sizeof(int));
        Sll.Push(ref free, a);

        Item* reused = Sll.NodeFromFreeList(ref free, arena);
        Eq((nuint)a, (nuint)reused, "address of the reused node");
        Eq(0, reused->Value, "Value of the reused node");
        True(reused->Next == null && reused->Prev == null, "the reused node kept links");
        Eq(pos, arena.Pos, "Pos after reusing a node");
        True(free == null, "the free list is not empty");

        Item* fresh = Sll.NodeFromFreeList(ref free, arena);
        True(arena.Pos > pos, "an empty free list did not push on the arena");
        True(fresh != a && fresh != b, "a fresh node aliases a live one");
        arena.Release();
    });

    // ---- No garbage ---------------------------------------------------------

    Console.WriteLine("Allocation");

    Run("pushes, pops, scratch scopes and list operations allocate no managed memory", () =>
    {
        var arena = Arena.Create(1 << 16);
        Item* first = null, last = null, free = null;

        void Work()
        {
            nuint mark = arena.Pos;
            for (int i = 0; i < 100; i++)
            {
                Item* node = Sll.NodeFromFreeList(ref free, arena);
                node->Value = i;
                Dll.PushBack(ref first, ref last, node);
            }
            int sum = 0;
            foreach (Item* node in Sll.Each(first)) sum += node->Value;
            while (first != null)
            {
                Item* node = first;
                Dll.Remove(ref first, ref last, node);
                Sll.Push(ref free, node);
            }
            using (var scratch = Scratch.Begin(arena))
            {
                scratch.Arena.PushSpan<long>(64)[0] = sum;
                arena.PushSpan<byte>(32);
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
}

/// <summary>A doubly linked node, as a node type of bibui's declares itself.</summary>
unsafe struct Item : IDllNode<Item>
{
    public Item* Next;
    public Item* Prev;
    public int Value;

    public static ref Item* NextOf(Item* node) => ref node->Next;
    public static ref Item* PrevOf(Item* node) => ref node->Prev;
}

/// <summary>A struct aligned to 8 that is not a multiple of 8 in its fields' sum.</summary>
struct Mixed
{
    public byte A;
    public long B;
    public byte C;
}

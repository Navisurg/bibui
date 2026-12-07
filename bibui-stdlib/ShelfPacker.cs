using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Bibui.Stdlib;

/// <summary>
/// Packs rectangular cells onto one page, as an atlas needs: it hands out where
/// a cell is (x, y and its size) and knows nothing of what is drawn there. A
/// page is cut into shelves, horizontal bands the page's width, as they are
/// needed. A shelf takes one class, a cell size rounded up (<see cref="CellSideFromSide"/>),
/// and all its cells are that size, so a freed cell is exactly reusable and
/// nothing fragments.
///
/// <para>Cells are nodes on an arena, reused through a free list. Each class
/// keeps its cells in use on a list in the order they were last touched, and
/// the shelves are on a list in the order their newest cell was touched. A
/// caller touches a cell (<see cref="Touch"/>) each time it draws from it, and
/// calls <see cref="Advance"/> when what it has drawn so far is done with: at a
/// frame's start, and after it flushes. A cell touched since the last
/// <see cref="Advance"/> is never taken from its owner.</para>
///
/// <para>Full is not a failure. <see cref="CellFromSize"/> takes, in order:</para>
/// <list type="number">
/// <item>a free cell of the class;</item>
/// <item>a new shelf for the class, from the page's free room;</item>
/// <item>the class's least recently touched cell, if it was not touched since the last <see cref="Advance"/>;</item>
/// <item>the shelf whose newest cell is oldest, if not touched since the last
/// <see cref="Advance"/>: it is emptied, its cells evicted, and joined with the
/// free room beside it; this repeats until the room is tall enough for the
/// class, which takes it;</item>
/// <item>else every shelf was touched since the last <see cref="Advance"/>:
/// it returns 0. The caller draws what it has, calls <see cref="Advance"/> and
/// asks again, which then cannot return 0.</item>
/// </list>
/// <para>A cell that is taken from its owner (3 and 4) is reported in
/// <see cref="Evicted"/>, by the owner index the caller gave it, so the caller
/// can forget it. The page never shrinks and nothing here grows past what the
/// page can hold: the node arenas are sized from the page at
/// <see cref="Create"/>.</para>
///
/// <para><see cref="ShelfPacker"/> is a handle, as <see cref="Arena"/> is: a
/// copy names the same packer. Whoever calls <see cref="Create"/> owns it and
/// releases it. A packer is used from one thread at a time.
/// <c>default(ShelfPacker)</c> is a valid packer with no page: it holds no
/// cell, every ask returns 0 or nothing, and releasing it does nothing.</para>
/// </summary>
public readonly struct ShelfPacker
{
    /// <summary>The largest side a cell has: a side over it has no class, and is not packed.</summary>
    public const int MaxSide = 255;

    /// <summary>The largest side a page may have.</summary>
    public const int MaxPageSide = 16384;

    // The side of each class, in steps of 4 to 32, of 8 to 64, of 16 to 128
    // and of 32 to 255.
    private static readonly byte[] Sides = [4, 8, 12, 16, 20, 24, 28, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 255];
    private const int SideCount = 20;

    // A class is 1 + width index * SideCount + height index; 0 is no class.
    private const int ClassCount = SideCount * SideCount;

    // null: the zero packer. The only pointer in the type; nothing public hands it out.
    private readonly unsafe State* _s;

    private unsafe ShelfPacker(State* s) => _s = s;

    /// <summary>
    /// A packer for a page of <paramref name="pageWidth"/> by
    /// <paramref name="pageHeight"/> px, at most <see cref="MaxPageSide"/> a side.
    /// The whole page is free room. The caller owns it and frees it with
    /// <see cref="Release"/>. Its node arenas are sized for the most cells and
    /// shelves the page can hold at once, and commit only what is touched.
    /// </summary>
    public static unsafe ShelfPacker Create(int pageWidth, int pageHeight)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pageWidth);
        ArgumentOutOfRangeException.ThrowIfNegative(pageHeight);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageWidth, MaxPageSide);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageHeight, MaxPageSide);

        // Every cell is at least 4 px a side and every shelf at least 1 px tall,
        // so the page bounds how many of each can be live; slot 0 of each is nil.
        nuint maxCells = 1 + (nuint)(pageWidth / 4) * (nuint)(pageHeight / 4);
        nuint maxShelves = 2 + (nuint)pageHeight;

        var stateArena = Arena.Create((nuint)(sizeof(State) + (ClassCount + 1) * sizeof(ClassLists) + 128));
        var s = (State*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(stateArena.Push<State>(1)));
        s->StateArena = stateArena;
        s->Classes = (ClassLists*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(stateArena.Push<ClassLists>(ClassCount + 1)));
        s->CellArena = Arena.Create(maxCells * (nuint)sizeof(CellNode) + 64);
        s->Cells = (CellNode*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(s->CellArena.Push<CellNode>(1)));
        s->CellCount = 1;
        s->ShelfArena = Arena.Create(maxShelves * (nuint)sizeof(ShelfNode) + 64);
        s->Shelves = (ShelfNode*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(s->ShelfArena.Push<ShelfNode>(1)));
        s->ShelfCount = 1;
        s->EvictedArena = Arena.Create(maxCells * sizeof(int) + 64);
        s->PageWidth = pageWidth;
        s->PageHeight = pageHeight;

        if (pageWidth > 0 && pageHeight > 0)
        {
            int room = ShelfNew(s);
            s->Shelves[room].Height = pageHeight;
            Dll.PushBack(Shelves(s), ref s->RoomFirst, ref s->RoomLast, room);
        }
        return new ShelfPacker(s);
    }

    /// <summary>Frees the packer's memory. No cell of it may be used afterwards. Does nothing for the zero packer.</summary>
    public unsafe void Release()
    {
        if (_s == null) return;
        Arena state = _s->StateArena;
        _s->CellArena.Release();
        _s->ShelfArena.Release();
        _s->EvictedArena.Release();
        state.Release();
    }

    /// <summary>
    /// The side of the cell class a side of <paramref name="side"/> px rounds
    /// up to; 0 when it is over <see cref="MaxSide"/>. A side of 0 rounds up to
    /// the smallest class, as any other side does.
    /// </summary>
    public static int CellSideFromSide(int side)
    {
        int index = SideIndexFromSide(side);
        return index < 0 ? 0 : Sides[index];
    }

    /// <summary>
    /// True when this page holds a cell of <paramref name="width"/> by
    /// <paramref name="height"/> px: both sides at most <see cref="MaxSide"/>, and
    /// the class's cell no larger than the page. When it is false,
    /// <see cref="CellFromSize"/> returns 0 for the size however often it is
    /// asked: the caller draws it without a cell.
    /// </summary>
    public unsafe bool Holds(int width, int height)
    {
        if (_s == null) return false;
        int wi = SideIndexFromSide(width), hi = SideIndexFromSide(height);
        return wi >= 0 && hi >= 0 && Sides[wi] <= _s->PageWidth && Sides[hi] <= _s->PageHeight;
    }

    /// <summary>
    /// A cell of at least <paramref name="width"/> by <paramref name="height"/>
    /// px, its size the class's, for <paramref name="owner"/>: an index of the
    /// caller's that the cell keeps, and that <see cref="Evicted"/> reports if
    /// the cell is taken from it (0 is reported as nothing). The cell counts as
    /// touched. Cells of other owners it had to take are in <see cref="Evicted"/>
    /// until the next call. Returns 0 when the page does not hold the size
    /// (<see cref="Holds"/>), or when every cell that could make room was touched
    /// since the last <see cref="Advance"/>: draw what is drawn so far, call
    /// <see cref="Advance"/>, and ask again.
    /// </summary>
    public unsafe int CellFromSize(int width, int height, int owner)
    {
        if (_s == null) return 0;
        State* s = _s;
        s->EvictedArena.PopTo(0);
        s->EvictedCount = 0;
        if (!Holds(width, height)) return 0;
        int wi = SideIndexFromSide(width), hi = SideIndexFromSide(height);
        int cls = 1 + wi * SideCount + hi;
        int cellHeight = Sides[hi];
        ref ClassLists lists = ref s->Classes[cls];

        // ---- 1. a free cell of the class -------------------------------------
        if (lists.WithRoomFirst != 0) return CellFromRoom(s, lists.WithRoomFirst, owner);

        // ---- 2. a new shelf, from the page's free room ------------------------
        int room = RoomForHeight(s, cellHeight);
        if (room != 0) return CellFromRoom(s, ShelfFromRoom(s, room, cls), owner);

        // ---- 3. the class's least recently touched cell -----------------------
        int oldest = lists.LruFirst;
        if (oldest != 0 && s->Cells[oldest].Mark != s->Mark)
        {
            ref CellNode cell = ref s->Cells[oldest];
            EvictedPush(s, cell.Owner);
            cell.Owner = owner;
            CellTouch(s, oldest);
            return oldest;
        }

        // ---- 4. the shelves whose newest cell is oldest -----------------------
        // Emptied oldest first and joined with the room beside each, until the
        // room is tall enough. The shelves' list is in the order they were
        // touched, so once its first was touched since the last Advance, all were.
        while (s->ShelvesFirst != 0 && s->Shelves[s->ShelvesFirst].Mark != s->Mark)
        {
            room = RoomFromShelf(s, s->ShelvesFirst);
            if (s->Shelves[room].Height >= cellHeight) return CellFromRoom(s, ShelfFromRoom(s, room, cls), owner);
        }

        // ---- 5. every shelf was touched since the last Advance ----------------
        return 0;
    }

    /// <summary>
    /// The owners of the cells the last <see cref="CellFromSize"/> took from
    /// them, each once, 0s left out: the caller forgets each owner's cell. Valid
    /// until the next <see cref="CellFromSize"/>; empty for the zero packer.
    /// </summary>
    public unsafe ReadOnlySpan<int> Evicted()
    {
        if (_s == null) return default;
        return _s->EvictedArena.Span(new ArenaSlice<int>(0, _s->EvictedCount));
    }

    /// <summary>
    /// The cell <paramref name="cell"/> was drawn from: it becomes its class's
    /// most recently touched cell, and its shelf the most recently touched
    /// shelf. Only the first touch after an <see cref="Advance"/> moves anything.
    /// Touching 0, a free cell or an index this packer never handed out does
    /// nothing.
    /// </summary>
    public unsafe void Touch(int cell)
    {
        State* s = _s;
        if (s == null || (uint)cell >= (uint)s->CellCount) return;
        if (s->Cells[cell].Mark == s->Mark || !InUse(s, cell)) return;
        CellTouch(s, cell);
    }

    /// <summary>
    /// The cell <paramref name="cell"/> is no longer wanted by its owner: it is
    /// free, and its class takes a free cell before it makes room or evicts
    /// (step 1). Nothing is reported in <see cref="Evicted"/> for it. Freeing 0,
    /// a free cell or an index this packer never handed out does nothing.
    /// </summary>
    public unsafe void Free(int cell)
    {
        State* s = _s;
        if (s == null || (uint)cell >= (uint)s->CellCount || !InUse(s, cell)) return;
        ref CellNode c = ref s->Cells[cell];
        ref ShelfNode shelf = ref s->Shelves[c.Shelf];
        ref ClassLists lists = ref s->Classes[c.Class];
        if (!HasRoom(ref shelf)) RoomListAdd(s, ref lists, c.Shelf);
        Dll.Remove(Cells(s), ref lists.LruFirst, ref lists.LruLast, cell);
        c.Owner = 0;
        Sll.Push(Cells(s), ref shelf.Free, cell);
    }

    /// <summary>
    /// What was drawn from the cells touched so far is done with: they may be
    /// taken again. Called as a frame begins, and after a flush.
    /// </summary>
    public unsafe void Advance()
    {
        if (_s != null) _s->Mark++;
    }

    /// <summary>
    /// Where cell <paramref name="cell"/> is on the page, its size (its class's)
    /// and its owner. The zero <see cref="ShelfCell"/> for 0 or an index this
    /// packer never handed out.
    /// </summary>
    public unsafe ShelfCell Cell(int cell)
    {
        State* s = _s;
        if (s == null || cell <= 0 || cell >= s->CellCount) return default;
        ref CellNode c = ref s->Cells[cell];
        if (c.Class == 0) return default;
        int cls = c.Class - 1;
        return new ShelfCell(c.X, c.Y, Sides[cls / SideCount], Sides[cls % SideCount], c.Owner);
    }

    // ---- The steps ---------------------------------------------------------

    // The index of the class side a side rounds up to; -1 over MaxSide.
    private static int SideIndexFromSide(int side)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(side);
        if (side <= 32) return (Math.Max(side, 1) + 3) / 4 - 1;
        if (side <= 64) return 8 + (side - 33) / 8;
        if (side <= 128) return 12 + (side - 65) / 16;
        if (side <= MaxSide) return 16 + (side - 129) / 32;
        return -1;
    }

    // A cell of a shelf with room, for owner: a freed one, else the next column.
    private static unsafe int CellFromRoom(State* s, int shelfIndex, int owner)
    {
        ref ShelfNode shelf = ref s->Shelves[shelfIndex];
        ref ClassLists lists = ref s->Classes[shelf.Class];
        int cell = Sll.Pop(Cells(s), ref shelf.Free);
        if (cell == 0)
        {
            cell = CellNew(s);
            ref CellNode fresh = ref s->Cells[cell];
            fresh.Shelf = shelfIndex;
            fresh.Class = shelf.Class;
            fresh.X = shelf.Fresh * Sides[(shelf.Class - 1) / SideCount];
            fresh.Y = shelf.Y;
            fresh.ShelfNext = shelf.Cells;
            shelf.Cells = cell;
            shelf.Fresh++;
        }
        if (!HasRoom(ref shelf)) RoomListRemove(s, ref lists, shelfIndex);
        ref CellNode c = ref s->Cells[cell];
        c.Owner = owner;
        c.Mark = s->Mark;
        Dll.PushBack(Cells(s), ref lists.LruFirst, ref lists.LruLast, cell);
        ShelfTouch(s, c.Shelf);
        return cell;
    }

    // The shortest free room at least height tall, or 0.
    private static unsafe int RoomForHeight(State* s, int height)
    {
        int best = 0;
        foreach (int room in Sll.Each(Shelves(s), s->RoomFirst))
        {
            int h = s->Shelves[room].Height;
            if (h >= height && (best == 0 || h < s->Shelves[best].Height)) best = room;
        }
        return best;
    }

    // Room becomes a shelf of the class, as tall as its cells; what is left
    // below stays room.
    private static unsafe int ShelfFromRoom(State* s, int room, int cls)
    {
        Dll.Remove(Shelves(s), ref s->RoomFirst, ref s->RoomLast, room);
        int cellWidth = Sides[(cls - 1) / SideCount], cellHeight = Sides[(cls - 1) % SideCount];
        ref ShelfNode shelf = ref s->Shelves[room];
        if (shelf.Height > cellHeight)
        {
            int rest = ShelfNew(s);
            ref ShelfNode below = ref s->Shelves[rest];
            below.Y = shelf.Y + cellHeight;
            below.Height = shelf.Height - cellHeight;
            below.Above = room;
            below.Below = shelf.Below;
            if (shelf.Below != 0) s->Shelves[shelf.Below].Above = rest;
            shelf.Below = rest;
            shelf.Height = cellHeight;
            Dll.PushBack(Shelves(s), ref s->RoomFirst, ref s->RoomLast, rest);
        }
        shelf.Class = cls;
        shelf.Columns = s->PageWidth / cellWidth;
        shelf.Mark = s->Mark;
        Dll.PushBack(Shelves(s), ref s->ShelvesFirst, ref s->ShelvesLast, room);
        RoomListAdd(s, ref s->Classes[cls], room);
        return room;
    }

    // Empties a shelf: its cells are evicted and their nodes freed, and it
    // becomes room, joined with the room above and below it. Returns the room.
    private static unsafe int RoomFromShelf(State* s, int shelfIndex)
    {
        ref ShelfNode shelf = ref s->Shelves[shelfIndex];
        ref ClassLists lists = ref s->Classes[shelf.Class];
        Span<CellNode> cells = Cells(s);
        int cell = shelf.Cells;
        while (cell != 0)
        {
            int next = cells[cell].ShelfNext;
            if (InUse(s, cell))
            {
                EvictedPush(s, cells[cell].Owner);
                Dll.Remove(cells, ref lists.LruFirst, ref lists.LruLast, cell);
            }
            cells[cell] = default;
            Sll.Push(cells, ref s->FreeCells, cell);
            cell = next;
        }
        if (HasRoom(ref shelf)) RoomListRemove(s, ref lists, shelfIndex);
        Dll.Remove(Shelves(s), ref s->ShelvesFirst, ref s->ShelvesLast, shelfIndex);
        shelf.Class = 0;
        shelf.Columns = shelf.Fresh = shelf.Free = shelf.Cells = 0;

        // ---- joined with the room beside it ----------------------------------
        int room = shelfIndex;
        int above = shelf.Above;
        if (above != 0 && s->Shelves[above].Class == 0)
        {
            Dll.Remove(Shelves(s), ref s->RoomFirst, ref s->RoomLast, above);
            room = ShelfJoin(s, above, shelfIndex);
        }
        int below = s->Shelves[room].Below;
        if (below != 0 && s->Shelves[below].Class == 0)
        {
            Dll.Remove(Shelves(s), ref s->RoomFirst, ref s->RoomLast, below);
            room = ShelfJoin(s, room, below);
        }
        Dll.PushBack(Shelves(s), ref s->RoomFirst, ref s->RoomLast, room);
        return room;
    }

    // Two pieces of room, upper right above lower, become upper; lower's node is freed.
    private static unsafe int ShelfJoin(State* s, int upper, int lower)
    {
        ref ShelfNode u = ref s->Shelves[upper];
        ref ShelfNode l = ref s->Shelves[lower];
        u.Height += l.Height;
        u.Below = l.Below;
        if (l.Below != 0) s->Shelves[l.Below].Above = upper;
        l = default;
        Sll.Push(Shelves(s), ref s->FreeShelves, lower);
        return upper;
    }

    // Moves a cell in use, not touched at this mark, to the end of its
    // class's list, and its shelf to the end of the shelves'.
    private static unsafe void CellTouch(State* s, int cell)
    {
        ref CellNode c = ref s->Cells[cell];
        ref ClassLists lists = ref s->Classes[c.Class];
        if (lists.LruLast != cell)
        {
            Span<CellNode> cells = Cells(s);
            Dll.Remove(cells, ref lists.LruFirst, ref lists.LruLast, cell);
            Dll.PushBack(cells, ref lists.LruFirst, ref lists.LruLast, cell);
        }
        c.Mark = s->Mark;
        ShelfTouch(s, c.Shelf);
    }

    private static unsafe void ShelfTouch(State* s, int shelf)
    {
        ref ShelfNode node = ref s->Shelves[shelf];
        if (node.Mark == s->Mark) return;
        if (s->ShelvesLast != shelf)
        {
            Span<ShelfNode> shelves = Shelves(s);
            Dll.Remove(shelves, ref s->ShelvesFirst, ref s->ShelvesLast, shelf);
            Dll.PushBack(shelves, ref s->ShelvesFirst, ref s->ShelvesLast, shelf);
        }
        node.Mark = s->Mark;
    }

    // ---- Nodes and lists -------------------------------------------------

    // In use: on its class's list. A free cell is on its shelf's free stack
    // and an unused node on the free nodes, both by Next alone, so neither has
    // a Prev nor is first of a class's list.
    private static unsafe bool InUse(State* s, int cell)
    {
        ref CellNode c = ref s->Cells[cell];
        return c.Class != 0 && (c.Prev != 0 || s->Classes[c.Class].LruFirst == cell);
    }

    private static bool HasRoom(ref ShelfNode shelf) => shelf.Free != 0 || shelf.Fresh < shelf.Columns;

    private static unsafe Span<CellNode> Cells(State* s) => new(s->Cells, s->CellCount);

    private static unsafe Span<ShelfNode> Shelves(State* s) => new(s->Shelves, s->ShelfCount);

    // A zeroed cell node: a freed one, else pushed at the end of the cell arena.
    private static unsafe int CellNew(State* s)
    {
        int cell = Sll.Pop(Cells(s), ref s->FreeCells);
        if (cell == 0)
        {
            s->CellArena.Push<CellNode>(1);
            cell = s->CellCount++;
        }
        s->Cells[cell] = default;
        return cell;
    }

    // A zeroed shelf node: a freed one, else pushed at the end of the shelf arena.
    private static unsafe int ShelfNew(State* s)
    {
        int shelf = Sll.Pop(Shelves(s), ref s->FreeShelves);
        if (shelf == 0)
        {
            s->ShelfArena.Push<ShelfNode>(1);
            shelf = s->ShelfCount++;
        }
        s->Shelves[shelf] = default;
        return shelf;
    }

    private static unsafe void EvictedPush(State* s, int owner)
    {
        if (owner == 0) return;
        s->EvictedArena.Push<int>(1)[0] = owner;
        s->EvictedCount++;
    }

    // The class's shelves with room are linked by RoomNext and RoomPrev, a
    // second pair of links beside Next and Prev, so the list is kept here.
    private static unsafe void RoomListAdd(State* s, ref ClassLists lists, int shelf)
    {
        ref ShelfNode node = ref s->Shelves[shelf];
        node.RoomNext = 0;
        node.RoomPrev = lists.WithRoomLast;
        if (lists.WithRoomLast != 0) s->Shelves[lists.WithRoomLast].RoomNext = shelf;
        else lists.WithRoomFirst = shelf;
        lists.WithRoomLast = shelf;
    }

    private static unsafe void RoomListRemove(State* s, ref ClassLists lists, int shelf)
    {
        ref ShelfNode node = ref s->Shelves[shelf];
        if (node.RoomPrev != 0) s->Shelves[node.RoomPrev].RoomNext = node.RoomNext;
        else lists.WithRoomFirst = node.RoomNext;
        if (node.RoomNext != 0) s->Shelves[node.RoomNext].RoomPrev = node.RoomPrev;
        else lists.WithRoomLast = node.RoomPrev;
        node.RoomNext = node.RoomPrev = 0;
    }

    // ---- The data --------------------------------------------------------

    // The packer's state, on its own arena, followed there by the class table.
    // The handle points at it; every node index below is into Cells or Shelves,
    // 0 is nil.
    private unsafe struct State
    {
        public Arena StateArena;    // this, and the class table
        public Arena CellArena;     // the cell nodes, pushed one at a time, so one span from Cells
        public Arena ShelfArena;    // the shelf nodes, likewise
        public Arena EvictedArena;  // the owners the last CellFromSize evicted, popped at each call
        public CellNode* Cells;     // the cell arena's first node, the nil one
        public ShelfNode* Shelves;  // the shelf arena's first node, the nil one
        public ClassLists* Classes; // per class, its lists; [0] is no class
        public int CellCount, ShelfCount;   // nodes pushed so far, the nil node included
        public int FreeCells, FreeShelves;  // nodes to reuse, stacks by Next
        public int ShelvesFirst, ShelvesLast; // shelves with a class, by the newest touch of a cell, oldest first
        public int RoomFirst, RoomLast;       // free room: shelves with no class, by Next and Prev
        public int PageWidth, PageHeight;
        public int EvictedCount;
        public ulong Mark;                    // counted up by Advance; a cell touched at this mark is not taken
    }

    private struct ClassLists
    {
        public int LruFirst, LruLast;           // the cells in use, by their last touch, oldest first
        public int WithRoomFirst, WithRoomLast; // the shelves with a free cell or a column never used, by RoomNext
    }

    private struct CellNode : IDllNode<CellNode>
    {
        public int Next, Prev;  // in use: its class's list. Free: its shelf's free stack (Next). Unused node: the free nodes (Next)
        public int ShelfNext;   // the cells made on its shelf, from the first made until the shelf is emptied
        public int Shelf;       // the shelf it is on
        public int Class;       // its shelf's class; 0 on an unused node
        public int X, Y;        // its top-left on the page, px
        public int Owner;       // the caller's index, reported when it is evicted; 0 while free
        public ulong Mark;      // the mark it was last touched at

        public static ref int NextOf(ref CellNode node) => ref node.Next;
        public static ref int PrevOf(ref CellNode node) => ref node.Prev;
    }

    private struct ShelfNode : IDllNode<ShelfNode>
    {
        public int Next, Prev;          // with a class: the shelves' list. Room: the room list. Unused node: the free nodes (Next)
        public int Above, Below;        // the shelf or room above and below it on the page
        public int RoomNext, RoomPrev;  // its class's shelves with room, while it has room
        public int Y, Height;           // its band of the page, px
        public int Class;               // its cells' class; 0: free room
        public int Columns;             // cells across the page
        public int Fresh;               // columns handed out so far, from the left
        public int Free;                // its freed cells, a stack by Next
        public int Cells;               // every cell made on it, by ShelfNext
        public ulong Mark;              // the newest mark a cell of it was touched at

        public static ref int NextOf(ref ShelfNode node) => ref node.Next;
        public static ref int PrevOf(ref ShelfNode node) => ref node.Prev;
    }
}

/// <summary>
/// A cell of a <see cref="ShelfPacker"/>: its top-left on the page, its size
/// (its class's, at least the size asked for) and its owner, the caller's
/// index. <c>default</c> is no cell.
/// </summary>
public readonly record struct ShelfCell(int X, int Y, int Width, int Height, int Owner);

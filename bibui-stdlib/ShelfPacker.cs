namespace Bibui.Stdlib;

/// <summary>
/// Packs rectangular cells onto one page, as an atlas needs: it hands out where
/// a cell is (x, y and its size) and knows nothing of what is drawn there. A
/// page is cut into shelves, horizontal bands the page's width, as they are
/// needed. A shelf takes one class, a cell size rounded up (<see cref="CellSideFromSide"/>),
/// and all its cells are that size, so a freed cell is exactly reusable and
/// nothing fragments.
///
/// <para>Cells (<see cref="ShelfCell"/>) and shelves are nodes linked by
/// reference, reused through free lists: a node is made only when its free list
/// is empty, which is when more of them are on the page at once than ever
/// before. The page bounds that, so a page in steady use allocates nothing.
/// Each class keeps its
/// cells in use on a list in the order they were last touched, and the shelves
/// are on a list in the order their newest cell was touched. A caller touches a
/// cell (<see cref="Touch"/>) each time it draws from it, and calls
/// <see cref="Advance"/> when what it has drawn so far is done with: at a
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
/// it returns null. The caller draws what it has, calls <see cref="Advance"/>
/// and asks again, which then cannot return null.</item>
/// </list>
/// <para>A cell that is taken from its owner (3 and 4) is reported in
/// <see cref="Evicted"/>, by the owner index the caller gave it, so the caller
/// can forget it. The page never shrinks.</para>
///
/// <para>Whoever calls <see cref="Create"/> owns the packer and releases it
/// (<see cref="Release"/>): the evicted owners are on an arena of its own. A
/// packer is used from one thread at a time.</para>
/// </summary>
public sealed class ShelfPacker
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

    // ---- The data --------------------------------------------------------

    private ClassLists[] _classes = [];     // per class, its lists; [0] is no class. Empty with no page
    private Shelf? _shelvesFirst, _shelvesLast; // shelves with a class, by the newest touch of a cell, oldest first
    private Shelf? _roomFirst, _roomLast;   // free room: shelves with no class, by Next and Prev
    private Shelf? _freeShelves;            // shelf nodes to reuse, a stack by Next
    private ShelfCell? _freeCells;          // cell nodes to reuse, a stack by Next
    private Arena _evicted;                 // the owners the last CellFromSize evicted, popped at each call
    private int _evictedCount;
    private int _pageWidth, _pageHeight;    // 0 by 0: no page, after Release
    private ulong _mark;                    // counted up by Advance; a cell touched at this mark is not taken

    // A class's lists: list heads, so values, in one table by class.
    private struct ClassLists
    {
        public ShelfCell? LruFirst, LruLast;         // the cells in use, by their last touch, oldest first
        public Shelf? WithRoomFirst, WithRoomLast;   // the shelves with a free cell or a column never used, by RoomNext
    }

    // A band of the page: a shelf of one class's cells, or free room (Class 0).
    internal sealed class Shelf : IDllClassNode<Shelf>
    {
        public Shelf? Next { get; set; }    // with a class: the shelves' list. Room: the room list. Unused node: the free shelves
        public Shelf? Prev { get; set; }
        public Shelf? Above, Below;         // the shelf or room above and below it on the page
        public Shelf? RoomNext, RoomPrev;   // its class's shelves with room, while it has room
        public int Y, Height;               // its band of the page, px
        public int Class;                   // its cells' class; 0: free room
        public int Columns;                 // cells across the page
        public int Fresh;                   // columns handed out so far, from the left
        public ShelfCell? Free;             // its freed cells, a stack by Next
        public ShelfCell? Cells;            // every cell made on it, by ShelfNext
        public ulong Mark;                  // the newest mark a cell of it was touched at
    }

    private ShelfPacker() { }

    /// <summary>
    /// A packer for a page of <paramref name="pageWidth"/> by
    /// <paramref name="pageHeight"/> px, at most <see cref="MaxPageSide"/> a side.
    /// The whole page is free room. The caller owns it and frees it with
    /// <see cref="Release"/>.
    /// </summary>
    public static ShelfPacker Create(int pageWidth, int pageHeight)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pageWidth);
        ArgumentOutOfRangeException.ThrowIfNegative(pageHeight);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageWidth, MaxPageSide);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageHeight, MaxPageSide);

        // One ask evicts at most every cell on the page, each at least 4 px a
        // side; only the pages of the arena an eviction touches are committed.
        nuint maxCells = (nuint)(pageWidth / 4) * (nuint)(pageHeight / 4);
        var packer = new ShelfPacker
        {
            _classes = new ClassLists[ClassCount + 1],
            _evicted = Arena.Create(maxCells * sizeof(int) + 64),
            _pageWidth = pageWidth,
            _pageHeight = pageHeight,
        };
        if (pageWidth > 0 && pageHeight > 0)
        {
            var room = new Shelf { Height = pageHeight };
            Dll.PushBack(ref packer._roomFirst, ref packer._roomLast, room);
        }
        return packer;
    }

    /// <summary>
    /// Frees the packer's memory. It holds no page afterwards: every ask returns
    /// null or nothing, and a cell it handed out does nothing when touched or
    /// freed. Releasing it again does nothing.
    /// </summary>
    public void Release()
    {
        // A cell with no shelf is out of use; the caller may still hold some.
        for (Shelf? shelf = _shelvesFirst; shelf is not null; shelf = shelf.Next)
            for (ShelfCell? cell = shelf.Cells; cell is not null; cell = cell.ShelfNext) cell.Shelf = null;
        _evicted.Release();
        _evicted = default;
        _evictedCount = 0;
        _classes = [];
        _shelvesFirst = _shelvesLast = _roomFirst = _roomLast = _freeShelves = null;
        _freeCells = null;
        _pageWidth = _pageHeight = 0;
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
    /// <see cref="CellFromSize"/> returns null for the size however often it is
    /// asked: the caller draws it without a cell.
    /// </summary>
    public bool Holds(int width, int height)
    {
        int wi = SideIndexFromSide(width), hi = SideIndexFromSide(height);
        return wi >= 0 && hi >= 0 && Sides[wi] <= _pageWidth && Sides[hi] <= _pageHeight;
    }

    /// <summary>
    /// A cell of at least <paramref name="width"/> by <paramref name="height"/>
    /// px, its size the class's, for <paramref name="owner"/>: an index of the
    /// caller's that the cell keeps, and that <see cref="Evicted"/> reports if
    /// the cell is taken from it (0 is reported as nothing). The cell counts as
    /// touched. Cells of other owners it had to take are in <see cref="Evicted"/>
    /// until the next call. Returns null when the page does not hold the size
    /// (<see cref="Holds"/>), or when every cell that could make room was touched
    /// since the last <see cref="Advance"/>: draw what is drawn so far, call
    /// <see cref="Advance"/>, and ask again.
    /// </summary>
    public ShelfCell? CellFromSize(int width, int height, int owner)
    {
        _evicted.PopTo(0);
        _evictedCount = 0;
        if (!Holds(width, height)) return null;
        int wi = SideIndexFromSide(width), hi = SideIndexFromSide(height);
        int cls = 1 + wi * SideCount + hi;
        int cellHeight = Sides[hi];
        ref ClassLists lists = ref _classes[cls];

        // ---- 1. a free cell of the class -------------------------------------
        if (lists.WithRoomFirst is not null) return CellFromRoom(lists.WithRoomFirst, owner);

        // ---- 2. a new shelf, from the page's free room ------------------------
        Shelf? room = RoomForHeight(cellHeight);
        if (room is not null) return CellFromRoom(ShelfFromRoom(room, cls), owner);

        // ---- 3. the class's least recently touched cell -----------------------
        ShelfCell? oldest = lists.LruFirst;
        if (oldest is not null && oldest.Mark != _mark)
        {
            EvictedPush(oldest.Owner);
            oldest.Owner = owner;
            CellTouch(oldest);
            return oldest;
        }

        // ---- 4. the shelves whose newest cell is oldest -----------------------
        // Emptied oldest first and joined with the room beside each, until the
        // room is tall enough. The shelves' list is in the order they were
        // touched, so once its first was touched since the last Advance, all were.
        while (_shelvesFirst is not null && _shelvesFirst.Mark != _mark)
        {
            room = RoomFromShelf(_shelvesFirst);
            if (room.Height >= cellHeight) return CellFromRoom(ShelfFromRoom(room, cls), owner);
        }

        // ---- 5. every shelf was touched since the last Advance ----------------
        return null;
    }

    /// <summary>
    /// The owners of the cells the last <see cref="CellFromSize"/> took from
    /// them, each once, 0s left out: the caller forgets each owner's cell. Valid
    /// until the next <see cref="CellFromSize"/>.
    /// </summary>
    public ReadOnlySpan<int> Evicted() => _evicted.Span(new ArenaSlice<int>(0, _evictedCount));

    /// <summary>
    /// <paramref name="cell"/> was drawn from: it becomes its class's most
    /// recently touched cell, and its shelf the most recently touched shelf.
    /// Only the first touch after an <see cref="Advance"/> moves anything.
    /// Touching null, a free cell or another packer's cell does nothing.
    /// </summary>
    public void Touch(ShelfCell? cell)
    {
        if (cell is null || cell.Mark == _mark || !InUse(cell)) return;
        CellTouch(cell);
    }

    /// <summary>
    /// <paramref name="cell"/> is no longer wanted by its owner: it is free,
    /// and its class takes a free cell before it makes room or evicts (step 1).
    /// Nothing is reported in <see cref="Evicted"/> for it. Freeing null, a
    /// free cell or another packer's cell does nothing.
    /// </summary>
    public void Free(ShelfCell? cell)
    {
        if (cell is null || !InUse(cell)) return;
        Shelf shelf = cell.Shelf!;
        ref ClassLists lists = ref _classes[shelf.Class];
        if (!HasRoom(shelf)) RoomListAdd(ref lists, shelf);
        Dll.Remove(ref lists.LruFirst, ref lists.LruLast, cell);
        cell.Owner = 0;
        Sll.Push(ref shelf.Free, cell);
    }

    /// <summary>
    /// What was drawn from the cells touched so far is done with: they may be
    /// taken again. Called as a frame begins, and after a flush.
    /// </summary>
    public void Advance() => _mark++;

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
    private ShelfCell CellFromRoom(Shelf shelf, int owner)
    {
        ref ClassLists lists = ref _classes[shelf.Class];
        ShelfCell? cell = Sll.Pop(ref shelf.Free);
        if (cell is null)
        {
            cell = Sll.Pop(ref _freeCells);
            if (cell is null) cell = new ShelfCell { Packer = this };
            cell.Shelf = shelf;
            cell.Width = Sides[(shelf.Class - 1) / SideCount];
            cell.Height = Sides[(shelf.Class - 1) % SideCount];
            cell.X = shelf.Fresh * cell.Width;
            cell.Y = shelf.Y;
            cell.ShelfNext = shelf.Cells;
            shelf.Cells = cell;
            shelf.Fresh++;
        }
        if (!HasRoom(shelf)) RoomListRemove(ref lists, shelf);
        cell.Owner = owner;
        cell.Mark = _mark;
        Dll.PushBack(ref lists.LruFirst, ref lists.LruLast, cell);
        ShelfTouch(shelf);
        return cell;
    }

    // The shortest free room at least height tall, or null.
    private Shelf? RoomForHeight(int height)
    {
        Shelf? best = null;
        for (Shelf? room = _roomFirst; room is not null; room = room.Next)
            if (room.Height >= height && (best is null || room.Height < best.Height)) best = room;
        return best;
    }

    // Room becomes a shelf of the class, as tall as its cells; what is left
    // below stays room.
    private Shelf ShelfFromRoom(Shelf room, int cls)
    {
        Dll.Remove(ref _roomFirst, ref _roomLast, room);
        int cellWidth = Sides[(cls - 1) / SideCount], cellHeight = Sides[(cls - 1) % SideCount];
        if (room.Height > cellHeight)
        {
            Shelf? below = Sll.Pop(ref _freeShelves);
            if (below is null) below = new Shelf();
            below.Y = room.Y + cellHeight;
            below.Height = room.Height - cellHeight;
            below.Above = room;
            below.Below = room.Below;
            if (room.Below is not null) room.Below.Above = below;
            room.Below = below;
            room.Height = cellHeight;
            Dll.PushBack(ref _roomFirst, ref _roomLast, below);
        }
        room.Class = cls;
        room.Columns = _pageWidth / cellWidth;
        room.Mark = _mark;
        Dll.PushBack(ref _shelvesFirst, ref _shelvesLast, room);
        RoomListAdd(ref _classes[cls], room);
        return room;
    }

    // Empties a shelf: its cells are evicted and their nodes freed, and it
    // becomes room, joined with the room above and below it. Returns the room.
    private Shelf RoomFromShelf(Shelf shelf)
    {
        ref ClassLists lists = ref _classes[shelf.Class];
        ShelfCell? cell = shelf.Cells;
        while (cell is not null)
        {
            ShelfCell? next = cell.ShelfNext;
            if (InUse(cell))
            {
                EvictedPush(cell.Owner);
                Dll.Remove(ref lists.LruFirst, ref lists.LruLast, cell);
            }
            // Out of use: a reference the evicted owner still holds does nothing.
            cell.Shelf = null;
            cell.ShelfNext = null;
            cell.Owner = 0;
            Sll.Push(ref _freeCells, cell);
            cell = next;
        }
        if (HasRoom(shelf)) RoomListRemove(ref lists, shelf);
        Dll.Remove(ref _shelvesFirst, ref _shelvesLast, shelf);
        shelf.Class = 0;
        shelf.Columns = shelf.Fresh = 0;
        shelf.Free = shelf.Cells = null;

        // ---- joined with the room beside it ----------------------------------
        Shelf room = shelf;
        Shelf? above = shelf.Above;
        if (above is not null && above.Class == 0)
        {
            Dll.Remove(ref _roomFirst, ref _roomLast, above);
            room = ShelfJoin(above, shelf);
        }
        Shelf? below = room.Below;
        if (below is not null && below.Class == 0)
        {
            Dll.Remove(ref _roomFirst, ref _roomLast, below);
            room = ShelfJoin(room, below);
        }
        Dll.PushBack(ref _roomFirst, ref _roomLast, room);
        return room;
    }

    // Two pieces of room, upper right above lower, become upper; lower's node
    // is cleared and freed.
    private Shelf ShelfJoin(Shelf upper, Shelf lower)
    {
        upper.Height += lower.Height;
        upper.Below = lower.Below;
        if (lower.Below is not null) lower.Below.Above = upper;
        lower.Above = lower.Below = null;
        lower.Y = lower.Height = 0;
        lower.Mark = 0;
        Sll.Push(ref _freeShelves, lower);
        return upper;
    }

    // Moves a cell in use, not touched at this mark, to the end of its
    // class's list, and its shelf to the end of the shelves'.
    private void CellTouch(ShelfCell cell)
    {
        Shelf shelf = cell.Shelf!;
        ref ClassLists lists = ref _classes[shelf.Class];
        if (lists.LruLast != cell)
        {
            Dll.Remove(ref lists.LruFirst, ref lists.LruLast, cell);
            Dll.PushBack(ref lists.LruFirst, ref lists.LruLast, cell);
        }
        cell.Mark = _mark;
        ShelfTouch(shelf);
    }

    private void ShelfTouch(Shelf shelf)
    {
        if (shelf.Mark == _mark) return;
        if (_shelvesLast != shelf)
        {
            Dll.Remove(ref _shelvesFirst, ref _shelvesLast, shelf);
            Dll.PushBack(ref _shelvesFirst, ref _shelvesLast, shelf);
        }
        shelf.Mark = _mark;
    }

    // ---- Nodes and lists -------------------------------------------------

    // In use: this packer's, on a shelf, and on its class's list. A free cell
    // is on its shelf's free stack and an unused node on the free cells, both
    // by Next alone, so neither has a Prev nor is first of a class's list; an
    // unused node has no shelf.
    private bool InUse(ShelfCell cell)
        => cell.Packer == this && cell.Shelf is not null
           && (cell.Prev is not null || _classes[cell.Shelf.Class].LruFirst == cell);

    private static bool HasRoom(Shelf shelf) => shelf.Free is not null || shelf.Fresh < shelf.Columns;

    private void EvictedPush(int owner)
    {
        if (owner == 0) return;
        _evicted.Push<int>(1)[0] = owner;
        _evictedCount++;
    }

    // The class's shelves with room are linked by RoomNext and RoomPrev, a
    // second pair of links beside Next and Prev, so the list is kept here.
    private static void RoomListAdd(ref ClassLists lists, Shelf shelf)
    {
        shelf.RoomNext = null;
        shelf.RoomPrev = lists.WithRoomLast;
        if (lists.WithRoomLast is not null) lists.WithRoomLast.RoomNext = shelf;
        else lists.WithRoomFirst = shelf;
        lists.WithRoomLast = shelf;
    }

    private static void RoomListRemove(ref ClassLists lists, Shelf shelf)
    {
        if (shelf.RoomPrev is not null) shelf.RoomPrev.RoomNext = shelf.RoomNext;
        else lists.WithRoomFirst = shelf.RoomNext;
        if (shelf.RoomNext is not null) shelf.RoomNext.RoomPrev = shelf.RoomPrev;
        else lists.WithRoomLast = shelf.RoomPrev;
        shelf.RoomNext = shelf.RoomPrev = null;
    }
}

/// <summary>
/// A cell of a <see cref="ShelfPacker"/>, a node of the packer's handed to the
/// caller by reference: its top-left on the page, its size (its class's, at
/// least the size asked for) and its owner, the caller's index. The packer
/// writes every field; the caller reads them, keeps the reference while it
/// holds the cell, and gives it back to <see cref="ShelfPacker.Touch"/> and
/// <see cref="ShelfPacker.Free"/>. Once the cell is freed, or its owner is
/// reported in <see cref="ShelfPacker.Evicted"/>, the caller drops the
/// reference: the node is reused for another owner.
/// </summary>
public sealed class ShelfCell : IDllClassNode<ShelfCell>
{
    /// <summary>Its top-left on the page, px.</summary>
    public int X, Y;

    /// <summary>Its size, px: its class's.</summary>
    public int Width, Height;

    /// <summary>The caller's index given to <see cref="ShelfPacker.CellFromSize"/>; 0 while free.</summary>
    public int Owner;

    /// <summary>The packer's link: in use, its class's list by last touch; free, its shelf's free stack; unused, the packer's free nodes.</summary>
    public ShelfCell? Next { get; set; }

    /// <summary>The packer's link: in use, its class's list by last touch.</summary>
    public ShelfCell? Prev { get; set; }

    internal ShelfPacker? Packer;           // the packer that made it; never changes
    internal ShelfPacker.Shelf? Shelf;      // the shelf it is on; null on an unused node
    internal ShelfCell? ShelfNext;          // the cells made on its shelf, from the first made until the shelf is emptied
    internal ulong Mark;                    // the mark it was last touched at

    internal ShelfCell() { }
}

using Bibui.Stdlib;

namespace Bibui.Core.TextEdit;

public ref struct TextOp
{
    public System.ValueTuple<int, int> Range = (0, 0);  // The chars [start, end) the op replaces
    public ReadOnlySpan<char> ReplaceString = default;
    public ReadOnlySpan<char> CopyString = default;
    public int NewCursor = 0;  // Cursor after applying op, in chars
    public int NewMark = 0;  // Mark after op, in chars

    public static int MaxCharsPerCodePoint = 2; // a surrogate pair

    public TextOp() { }

    /// <summary>
    /// What <paramref name="ev"/> does to <paramref name="str"/> with its
    /// caret and selection at <paramref name="state"/>. A
    /// <see cref="BibUiEventKind.Submit"/> ends the line: it puts a \n at the
    /// cursor and lets go of the selection; the selected text stays. A text
    /// that has one line does not pass it Submit.
    ///
    /// <para>A move by one character crosses one cluster as the text layer sets
    /// <paramref name="str"/> in <paramref name="font"/> (TextLayer.ScanCluster):
    /// 👍🏽, 🇩🇰, e and an accent; by a word or to a line's end, TextLayer.ScanWord
    /// and ScanLine.</para>
    ///
    /// <para><paramref name="buf"/> holds a typed code point, encoded: at least
    /// <see cref="MaxCharsPerCodePoint"/> chars.</para>
    ///
    /// <para>An <see cref="BibUiEventKind.Undo"/> or
    /// <see cref="BibUiEventKind.Redo"/> with nothing in
    /// <paramref name="state"/>'s history to undo or redo changes nothing: no
    /// range, no text, the caret and mark where they are.</para>
    ///
    /// <para>It keeps <paramref name="state"/>'s history: an edit records its
    /// inverse, and an undo or a redo moves a step between the stacks. So
    /// the op it returns is expected to be applied, to the same text, before
    /// the next call.</para>
    /// </summary>
    public static TextOp FromStateAndEvent(Fonts fonts,
                                           in Font font,
                                           BibuiStr str,
                                           TextEditState state,
                                           BibUiEvent ev,
                                           Span<char> buf)
    {
        TextOp op = new();
        op.NewMark = state.Mark;

        // Undo — not an edit: the op is the newest step on the undo stacks,
        // and the step goes on the newest block's redo stack as that op's
        // inverse. With nothing to undo, nothing changes. First: Ctrl+Shift+Z
        // carries the shift's KeepMark, which is not a move.
        if (ev.Kind == BibUiEventKind.Undo)
        {
            op.NewCursor = state.Cursor;
            UndoBlock? from = state.UndoBlocks;
            while (from is not null && from.UndoStack is null) from = from.Next;
            if (from is null) return op;
            if (from.UndoStack!.Start + from.UndoStack.Length > str.Length)
            {
                // The text changed outside the history: none of it holds.
                TextEditState.ClearUndo(state);
                return op;
            }
            UndoRecord step = Sll.Pop(ref from.UndoStack)!;
            TextOp undo = FromUndoRecord(step, from.Arena);
            // The same record, fresh, becomes the op's inverse: it puts back
            // the caret its edit left. NOTE(k): the op's text is a slice of
            // the record's text, so the record keeps its slice for the inverse
            // only when it held no text; otherwise the inverse would write
            // over the op's text before it is applied.
            if (step.TextLength > 0) (step.Text, step.Block) = (default, null);
            (step.Cursor, step.Mark) = (step.AfterCursor, step.AfterMark);
            (step.Start, step.Length, step.Kind) = (0, 0, UndoKind.None);
            (step.TextStart, step.TextLength) = (0, 0);
            UndoBlock to = TextUndo.UpdateUndoRecord(state, step, undo, str);
            Sll.Push(ref to.RedoStack, step);
            return undo;
        }

        // Redo — the same, with the stacks swapped.
        if (ev.Kind == BibUiEventKind.Redo)
        {
            op.NewCursor = state.Cursor;
            UndoBlock? from = state.UndoBlocks;
            while (from is not null && from.RedoStack is null) from = from.Next;
            if (from is null) return op;
            if (from.RedoStack!.Start + from.RedoStack.Length > str.Length)
            {
                TextEditState.ClearUndo(state);
                return op;
            }
            UndoRecord step = Sll.Pop(ref from.RedoStack)!;
            TextOp redo = FromUndoRecord(step, from.Arena);
            // As for undo: the same record, fresh, is the op's inverse.
            if (step.TextLength > 0) (step.Text, step.Block) = (default, null);
            (step.Cursor, step.Mark) = (step.AfterCursor, step.AfterMark);
            (step.Start, step.Length, step.Kind) = (0, 0, UndoKind.None);
            (step.TextStart, step.TextLength) = (0, 0);
            UndoBlock to = TextUndo.UpdateUndoRecord(state, step, redo, str);
            Sll.Push(ref to.UndoStack, step);
            return redo;
        }

        // A move between lines: only a text with lines can say where that goes,
        // so here it changes nothing — not even the selection.
        if (ev.DeltaY != 0)
        {
            op.NewCursor = state.Cursor;
            return op;
        }

        // A move by a character or a word goes by the clusters the text is set in.
        var style = TextLayer.StyleFromFont(fonts, font, font.Scale);
        int cursor = state.Cursor;
        int charsDelta =
              ev.Flags.HasFlag(TextActionFlags.WordScan) ? TextLayer.ScanWord(fonts, style, str.Str, cursor, ev.Delta) - cursor
            : ev.Flags.HasFlag(TextActionFlags.LineScan) ? TextLayer.ScanLine(str.Str, cursor, ev.Delta) - cursor
            : TextLayer.ScanCluster(fonts, style, str.Str, cursor, ev.Delta, out _) - cursor;

        // On this type of select we don't move the cursor since this
        // would for delete delete the point also before the cursor
        // and not just the selection
        if (state.Cursor != state.Mark
            && ev.Flags.HasFlag(TextActionFlags.NoNavigationWithSelection))
        {
            charsDelta = 0;
        }

        // Apply the delta
        op.NewCursor = state.Cursor + charsDelta;

        // For selections we would keep mark, but otherwise
        // we set the mark to be the new cursor position.
        if ((ev.Flags & TextActionFlags.KeepMark) == 0)
        {
            op.NewMark = op.NewCursor;
        }

        // select-all — both ends at once, so it is stated rather than scanned.
        if ((ev.Flags & TextActionFlags.SelectAll) != 0)
        {
            op.NewMark = 0;
            op.NewCursor = (int)str.Length;
        }

        // copy — fill CopyString from the original selection. Does not mutate
        // the buffer or cursor/mark. Cursor/mark are preserved because the
        // Copy event sets KeepMark (see BibUiEvent.FromKey). Placed BEFORE Delete so
        // Cut (Copy|Delete) still captures the selection before it's cleared.
        if ((ev.Flags & TextActionFlags.Copy) != 0)
        {
            int min = Math.Min(state.Cursor, state.Mark);
            int max = Math.Max(state.Cursor, state.Mark);
            op.CopyString = str.Str[min..max];
        }

        // delete
        if ((ev.Flags & TextActionFlags.Delete) != 0)
        {
            var min = Math.Min(op.NewCursor, state.Mark);
            var max = Math.Max(op.NewCursor, state.Mark);
            op.Range = (min, max);
            op.NewCursor = min;
            op.NewMark = min;
        }

        // A code point that is no character (half a surrogate pair, past U+10FFFF)
        // inserts nothing: input never throws.
        if (ev.CodePoint != 0 && System.Text.Rune.TryCreate(ev.CodePoint, out var rune))
        {
            int written = rune.EncodeToUtf16(buf);
            op.ReplaceString = buf[..written];

            // Only matters if we replace during a selection
            int min = Math.Min(state.Cursor, state.Mark);
            int max = Math.Max(state.Cursor, state.Mark);
            op.Range = (min, max);
            // After inserting the codepoint, regardlessof whether
            // there was a selection we move the cursor to the end
            // of the written text
            op.NewCursor = min + written;
            op.NewMark = op.NewCursor;
        }

        // paste — splice ev.PasteData over the (optional) selection. Same shape
        // as a CodePoint insert; the clipboard was read at the WM boundary.
        if ((ev.Flags & TextActionFlags.Paste) != 0 && ev.PasteData is { Length: > 0 } pasted)
        {
            int min = Math.Min(state.Cursor, state.Mark);
            int max = Math.Max(state.Cursor, state.Mark);
            op.Range         = (min, max);
            op.ReplaceString = pasted;
            op.NewCursor     = min + pasted.Length;
            op.NewMark       = op.NewCursor;
        }

        // Submit — done with this line: a line break at the cursor, and no
        // selection after it. The selected text is kept: ending a line is not
        // a reason to lose it. Last, so it sets the whole op over the moves
        // above, which an Enter (no delta, no flags) leaves at the caret.
        if (ev.Kind == BibUiEventKind.Submit)
        {
            op.Range         = (state.Cursor, state.Cursor);
            op.ReplaceString = "\n";
            op.NewCursor     = state.Cursor + 1;
            op.NewMark       = op.NewCursor;
        }

        // The history — only an op that changes the text is an edit, and only
        // where the app allows a history. A new edit leaves nothing to redo;
        // its inverse merges into the newest step or starts a new one.
        if (state.UndoMaxBlocks > 0
            && (op.Range.Item1 != op.Range.Item2 || op.ReplaceString.Length > 0))
        {
            for (UndoBlock? b = state.UndoBlocks; b is not null; b = b.Next)
                UndoRecord.FreeStack(ref b.RedoStack);
            UndoRecord step = TextUndo.UndoRecordFromEditState(state, op, str);
            UndoBlock to = TextUndo.UpdateUndoRecord(state, step, op, str);
            Sll.Push(ref to.UndoStack, step);
        }
        return op;
    }

    /// <summary>
    /// The op <paramref name="record"/> stands for, its text read from
    /// <paramref name="arena"/>: what applying it as an undo or a redo does.
    /// </summary>
    public static TextOp FromUndoRecord(UndoRecord record, Arena arena)
    {
        TextOp op = new();
        op.Range = (record.Start, record.Start + record.Length);
        op.ReplaceString = arena.Span(record.Text)
            .Slice(record.TextStart, record.TextLength);
        op.NewCursor = record.Cursor;
        op.NewMark = record.Mark;
        return op;
    }
}

public enum TextActionFlags : UInt32
{
    KeepMark = 1 << 0, // Advance cursor but keep mark (shift modifier)
    Delete   = 1 << 1,
    Copy     = 1 << 2,
    Paste    = 1 << 3,
    NoNavigationWithSelection = 1 << 4,
    WordScan = 1 << 5,
    LineScan = 1 << 6,

    // Selects everything. The only action whose result does not depend on where
    // the caret is, which is why it cannot be said with a delta.
    SelectAll = 1 << 7,

    // With DeltaY: a page of lines rather than one, as many as the field shows
    // less one. Page Up and Page Down.
    PageScan = 1 << 8,
}



/// <summary>
/// Where the caret and the other end of the selection are in a text, and the
/// text's undo history when the app allows one.
///
/// <para>Every offset in text editing — Cursor and Mark here, and
/// TextOp's Range, NewCursor and NewMark — counts UTF-16 code units: chars,
/// the index into a string or a Span&lt;char&gt;. Not code points (👨 is one
/// code point but two chars), and not what reads as one character (🧑‍🚀 is
/// one cluster but three code points and five chars). A cursor always sits
/// on a cluster boundary, as the text layer sets the text
/// (TextLayer.ScanCluster).</para>
///
/// <para><see cref="ZeroEditState"/>, as <c>new TextEditState()</c>, keeps no
/// history: undo and redo change nothing. The app allows one with two
/// numbers, <see cref="UndoMaxBlocks"/> and <see cref="UndoBlockSize"/>; the
/// edits make and free the blocks the history lives in.</para>
///
/// <para>A history lasts one editing session: a field clears it when it does
/// not have focus. The app clears it with <see cref="ClearUndo"/> when it
/// commits or replaces the text itself, so no record's offsets outlive the
/// text they were made in, and when it drops an edit state that has focus,
/// so its blocks are released.</para>
/// </summary>
public sealed class TextEditState
{
    public int Cursor = 0;  // In chars, on a cluster boundary
    public int Mark = 0;    // In chars, on a cluster boundary

    // ── Undo: what the app allows ────────────────────────────────────────────
    // The app's to set. 0 blocks, the zero value, is no history. The history
    // holds at most UndoMaxBlocks blocks; past that, the oldest block goes,
    // with the oldest steps on it.

    public int UndoMaxBlocks;  // Blocks the history may hold: 16 of 64 KB is 1 MB
    public int UndoBlockSize;  // In bytes: the arena of one block

    // ── Undo: the history ────────────────────────────────────────────────────
    // bibui's: the edits make the blocks, free them, and move records between
    // their stacks. A stack of blocks, newest first; the newest is the one
    // text is written to. Null: no history yet. ClearUndo releases them all.
    public UndoBlock? UndoBlocks;

    // bibui's: blocks evicted from the history and not yet released.
    // NOTE(k): an undo's op reads its text from the block its step was on,
    // and writing the step's inverse may evict that block. So an evicted
    // block is released only by ReleaseUndo, which a field calls once it
    // has applied its ops, and by ClearUndo.
    public UndoBlock? UndoReleased;

    /// <summary>
    /// An edit state at the start of the text that keeps no history: the
    /// same as <c>new TextEditState()</c>.
    /// </summary>
    public static TextEditState ZeroEditState() => new();

    /// <summary>
    /// Empties <paramref name="edit"/>'s history: its blocks are released and
    /// their records go back on <see cref="UndoRecord.Free"/>. What the app
    /// allows stays, so the next edit starts a new history. A field calls it
    /// when it has no focus; the app calls it when it commits the text or
    /// changes it itself.
    /// </summary>
    public static void ClearUndo(TextEditState edit)
    {
        while (Sll.Pop(ref edit.UndoBlocks) is { } block)
        {
            UndoRecord.FreeStack(ref block.UndoStack);
            UndoRecord.FreeStack(ref block.RedoStack);
            block.Arena.Release();
        }
        ReleaseUndo(edit);
    }

    /// <summary>
    /// Releases the blocks the history evicted (<see cref="UndoReleased"/>).
    /// Call it once the ops <see cref="TextOp.FromStateAndEvent"/> returned
    /// are applied: an undo's op may read its text from one.
    /// </summary>
    public static void ReleaseUndo(TextEditState edit)
    {
        while (Sll.Pop(ref edit.UndoReleased) is { } block) block.Arena.Release();
    }
}

/// <summary>
/// One block of undo history: an arena, and the records last written while it
/// was the newest block, on two stacks. Every record on its stacks that holds
/// text holds it on this arena.
///
/// <para>NOTE(k): a record goes on the newest block whenever it is written (a
/// new edit, a merge, an undo or a redo), and its text is written there. So
/// each stack, read across the blocks from newest to oldest, is in the order
/// its records were written, and the oldest block holds the oldest steps of
/// both: dropping it with its stacks drops the bottom of the history and
/// nothing above it.</para>
/// </summary>
public sealed class UndoBlock : ISllClassNode<UndoBlock>
{
    public UndoBlock? Next { get; set; }  // The next older block

    // UndoBlockSize bytes, or one edit's text when that is larger.
    public Arena Arena;

    // Newest first: the steps undo and redo take, after those on newer blocks.
    public UndoRecord? UndoStack;
    public UndoRecord? RedoStack;
}

/// <summary>
/// One step of undo history, as a stored <see cref="TextOp"/>: replace
/// <see cref="Length"/> chars from <see cref="Start"/> with its text, and put
/// the caret and mark back at <see cref="Cursor"/> and <see cref="Mark"/>.
/// One text per record, only what goes in: undoing typing stores none,
/// undoing a deletion stores what was deleted.
///
/// <para>The zero value holds no op: no range and no text.</para>
///
/// <para>Records are made per step, not per frame (typed characters merge into
/// one), and reused through <see cref="Free"/>: one is taken with
/// <c>Sll.Pop(ref UndoRecord.Free)</c> (and <see cref="FreeCount"/> counted
/// down), or else <c>new</c>. A record dropped goes back on the free list, at
/// the zero value, while it holds fewer than <see cref="FreeMax"/>, and
/// otherwise is left to the GC.</para>
/// </summary>
public sealed class UndoRecord : ISllClassNode<UndoRecord>
{
    public const int FreeMax = 512;  // The most nodes Free keeps

    // NOTE(k): per thread, so tests running in parallel on runtimes of their
    // own never share a node. FreeCount is how many nodes are on Free.
    [ThreadStatic] public static UndoRecord? Free;
    [ThreadStatic] public static int FreeCount;

    // The next older record on a block's stack, or the next node on Free.
    public UndoRecord? Next { get; set; }

    public int Start;   // In chars: where the range it replaces starts
    public int Length;  // In chars: how much it replaces
    public int Cursor;  // In chars: the caret to restore
    public int Mark;    // In chars: the mark to restore

    // Its text, on its block's arena: [TextStart, TextStart + TextLength) of
    // Text. Room on both sides, so a run of Backspace puts text before and a
    // run of Delete after without a copy until the room runs out.
    public ArenaSlice<char> Text;
    public int TextStart;
    public int TextLength;
    public UndoBlock? Block;  // The block whose arena Text is on; null with no slice

    // Where its edit left the caret and mark: what its inverse puts back,
    // and where the next edit must start to merge into it.
    public int AfterCursor;
    public int AfterMark;

    // What edit made it: the next edit merges into it only if it is the same kind.
    public UndoKind Kind;

    /// <summary>
    /// The records of <paramref name="stack"/> back on <see cref="Free"/>, at
    /// the zero value, while it has room, the rest to the GC; the stack left empty.
    /// </summary>
    public static void FreeStack(ref UndoRecord? stack)
    {
        while (FreeCount < FreeMax && Sll.Pop(ref stack) is { } record)
        {
            record.Next = null;
            (record.Start, record.Length, record.Cursor, record.Mark) = (0, 0, 0, 0);
            (record.Text, record.TextStart, record.TextLength) = (default, 0, 0);
            record.Block = null;
            (record.AfterCursor, record.AfterMark, record.Kind) = (0, 0, UndoKind.None);
            Sll.Push(ref Free, record);
            FreeCount++;
        }
        stack = null;
    }
}

/// <summary>
/// The kind of edit an <see cref="UndoRecord"/> undoes; edits of one kind in
/// a row merge into one step.
/// </summary>
public enum UndoKind
{
    None,       // The zero value: an undo's or a redo's inverse; never merges
    Insert,     // One code point typed with no selection; runs merge
    Backspace,  // Text removed before the caret, with no selection; runs merge
    Delete,     // Text removed after the caret, with no selection; runs merge
    Replace,    // Anything else: a selection replaced, a paste, a cut; never merges
}

/// <summary>
/// The undo history's operations on a <see cref="TextEditState"/>: the block
/// text goes on, the record an edit goes into, and putting an op's inverse
/// into a record. <see cref="TextOp.FromStateAndEvent"/> joins them, with
/// <see cref="TextOp.FromUndoRecord"/>, into recording, undo and redo.
/// </summary>
public static class TextUndo
{
    /// <summary>
    /// The newest block, when it has room for <paramref name="chars"/> more
    /// chars; else a new block, of <see cref="TextEditState.UndoBlockSize"/>
    /// bytes or those chars if more, made the newest.
    ///
    /// <para>A new block is the one place the history grows, so it is where
    /// it is evicted: older blocks with both stacks empty go, and past
    /// <see cref="TextEditState.UndoMaxBlocks"/>, the oldest, with their
    /// records. They wait on <see cref="TextEditState.UndoReleased"/>.</para>
    /// </summary>
    public static UndoBlock UndoBlockFor(TextEditState state, int chars)
    {
        nuint bytes = (nuint)chars * sizeof(char);
        UndoBlock? newest = state.UndoBlocks;
        // + 1 char: the push may pad to align.
        if (newest is not null
            && newest.Arena.Pos + bytes + sizeof(char) <= newest.Arena.Capacity)
            return newest;

        UndoBlock block = new();
        nuint size = Math.Max((nuint)state.UndoBlockSize, bytes + sizeof(char));
        block.Arena = Arena.Create(size);
        Sll.Push(ref state.UndoBlocks, block);

        // ── Eviction: newest to oldest, keep what fits under the cap ─────────
        int kept = 1;
        UndoBlock prev = block;
        for (UndoBlock? b = block.Next; b is not null; b = prev.Next)
        {
            bool empty = b.UndoStack is null && b.RedoStack is null;
            if (!empty && kept < state.UndoMaxBlocks)
            {
                kept++;
                prev = b;
                continue;
            }
            prev.Next = b.Next;
            UndoRecord.FreeStack(ref b.UndoStack);
            UndoRecord.FreeStack(ref b.RedoStack);
            Sll.Push(ref state.UndoReleased, b);
        }
        return block;
    }

    /// <summary>
    /// The record <paramref name="op"/>, an edit about to be applied to
    /// <paramref name="text"/> with <paramref name="state"/>'s caret and
    /// selection, goes into: the newest step on the undo stacks, popped, or
    /// a fresh record (off <see cref="UndoRecord.Free"/>, or else new) when
    /// any rule fires:
    /// <list type="number">
    /// <item>it is a different kind of edit (<see cref="UndoKind"/>);</item>
    /// <item>it does not start where the step left the caret and mark: a
    /// click, an arrow, any move in between;</item>
    /// <item>it is a step of its own: a paste, a cut, a selection deleted or
    /// replaced, more than one code point put in;</item>
    /// <item>it types a non-space after a space, or a line break.</item>
    /// </list>
    /// Never null; the caller pushes it once
    /// <see cref="UpdateUndoRecord"/> has filled it.
    /// </summary>
    public static UndoRecord UndoRecordFromEditState(TextEditState state, in TextOp op,
                                                     BibuiStr text)
    {
        int from = op.Range.Item1, to = op.Range.Item2;
        ReadOnlySpan<char> put = op.ReplaceString;

        // ── What kind of edit ────────────────────────────────────────────────
        bool selection = state.Cursor != state.Mark;
        bool oneCodePoint = put.Length == 1
            || (put.Length == 2 && char.IsSurrogatePair(put[0], put[1]));
        UndoKind kind =
              selection                           ? UndoKind.Replace
            : from == to && oneCodePoint          ? UndoKind.Insert
            : put.IsEmpty && to == state.Cursor   ? UndoKind.Backspace
            : put.IsEmpty && from == state.Cursor ? UndoKind.Delete
            : UndoKind.Replace;

        // ── The newest step, unless a rule starts a fresh record ─────────────
        UndoBlock? on = state.UndoBlocks;
        while (on is not null && on.UndoStack is null) on = on.Next;
        UndoRecord? top = on?.UndoStack;
        bool wordOrLine = kind == UndoKind.Insert
            && (put[0] is '\n' or '\r'
                || (from > 0 && char.IsWhiteSpace(text.Str[from - 1])
                    && !char.IsWhiteSpace(put[0])));
        bool fresh = top is null
            || kind == UndoKind.Replace                     // 3
            || kind != top.Kind                             // 1
            || state.Cursor != top.AfterCursor              // 2
            || state.Mark != top.AfterMark
            || wordOrLine;                                  // 4
        if (!fresh) return Sll.Pop(ref on!.UndoStack)!;

        UndoRecord? record = Sll.Pop(ref UndoRecord.Free);
        if (record is null) record = new UndoRecord();
        else UndoRecord.FreeCount--;
        (record.Kind, record.Cursor, record.Mark) = (kind, state.Cursor, state.Mark);
        return record;
    }

    /// <summary>
    /// Puts the inverse of <paramref name="op"/>, about to be applied to
    /// <paramref name="text"/>, into <paramref name="record"/>, and returns
    /// the block the record now belongs on: the newest, which its text is
    /// written to (<see cref="UndoBlockFor"/>). The caller pushes it there.
    ///
    /// <para>A fresh record (no range and no text) takes the whole inverse,
    /// the removed text read from <paramref name="text"/>. Otherwise by its
    /// kind: typing extends what undo deletes, and Backspace and Delete put
    /// the removed text before or after what undo puts back. The text stays
    /// in its slice when the slice is on the newest block and has room, and
    /// else moves to a new slice twice the size.</para>
    /// </summary>
    public static UndoBlock UpdateUndoRecord(TextEditState state, UndoRecord record,
                                             in TextOp op, BibuiStr text)
    {
        int from = op.Range.Item1, to = op.Range.Item2;
        bool fresh = record.Length == 0 && record.TextLength == 0;
        bool front = !fresh && record.Kind == UndoKind.Backspace;
        ReadOnlySpan<char> add = !fresh && record.Kind == UndoKind.Insert
            ? default
            : text.Str[from..to];

        // ── Where its text goes: in place, or a new slice on the newest ──────
        bool inPlace = record.Block is not null && record.Block == state.UndoBlocks
            && (front ? record.TextStart >= add.Length
                      : record.TextStart + record.TextLength + add.Length
                        <= record.Text.Count);
        int length = record.TextLength + add.Length;
        int grown = add.IsEmpty || inPlace ? 0 : Math.Max(2 * record.Text.Count, length);
        UndoBlock block = UndoBlockFor(state, grown);
        if (grown > 0)
        {
            ArenaSlice<char> slice = block.Arena.PushSlice<char>(grown);
            int start = front ? grown - record.TextLength : 0;
            // NOTE(k): only a record with text reads its old block, which is
            // on the history or, evicted just now, still unreleased.
            if (record.TextLength > 0)
                record.Block!.Arena.Span(record.Text)
                    .Slice(record.TextStart, record.TextLength)
                    .CopyTo(block.Arena.Span(slice)[start..]);
            (record.Text, record.TextStart, record.Block) = (slice, start, block);
        }

        // ── The inverse ──────────────────────────────────────────────────────
        if (!add.IsEmpty)
        {
            Span<char> chars = block.Arena.Span(record.Text);
            if (front) record.TextStart -= add.Length;
            int at = front ? record.TextStart : record.TextStart + record.TextLength;
            add.CopyTo(chars[at..]);
            record.TextLength = length;
        }
        if (fresh) (record.Start, record.Length) = (from, op.ReplaceString.Length);
        else if (record.Kind == UndoKind.Insert) record.Length += op.ReplaceString.Length;
        else if (record.Kind == UndoKind.Backspace) record.Start = from;
        (record.AfterCursor, record.AfterMark) = (op.NewCursor, op.NewMark);
        return block;
    }
}

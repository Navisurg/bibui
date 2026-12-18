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
    /// <para>It keeps <paramref name="state"/>'s undo history, so the op it
    /// returns must be applied, to the same text, before the next call.</para>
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

        // Undo and redo are not edits: the op is the newest step, and the step
        // goes on the newest block's other stack as the op's inverse. First,
        // since Ctrl+Shift+Z carries the shift's KeepMark, which is not a move.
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
            // NOTE(k): undo's text is a slice of the step's text. The step keeps
            // its slice for the inverse only when it held none; else the inverse
            // would write over undo's text before it is applied.
            if (step.TextLength > 0) (step.Text, step.Block) = (default, null);
            (step.Cursor, step.Mark) = (step.AfterCursor, step.AfterMark);
            (step.Start, step.Length, step.Kind) = (0, 0, UndoKind.None);
            (step.TextStart, step.TextLength) = (0, 0);
            TextUndo.UpdateUndoRecord(state, step, undo, str);
            Sll.Push(ref state.UndoBlocks!.RedoStack, step);
            return undo;
        }

        // Redo: as undo, with the stacks swapped.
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
            if (step.TextLength > 0) (step.Text, step.Block) = (default, null);
            (step.Cursor, step.Mark) = (step.AfterCursor, step.AfterMark);
            (step.Start, step.Length, step.Kind) = (0, 0, UndoKind.None);
            (step.TextStart, step.TextLength) = (0, 0);
            TextUndo.UpdateUndoRecord(state, step, redo, str);
            Sll.Push(ref state.UndoBlocks!.UndoStack, step);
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
        // a reason to lose it. Last: an Enter has no delta and no flags, so the
        // blocks above leave the caret where it is, and this sets the whole op.
        if (ev.Kind == BibUiEventKind.Submit)
        {
            op.Range         = (state.Cursor, state.Cursor);
            op.ReplaceString = "\n";
            op.NewCursor     = state.Cursor + 1;
            op.NewMark       = op.NewCursor;
        }

        // The history: only an op that changes the text is an edit, and a new
        // edit leaves nothing to redo.
        if (state.UndoMaxBlocks > 0
            && (op.Range.Item1 != op.Range.Item2 || op.ReplaceString.Length > 0))
        {
            for (UndoBlock? b = state.UndoBlocks; b is not null; b = b.Next)
                UndoRecord.FreeStack(ref b.RedoStack);
            UndoRecord step = TextUndo.UndoRecordFromEditState(state, op, str);
            TextUndo.UpdateUndoRecord(state, step, op, str);
            Sll.Push(ref state.UndoBlocks!.UndoStack, step);
        }
        return op;
    }

    /// <summary>
    /// The op <paramref name="record"/> stands for, its text on <paramref name="arena"/>.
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
/// <para>A history lasts one editing session, and is cleared when it ends, so
/// no record's offsets outlive the text they were made in.</para>
/// </summary>
public sealed class TextEditState
{
    public int Cursor = 0;  // In chars, on a cluster boundary
    public int Mark = 0;    // In chars, on a cluster boundary

    public int UndoMaxBlocks;  // The app's: 0, the zero value, is no history
    public int UndoBlockSize;  // The app's: bytes per block

    // bibui's: newest first, and the newest is where text is written.
    public UndoBlock? UndoBlocks;

    // bibui's: evicted blocks. NOTE(k): an undo's op reads its text from the
    // block its step was on, and writing the inverse may evict that block, so
    // evicted blocks are released only once the ops are applied (ReleaseUndo).
    public UndoBlock? UndoReleased;

    /// <summary>The same as <c>new TextEditState()</c>: no history.</summary>
    public static TextEditState ZeroEditState() => new();

    /// <summary>
    /// Releases the history; what the app allows stays. A field calls it while
    /// it has no focus; the app, when it changes the text itself or drops an
    /// edit state that has focus.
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
    /// Releases evicted blocks. Call it once the ops
    /// <see cref="TextOp.FromStateAndEvent"/> returned are applied.
    /// </summary>
    public static void ReleaseUndo(TextEditState edit)
    {
        while (Sll.Pop(ref edit.UndoReleased) is { } block) block.Arena.Release();
    }
}

/// <summary>
/// One block of undo history: an arena, and the records last written while it
/// was the newest block.
///
/// <para>NOTE(k): a record goes on the newest block whenever it is written, so
/// each stack, read across the blocks newest to oldest, is in the order its
/// records were written. Dropping the oldest block drops the bottom of the
/// history and nothing above it.</para>
/// </summary>
public sealed class UndoBlock : ISllClassNode<UndoBlock>
{
    public UndoBlock? Next { get; set; }  // The next older block

    public Arena Arena;  // UndoBlockSize, or one edit's text when that is larger
    public UndoRecord? UndoStack;
    public UndoRecord? RedoStack;
}

/// <summary>
/// One step of undo history, as a stored <see cref="TextOp"/>: replace
/// <see cref="Length"/> chars from <see cref="Start"/> with its text, and put
/// the caret and mark back at <see cref="Cursor"/> and <see cref="Mark"/>.
/// It stores only what goes in: undoing typing stores no text. The zero value
/// holds no op, so a record with no range and no text is fresh.
/// </summary>
public sealed class UndoRecord : ISllClassNode<UndoRecord>
{
    public const int FreeMax = 512;  // The most nodes Free keeps

    // Per thread, so tests running in parallel on runtimes of their own never
    // share a node.
    [ThreadStatic] public static UndoRecord? Free;
    [ThreadStatic] public static int FreeCount;

    public UndoRecord? Next { get; set; }  // Older on a block's stack, or on Free

    public int Start;   // In chars: where the range it replaces starts
    public int Length;  // In chars: how much it replaces
    public int Cursor;  // In chars: the caret to restore
    public int Mark;    // In chars: the mark to restore

    // Room on both sides of [TextStart, TextStart + TextLength), so runs of
    // Backspace and Delete grow it in place.
    public ArenaSlice<char> Text;
    public int TextStart;
    public int TextLength;
    public UndoBlock? Block;  // The block Text is on

    // Where its edit left the caret: what its inverse puts back, and where the
    // next edit must start to merge.
    public int AfterCursor;
    public int AfterMark;

    public UndoKind Kind;

    /// <summary>
    /// The stack's records back on <see cref="Free"/> at the zero value, while it has room.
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
/// The undo history's operations; <see cref="TextOp.FromStateAndEvent"/> joins them.
/// </summary>
public static class TextUndo
{
    /// <summary>
    /// The newest block, when it has room for <paramref name="chars"/>; else a
    /// new one. A new block is the one place the history grows, so it is where
    /// it is evicted: empty blocks go, and past the cap the oldest.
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
    /// The record the edit <paramref name="op"/> goes into: the newest undo
    /// step, popped, or a fresh record when any rule fires:
    /// <list type="number">
    /// <item>it is a different kind of edit (<see cref="UndoKind"/>);</item>
    /// <item>it does not start where the step left the caret and mark: a
    /// click, an arrow, any move in between;</item>
    /// <item>it is a step of its own: a paste, a cut, a selection deleted or
    /// replaced, more than one code point put in;</item>
    /// <item>it types a non-space after a space, or a line break.</item>
    /// </list>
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
    /// <paramref name="text"/>, into <paramref name="record"/>. Its text is
    /// written to the newest block, so the caller pushes the record there.
    /// </summary>
    public static void UpdateUndoRecord(TextEditState state, UndoRecord record,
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
            // NOTE(k): its old block may be evicted just now, but not released.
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
    }
}

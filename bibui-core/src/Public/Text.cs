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
    /// <para>It also keeps <paramref name="state"/>'s undo history. An op that
    /// changes the text is an edit, and its inverse goes on
    /// <see cref="TextEditState.UndoStack"/>. A
    /// <see cref="BibUiEventKind.Undo"/> or <see cref="BibUiEventKind.Redo"/>
    /// is the newest step of its stack as an op, and that op's inverse goes on
    /// the other stack. So the op it returns is expected to be applied to
    /// <paramref name="str"/> and <paramref name="state"/> before the next
    /// call: an op dropped leaves the history out of step with the text. With
    /// nothing to undo or redo, Undo and Redo change nothing: no range, no
    /// text, the caret and mark where they are. With no undo memory attached
    /// (<see cref="TextEditState.UndoArena"/>), no history is kept.</para>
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

        // Undo — not an edit, so the op is the history's newest step,
        // returned as it is. The step goes to the redo stack as that op's
        // inverse: a step of its own (UndoKind.None never merges) that puts
        // back the caret the step's edit left. With nothing to step through,
        // nothing changes; a step that runs past the text, which changed
        // outside the history, clears the history.
        if (ev.Kind == BibUiEventKind.Undo)
        {
            op.NewCursor = state.Cursor;
            if (state.UndoStack is null) return op;
            if (state.UndoStack.Start + state.UndoStack.Length > str.Length)
            {
                TextEditState.ClearUndo(state);
                return op;
            }
            UndoRecord step = Sll.Pop(ref state.UndoStack)!;
            // NOTE(k): undo's text is the step's old slice of the arena.
            // Nothing writes over it before undo is applied: the inverse's
            // text is pushed after it, and a rewind (ClearUndo) pushes nothing.
            TextOp undo = TextOp.FromUndoRecord(step, state.UndoArena);
            (int afterCursor, int afterMark) = (step.AfterCursor, step.AfterMark);
            Sll.Push(ref state.RedoStack, TextUndo.Reset(step));
            (step.Cursor, step.Mark) = (afterCursor, afterMark);
            TextUndo.UpdateUndoRecord(step, undo, str, state);
            // The next edit is a step of its own, not merged into the one undo now reaches.
            if (state.UndoStack is { } newest) newest.Kind = UndoKind.Replace;
            return undo;
        }
        // Redo: the same with the stacks swapped. The step's inverse on top
        // of the undo stack never merges, so the next edit is its own step.
        if (ev.Kind == BibUiEventKind.Redo)
        {
            op.NewCursor = state.Cursor;
            if (state.RedoStack is null) return op;
            if (state.RedoStack.Start + state.RedoStack.Length > str.Length)
            {
                TextEditState.ClearUndo(state);
                return op;
            }
            UndoRecord step = Sll.Pop(ref state.RedoStack)!;
            // NOTE(k): as for Undo, redo's text is the step's old slice.
            TextOp redo = TextOp.FromUndoRecord(step, state.UndoArena);
            (int afterCursor, int afterMark) = (step.AfterCursor, step.AfterMark);
            Sll.Push(ref state.UndoStack, TextUndo.Reset(step));
            (step.Cursor, step.Mark) = (afterCursor, afterMark);
            TextUndo.UpdateUndoRecord(step, redo, str, state);
            return redo;
        }

        // Submit — done with this line: a line break at the cursor, and no
        // selection after it. The selected text is kept: ending a line is not
        // a reason to lose it.
        if (ev.Kind == BibUiEventKind.Submit)
        {
            op.Range         = (state.Cursor, state.Cursor);
            op.ReplaceString = "\n";
            op.NewCursor     = state.Cursor + 1;
            op.NewMark       = op.NewCursor;
            goto history;   // an edit: past the moves, to the history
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

    // The history — only an op that changes the text is an edit. Its inverse
    // is merged into the newest step or starts a new one; a new edit leaves
    // nothing to redo. NOTE(k): the step goes on the stack before it is
    // filled, so that an arena with no room for it clears it with the rest.
    history:
        if (op.Range.Item1 != op.Range.Item2 || op.ReplaceString.Length > 0)
        {
            UndoRecord step = TextUndo.UndoRecordFromEditState(state, op, str);  // the top, popped, to extend; or a fresh one
            Sll.Push(ref state.UndoStack, step);
            TextUndo.FreeRecords(ref state.RedoStack);
            TextUndo.UpdateUndoRecord(step, op, str, state);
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
        op.ReplaceString = arena.Span(record.Text).Slice(record.TextStart, record.TextLength);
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
/// text's undo history when the app gives it memory for one.
///
/// <para>Every offset in text editing — Cursor and Mark here, and
/// TextOp's Range, NewCursor and NewMark — counts UTF-16 code units: chars,
/// the index into a string or a Span&lt;char&gt;. Not code points (👨 is one
/// code point but two chars), and not what reads as one character (🧑‍🚀 is
/// one cluster but three code points and five chars). A cursor always sits
/// on a cluster boundary, as the text layer sets the text
/// (TextLayer.ScanCluster).</para>
///
/// <para><see cref="ZeroEditState"/>, as <c>new TextEditState()</c>, has no undo
/// memory: undo and redo do nothing, as they do with no history. To
/// give a field undo, the app attaches an arena of its own for the history's
/// text (<c>edit.UndoArena = Arena.Create(capacity)</c>), and releases it when
/// it is done with the edit state.</para>
///
/// <para>A history lasts one editing session: a field clears it when it does
/// not have focus. The app clears it with <see cref="ClearUndo"/> when it
/// commits or replaces the text itself, so no record's offsets outlive the
/// text they were made in.</para>
/// </summary>
public sealed class TextEditState
{
    public int Cursor = 0;  // In chars, on a cluster boundary
    public int Mark = 0;    // In chars, on a cluster boundary

    // ── Undo memory ──────────────────────────────────────────────────────────

    /// <summary>
    /// The arena the undo history's text goes on: the app's, and the history's
    /// alone, since clearing rewinds it to its start. The app creates it,
    /// keeps it as long as the edit state lives, and releases it; bibui never
    /// allocates undo memory and never frees it. The zero arena, and an
    /// attached arena with nothing on it, mean no history: undo and redo
    /// change nothing. Only text goes on it: the records
    /// are nodes (<see cref="UndoRecord"/>) that refer to their text by slice.
    /// </summary>
    public Arena UndoArena;

    /// <summary>
    /// The most records a session's history keeps; past it, the oldest go, so
    /// undo reaches back this many steps. The app's to set.
    /// </summary>
    public int UndoMaxRecords = 512;

    // ── The history: two stacks of records ───────────────────────────────────
    // bibui's, all of it (TextOp.FromStateAndEvent keeps it). Each stack is
    // its top record, the newest, and the records' Next links chain down to
    // older ones (Sll.Push and Sll.Pop). Undo and redo records are the same
    // type. The protocol:
    //   - undo pops UndoStack, returns the record as a TextOp, and pushes the
    //     same record, made that op's inverse, on RedoStack;
    //   - redo pops RedoStack, and the same with the stacks swapped;
    //   - an edit pops the top of UndoStack to merge its inverse into, or takes
    //     a fresh record, pushes it, and empties RedoStack.
    // NOTE(k): the UndoMaxRecords cap needs the oldest record, which a stack
    // does not reach in constant time. So when an edit starts a step on a
    // stack at the cap, the oldest half is cut in one walk down the stack,
    // and the walk's cost is spread over the edits that filled it. Null: an
    // empty stack, and both null is no history, which is also what an
    // attached arena starts as.

    public UndoRecord? UndoStack;  // the step the next undo applies
    public UndoRecord? RedoStack;  // the step the next redo applies

    /// <summary>An edit state at the start of the text with no undo memory: the same as <c>new TextEditState()</c>.</summary>
    public static TextEditState ZeroEditState() => new();

    /// <summary>
    /// Empties <paramref name="edit"/>'s history, both stacks, and keeps its
    /// undo arena attached: the records go back on
    /// <see cref="UndoRecord.Free"/> until it holds <see cref="UndoRecord.FreeMax"/>,
    /// the rest to the GC, and the arena is rewound to its start. A walk of at
    /// most a capped history per stack. A field calls it when it has no focus;
    /// the app calls it when it commits the text or changes it itself.
    /// </summary>
    public static void ClearUndo(TextEditState edit)
    {
        TextUndo.FreeRecords(ref edit.UndoStack);
        TextUndo.FreeRecords(ref edit.RedoStack);
        edit.UndoArena.PopTo(0);
    }
}

/// <summary>
/// One step of undo history, as a stored <see cref="TextOp"/>: replace
/// <see cref="Length"/> chars from <see cref="Start"/> with its text (the
/// <see cref="TextLength"/> chars from <see cref="TextStart"/> in
/// <see cref="Text"/>), and put the caret and mark back at
/// <see cref="Cursor"/> and <see cref="Mark"/>. One text per record, only what
/// goes in: undoing typing stores none, undoing a deletion stores what was
/// deleted. <see cref="TextOp.FromUndoRecord"/> reads it as a TextOp.
///
/// <para>The zero value (<see cref="TextUndo.Reset"/>) holds no op: no range
/// and no text. A record filled by <see cref="TextUndo.UpdateUndoRecord"/>
/// always holds an edit, a range or a text, so a record with neither is
/// fresh.</para>
///
/// <para>Records are made per edit, not per frame (typed characters merge into
/// one), and reused through <see cref="Free"/>: one is taken where it is
/// needed with <c>Sll.Pop(ref UndoRecord.Free)</c> (and <see cref="FreeCount"/>
/// counted down), or else <c>new</c>. A record dropped or cleared goes back on
/// the free list, at the zero value, while it holds fewer than
/// <see cref="FreeMax"/>, and otherwise is left to the GC.</para>
/// </summary>
public sealed class UndoRecord : ISllClassNode<UndoRecord>
{
    /// <summary>
    /// The most nodes <see cref="Free"/> keeps: one session's worth at the
    /// default <see cref="TextEditState.UndoMaxRecords"/>, so a cleared
    /// history is reused whole by the next session, and a thread never holds
    /// more idle nodes than one full history.
    /// </summary>
    public const int FreeMax = 512;

    // NOTE(k): per thread, so tests running in parallel on runtimes of their
    // own never share a node; a node freed on one thread is reused on that one.
    // FreeCount is how many nodes are on Free, never more than FreeMax.
    [ThreadStatic] public static UndoRecord? Free;
    [ThreadStatic] public static int FreeCount;

    // bibui's: the next older record on a history's stack, or the next node on Free.
    public UndoRecord? Next { get; set; }

    public int Start;              // In chars: where the range it replaces starts
    public int Length;             // In chars: how much it replaces
    public int Cursor;             // In chars: the caret to restore; set by whoever makes the record fresh
    public int Mark;               // In chars: the mark to restore; the same

    // On the edit state's UndoArena: room for the text, which takes
    // [TextStart, TextStart + TextLength) of it. Room on both sides, so a run
    // of Delete appends and a run of Backspace prepends without a copy until
    // the room runs out; then the text moves to a slice twice the size.
    public ArenaSlice<char> Text;
    public int TextStart;
    public int TextLength;

    // Where its edit left the caret and mark: what its inverse (the redo of
    // an undo, the undo of a redo) puts back, and where the next edit must
    // start to merge into it.
    public int AfterCursor;
    public int AfterMark;

    // What edit made it: the next edit merges into it only if it is the same
    // kind. None and Replace never merge.
    public UndoKind Kind;
}

/// <summary>The kind of edit an <see cref="UndoRecord"/> undoes; edits of one kind in a row merge into one step.</summary>
public enum UndoKind
{
    None,       // the zero value: an undo's or a redo's inverse; never merges
    Insert,     // one code point typed with no selection; runs merge
    Backspace,  // text removed before the caret, with no selection; runs merge
    Delete,     // text removed after the caret, with no selection; runs merge
    Replace,    // anything else: a selection deleted or replaced, a paste, a cut, or the newest record after an undo; never merges
}

/// <summary>
/// The undo history of a <see cref="TextEditState"/>: which record an edit
/// goes into, and putting an op's inverse into a record.
/// <see cref="TextOp.FromStateAndEvent"/> joins them, with
/// <see cref="TextOp.FromUndoRecord"/>, into recording, undo and redo. Its
/// memory is the edit state's <see cref="TextEditState.UndoArena"/>, which
/// only grows within a session; text a dropped record held stays on it until
/// the session ends and <see cref="TextEditState.ClearUndo"/> rewinds it.
/// </summary>
public static class TextUndo
{
    /// <summary>
    /// The record <paramref name="op"/>, an edit about to be applied to
    /// <paramref name="text"/> with <paramref name="state"/>'s caret and
    /// selection, goes into: the top of the undo stack, popped, or a fresh
    /// record (from <see cref="UndoRecord.Free"/>, or else new) when any rule
    /// fires:
    /// <list type="number">
    /// <item>it is a different kind of edit (<see cref="UndoKind"/>);</item>
    /// <item>it does not start where the top left the caret, with no
    /// selection: a click, an arrow, any move in between;</item>
    /// <item>it is a step of its own: a paste, a cut, a selection deleted or
    /// replaced, more than one code point put in;</item>
    /// <item>it types a non-space after a space, or a line break.</item>
    /// </list>
    /// <para>Never null, and the caller always pushes it. A fresh record holds
    /// no op, only its kind and the caret to restore, and is filled by
    /// <see cref="UpdateUndoRecord"/>. Where the stack grows, so is the cap: a
    /// fresh record on a stack at <see cref="TextEditState.UndoMaxRecords"/>
    /// cuts the stack's oldest half first.</para>
    /// </summary>
    public static UndoRecord UndoRecordFromEditState(TextEditState state, in TextOp op, BibuiStr text)
    {
        int from = op.Range.Item1, to = op.Range.Item2;
        ReadOnlySpan<char> put = op.ReplaceString;
        UndoRecord? top = state.UndoStack;

        // ── What kind of edit ────────────────────────────────────────────────
        bool selection = state.Cursor != state.Mark;
        bool oneCodePoint = put.Length == 1 || (put.Length == 2 && char.IsSurrogatePair(put[0], put[1]));
        UndoKind kind =
              selection                              ? UndoKind.Replace
            : from == to && oneCodePoint             ? UndoKind.Insert
            : put.IsEmpty && to == state.Cursor      ? UndoKind.Backspace
            : put.IsEmpty && from == state.Cursor    ? UndoKind.Delete
            : UndoKind.Replace;

        // ── The top, unless a rule starts a fresh record ─────────────────────
        bool fresh = top is null
            || kind == UndoKind.Replace                                            // 3: a step of its own
            || kind != top.Kind                                                    // 1: another kind of edit
            || state.Cursor != top.AfterCursor || state.Mark != top.AfterMark      // 2: not where it left the caret
            || (kind == UndoKind.Insert && WordOrLineStarts(text.Str, from, put)); // 4: a new word or line
        if (!fresh) return Sll.Pop(ref state.UndoStack)!;

        // ── The cap: a stack at it loses its oldest half, in one walk ────────
        int max = state.UndoMaxRecords, keep = max / 2, count = 0;
        UndoRecord? kept = null;   // the oldest record kept
        for (UndoRecord? r = top; r is not null && count < max; r = r.Next)
            if (++count == keep) kept = r;
        if (count >= max)
        {
            if (kept is null) FreeRecords(ref state.UndoStack);
            else
            {
                UndoRecord? cut = kept.Next;
                kept.Next = null;
                FreeRecords(ref cut);
            }
        }

        // ── A fresh record, at the zero value off the free list, or else new ─
        UndoRecord? record = Sll.Pop(ref UndoRecord.Free);
        if (record is null) record = new UndoRecord();
        else UndoRecord.FreeCount--;
        (record.Kind, record.Cursor, record.Mark) = (kind, state.Cursor, state.Mark);
        return record;
    }

    /// <summary>
    /// Puts the inverse of <paramref name="op"/>, about to be applied to
    /// <paramref name="text"/>, into <paramref name="record"/>, its text on
    /// <paramref name="state"/>'s <see cref="TextEditState.UndoArena"/>. A
    /// fresh record (no range and no text) takes the whole inverse, the
    /// removed text read from <paramref name="text"/>; otherwise by its kind,
    /// typing extends what undo deletes, and Backspace and Delete put the
    /// removed text before or after what undo puts back.
    /// <para>When the arena has no room for it, or none at all (no arena
    /// attached), the history is cleared: <paramref name="record"/> is on a
    /// stack already, and goes with the rest.</para>
    /// </summary>
    public static void UpdateUndoRecord(UndoRecord record, in TextOp op, BibuiStr text, TextEditState state)
    {
        Arena arena = state.UndoArena;
        int from = op.Range.Item1, to = op.Range.Item2;
        ReadOnlySpan<char> removed = text.Str[from..to];
        bool room;
        if (record.Length == 0 && record.TextLength == 0)
        {
            room = TextIntoRecord(arena, record, removed, front: false);
            record.Start = from;
            record.Length = op.ReplaceString.Length;
        }
        else if (record.Kind == UndoKind.Insert)
        {
            room = true;
            record.Length += op.ReplaceString.Length;
        }
        else if (record.Kind == UndoKind.Backspace)
        {
            room = TextIntoRecord(arena, record, removed, front: true);
            record.Start = from;
        }
        else room = TextIntoRecord(arena, record, removed, front: false);
        (record.AfterCursor, record.AfterMark) = (op.NewCursor, op.NewMark);
        if (!room) TextEditState.ClearUndo(state);
    }

    /// <summary>
    /// <paramref name="record"/> back at the zero value: no op, no text, no
    /// kind; its link is the list's and is left as it is. Returns it.
    /// </summary>
    public static UndoRecord Reset(UndoRecord record)
    {
        (record.Start, record.Length, record.Cursor, record.Mark) = (0, 0, 0, 0);
        (record.Text, record.TextStart, record.TextLength) = (default, 0, 0);
        (record.AfterCursor, record.AfterMark, record.Kind) = (0, 0, UndoKind.None);
        return record;
    }

    // Rule 4: a line break, or a non-space typed after a space or a line break.
    private static bool WordOrLineStarts(ReadOnlySpan<char> text, int at, ReadOnlySpan<char> put)
        => put[0] is '\n' or '\r'
        || (at > 0 && char.IsWhiteSpace(text[at - 1]) && !char.IsWhiteSpace(put[0]));

    // The records of a stack back on the free list, at the zero value, while
    // it has room, the rest to the GC; the stack left empty. A freed record
    // lets go of its text, which stays on the arena until the session's rewind.
    internal static void FreeRecords(ref UndoRecord? stack)
    {
        while (UndoRecord.FreeCount < UndoRecord.FreeMax && Sll.Pop(ref stack) is { } record)
        {
            Sll.Push(ref UndoRecord.Free, Reset(record));
            UndoRecord.FreeCount++;
        }
        stack = null;
    }

    // Puts `add` into the record's text, before it or after it, moving the
    // text to a slice twice the size when its room runs out. False, with the
    // record's text unchanged, when the arena has no room for that; with
    // nothing to add, false only for an arena with no room at all (none
    // attached), which keeps no history.
    private static bool TextIntoRecord(Arena arena, UndoRecord record, ReadOnlySpan<char> add, bool front)
    {
        if (add.IsEmpty) return Fits(arena, 0);
        int room = record.Text.Count;
        bool fits = front ? record.TextStart >= add.Length
                          : record.TextStart + record.TextLength + add.Length <= room;
        if (!fits)
        {
            int length = record.TextLength + add.Length;
            int grown = Math.Max(Math.Max(2 * room, length), 16);
            if (!Fits(arena, grown)) grown = length;
            if (!Fits(arena, grown)) return false;
            ArenaSlice<char> slice = arena.PushSlice<char>(grown);
            int start = front ? grown - record.TextLength : 0;
            arena.Span(record.Text).Slice(record.TextStart, record.TextLength).CopyTo(arena.Span(slice)[start..]);
            record.Text = slice;
            record.TextStart = start;
        }
        Span<char> chars = arena.Span(record.Text);
        if (front)
        {
            record.TextStart -= add.Length;
            add.CopyTo(chars[record.TextStart..]);
        }
        else add.CopyTo(chars[(record.TextStart + record.TextLength)..]);
        record.TextLength += add.Length;
        return true;
    }

    // Whether `chars` more chars fit on the arena, with a char's alignment.
    private static bool Fits(Arena arena, int chars) => arena.Capacity - arena.Pos >= (nuint)chars * sizeof(char) + sizeof(char);
}

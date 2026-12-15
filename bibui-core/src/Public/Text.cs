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
    /// range, no text, the caret and mark where they are. Nothing records
    /// history yet, so that is every one.</para>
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

        // Undo and redo — what the history says, and with no history, nothing.
        // Before everything else: Ctrl+Shift+Z carries the shift's KeepMark,
        // which is not a move.
        if (ev.Kind is BibUiEventKind.Undo or BibUiEventKind.Redo)
        {
            op.NewCursor = state.Cursor;
            return op;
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
            return op;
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
    // bibui's, all of it. Each stack is a Dll of UndoRecords, oldest first and
    // newest at the end (Last), and its count. The protocol:
    //   - undo takes the newest record off the undo stack, applies it as a
    //     TextOp, and pushes its inverse onto the redo stack;
    //   - redo takes the newest record off the redo stack, applies it, and
    //     pushes its inverse onto the undo stack;
    //   - a new edit pushes its inverse onto the undo stack and empties the
    //     redo stack.
    // The undo stack is doubly linked so the UndoMaxRecords cap can drop its
    // oldest record from the First end. Empty stacks (null, null, 0): no
    // history, which is also what an attached arena starts as.

    public UndoRecord? UndoFirst;  // the oldest step undo reaches
    public UndoRecord? UndoLast;   // the step the next undo applies
    public int UndoCount;          // records on the undo stack: what UndoMaxRecords bounds

    public UndoRecord? RedoFirst;  // the step undone first, so redone last
    public UndoRecord? RedoLast;   // the step the next redo applies

    // Records on the redo stack. Never more than the undo stack held, since
    // only an undo pushes onto it; counted so ClearUndo can tell in constant
    // time whether the stack fits on the capped free list.
    public int RedoCount;

    /// <summary>An edit state at the start of the text with no undo memory: the same as <c>new TextEditState()</c>.</summary>
    public static TextEditState ZeroEditState() => new();

    /// <summary>
    /// Empties <paramref name="edit"/>'s history, both stacks, and keeps its
    /// undo arena attached, in constant time whatever the history held: each
    /// stack goes onto <see cref="UndoRecord.Free"/> in one splice while it has
    /// room for all of it, and otherwise to the GC, and the arena is rewound
    /// to its start. A field calls it when it has no focus; the app calls it
    /// when it commits the text or changes it itself.
    /// </summary>
    public static void ClearUndo(TextEditState edit)
    {
        // NOTE(k): Next carries a stack on to the free list as it is; the Prev
        // links left on the free nodes are stale until Dll links them again.
        if (edit.UndoLast is { } undoLast && UndoRecord.FreeCount + edit.UndoCount <= UndoRecord.FreeMax)
        {
            undoLast.Next = UndoRecord.Free;
            UndoRecord.Free = edit.UndoFirst;
            UndoRecord.FreeCount += edit.UndoCount;
        }
        if (edit.RedoLast is { } redoLast && UndoRecord.FreeCount + edit.RedoCount <= UndoRecord.FreeMax)
        {
            redoLast.Next = UndoRecord.Free;
            UndoRecord.Free = edit.RedoFirst;
            UndoRecord.FreeCount += edit.RedoCount;
        }
        edit.UndoFirst = null;
        edit.UndoLast = null;
        edit.UndoCount = 0;
        edit.RedoFirst = null;
        edit.RedoLast = null;
        edit.RedoCount = 0;
        edit.UndoArena.PopTo(0);
    }
}

/// <summary>
/// One step of undo history, as a stored <see cref="TextOp"/>: replace
/// <see cref="Length"/> chars from <see cref="Start"/> with <see cref="Text"/>,
/// and put the caret and mark back at <see cref="Cursor"/> and
/// <see cref="Mark"/>. One text per record, only what goes in: undoing typing
/// stores none, undoing a deletion stores what was deleted.
///
/// <para>Records are made per edit, not per frame (typed characters merge into
/// one), and reused through <see cref="Free"/>: one is taken where it is
/// needed with <c>Sll.Pop(ref UndoRecord.Free)</c> (and <see cref="FreeCount"/>
/// counted down), or else <c>new</c>. A record dropped or cleared goes back on
/// the free list while it holds fewer than <see cref="FreeMax"/>, and otherwise
/// is left to the GC.</para>
/// </summary>
public sealed class UndoRecord : IDllClassNode<UndoRecord>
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

    // bibui's: on one of a history's two stacks, oldest first, or on Free through Next.
    public UndoRecord? Next { get; set; }
    public UndoRecord? Prev { get; set; }

    public int Start;              // In chars: where the range it replaces starts
    public int Length;             // In chars: how much it replaces
    public int Cursor;             // In chars: the caret to restore
    public int Mark;               // In chars: the mark to restore
    public ArenaSlice<char> Text;  // On the edit state's UndoArena: what it puts in; empty for none
}

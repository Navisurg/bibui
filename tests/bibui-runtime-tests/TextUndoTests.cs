using System.Runtime.CompilerServices;
using System.Text;
using Bibui.Core;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Core.TextEdit;
using Bibui.Stdlib;
using Bibui.Testing;

/// <summary>
/// Undo and redo in the text fields (#177): who takes the events, the steps
/// edits group into, and a history that lasts one editing session.
/// </summary>
static class TextUndoTests
{
    // The window's keys for undo and redo, and what each must arrive as.
    private static readonly (Key Key, KeyModifiers Held, BibUiEventKind Kind)[] UndoKeys =
    [
        (Key.Z, KeyModifiers.Ctrl, BibUiEventKind.Undo),
        (Key.Z, KeyModifiers.Ctrl | KeyModifiers.Shift, BibUiEventKind.Redo),
        (Key.Y, KeyModifiers.Ctrl, BibUiEventKind.Redo),
        (Key.Z, KeyModifiers.Super, BibUiEventKind.Undo),
        (Key.Z, KeyModifiers.Super | KeyModifiers.Shift, BibUiEventKind.Redo),
    ];

    public static void Register(Action<string, Action> run)
    {
        run("Undo: a focused field that edits takes Ctrl+Z, Ctrl+Shift+Z and Ctrl+Y, and with no history, none allowed or none yet, changes nothing", () =>
        {
            foreach (bool attached in new[] { false, true })
            foreach (var field in Fields)
            {
                var edit = TextEditState.ZeroEditState();
                if (attached) (edit.UndoMaxBlocks, edit.UndoBlockSize) = (16, 64 * 1024);
                var (runtime, text, left, _) = Mount(field, edit, initial: "abc");
                Key1(runtime, Key.End);
                Key1(runtime, Key.Left, KeyModifiers.Shift);   // a selection, to keep; moves record nothing
                string what = attached ? $"{field}, allowed, none yet" : $"{field}, ZeroEditState";
                Expect(what, "abc", 2, 3, text, edit);
                foreach (var (key, held, _) in UndoKeys)
                {
                    runtime.Step([WindowEvent.KeyPress(key, held)]);
                    Expect($"{what}, {held}+{key}", "abc", 2, 3, text, edit);
                    if (left.Count != 0)
                        throw new Exception($"{what}, {held}+{key}: expected the field to take it, but {string.Join(",", left)} left");
                }
                TextEditState.ClearUndo(edit);
            }
        });

        run("Undo: a read-only field, or one without focus, leaves Ctrl+Z, Ctrl+Shift+Z and Ctrl+Y to the app as Undo and Redo", () =>
        {
            foreach (bool readOnly in new[] { true, false })
            foreach (var field in Fields)
            {
                var edit = TextEditState.ZeroEditState();
                var (runtime, text, left, focus) = Mount(field, edit, readOnly, "abc");
                focus.Value = readOnly;   // the read-only field focused; the editable one not
                runtime.Step();
                runtime.Step();
                string what = readOnly ? $"{field}, read-only" : $"{field}, unfocused";
                foreach (var (key, held, kind) in UndoKeys)
                {
                    runtime.Step([WindowEvent.KeyPress(key, held)]);
                    Expect($"{what}, {held}+{key}", "abc", 0, 0, text, edit);
                    if (left.Count != 1 || left[0] != kind)
                        throw new Exception($"{what}, {held}+{key}: expected {kind} left to the app, but {string.Join(",", left)}");
                }
            }
        });

        run("Undo: words, a click, Backspace and a paste over a selection undo and redo by steps, restoring text, caret and selection; a new edit drops the redo", () =>
        {
            foreach (var field in Fields)
            {
                var edit = TextEditState.ZeroEditState();
                (edit.UndoMaxBlocks, edit.UndoBlockSize) = (16, 64 * 1024);
                var (runtime, text, left, _) = Mount(field, edit);
                runtime.OS.GetClipboardText = () => "XY";

                Type(runtime, "hello world");                  // two steps: "hello ", then "world"
                ClickStart(runtime);                           // a click: the next typing is a step of its own
                Type(runtime, "Z");
                Key1(runtime, Key.End);
                Key1(runtime, Key.Backspace);                  // one step: "ld"
                Key1(runtime, Key.Backspace);
                Key1(runtime, Key.Left, KeyModifiers.Shift);   // select "wor"
                Key1(runtime, Key.Left, KeyModifiers.Shift);
                Key1(runtime, Key.Left, KeyModifiers.Shift);
                Key1(runtime, Key.V, KeyModifiers.Ctrl);       // a paste over it: a step of its own
                Expect($"{field}, edited", "Zhello XY", 9, 9, text, edit);

                void Undo(string expected, int cursor, int mark, string what)
                {
                    Key1(runtime, Key.Z, KeyModifiers.Ctrl);
                    Expect($"{field}, undo {what}", expected, cursor, mark, text, edit);
                }
                void Redo(string expected, int cursor, int mark, string what)
                {
                    Key1(runtime, Key.Y, KeyModifiers.Ctrl);
                    Expect($"{field}, redo {what}", expected, cursor, mark, text, edit);
                }
                Undo("Zhello wor", 7, 10, "the paste, the selection back");
                Undo("Zhello world", 12, 12, "the Backspaces");
                Undo("hello world", 0, 0, "the typing after the click");
                Undo("hello ", 6, 6, "the second word");
                Undo("", 0, 0, "the first word");
                Undo("", 0, 0, "with nothing left");
                if (left.Count != 0) throw new Exception($"{field}: an undo with nothing left was left to the app");

                Redo("hello ", 6, 6, "the first word");
                Redo("hello world", 11, 11, "the second word");
                Redo("Zhello world", 1, 1, "the typing after the click");
                Undo("hello world", 0, 0, "the redone typing again");
                Redo("Zhello world", 1, 1, "it once more");

                Type(runtime, "!");                            // a new edit: nothing left to redo
                Expect($"{field}, a new edit", "Z!hello world", 2, 2, text, edit);
                Redo("Z!hello world", 2, 2, "after a new edit");
                Undo("Zhello world", 1, 1, "the new edit");
                TextEditState.ClearUndo(edit);
            }
        });

        run("Undo: past the most blocks allowed the oldest steps go, and the newest still undo and redo", () =>
        {
            foreach (var field in Fields)
            {
                // A block of 64 bytes holds one step's 30 chars of text; two
                // blocks hold the two newest pastes and no more.
                var edit = TextEditState.ZeroEditState();
                (edit.UndoMaxBlocks, edit.UndoBlockSize) = (2, 64);
                var (runtime, text, left, _) = Mount(field, edit);
                string clipboard = "";
                runtime.OS.GetClipboardText = () => clipboard;
                string a = new('a', 30), p1 = new('1', 30), p2 = new('2', 30), p3 = new('3', 30);

                Type(runtime, a);
                foreach (string paste in new[] { p1, p2, p3 })
                {
                    clipboard = paste;
                    Key1(runtime, Key.A, KeyModifiers.Ctrl);
                    Key1(runtime, Key.V, KeyModifiers.Ctrl);   // a step that stores 30 chars
                }
                Expect($"{field}, pasted", p3, 30, 30, text, edit);

                Key1(runtime, Key.Z, KeyModifiers.Ctrl);
                Expect($"{field}, undo the third paste", p2, 30, 0, text, edit);
                Key1(runtime, Key.Z, KeyModifiers.Ctrl);
                Expect($"{field}, undo the second paste", p1, 30, 0, text, edit);
                Key1(runtime, Key.Z, KeyModifiers.Ctrl);
                Expect($"{field}, the first paste and the typing are gone", p1, 30, 0, text, edit);
                Key1(runtime, Key.Y, KeyModifiers.Ctrl);
                Expect($"{field}, redo the second paste", p2, 30, 30, text, edit);
                Key1(runtime, Key.Y, KeyModifiers.Ctrl);
                Expect($"{field}, redo the third paste", p3, 30, 30, text, edit);

                int blocks = 0;
                for (UndoBlock? b = edit.UndoBlocks; b is not null; b = b.Next) blocks++;
                if (blocks > 2) throw new Exception($"{field}: {blocks} blocks, past the 2 allowed");
                if (edit.UndoReleased is not null)
                    throw new Exception($"{field}: the field left evicted blocks unreleased");
                TextEditState.ClearUndo(edit);
            }
        });

        run("Undo: a history lasts one editing session; the field clears it when focus leaves, and Ctrl+Z after focus returns changes nothing", () =>
        {
            foreach (var field in Fields)
            {
                var edit = TextEditState.ZeroEditState();
                (edit.UndoMaxBlocks, edit.UndoBlockSize) = (16, 64 * 1024);
                var (runtime, text, left, focus) = Mount(field, edit);
                Type(runtime, "abc def");
                Key1(runtime, Key.Z, KeyModifiers.Ctrl);       // something on each stack
                Expect($"{field}, undone", "abc ", 4, 4, text, edit);
                if (edit.UndoBlocks is not { UndoStack: not null, RedoStack: not null })
                    throw new Exception($"{field}: expected history on both stacks");

                focus.Value = false;
                runtime.Step();
                runtime.Step();
                if (edit.UndoBlocks is not null || edit.UndoReleased is not null)
                    throw new Exception($"{field}: the history outlived the session");

                focus.Value = true;
                runtime.Step();
                Key1(runtime, Key.Z, KeyModifiers.Ctrl);
                Key1(runtime, Key.Y, KeyModifiers.Ctrl);
                Expect($"{field}, undo and redo after focus returns", "abc ", 4, 4, text, edit);
                if (left.Count != 0) throw new Exception($"{field}: Ctrl+Y after focus returns was left to the app");
                TextEditState.ClearUndo(edit);
            }
        });
    }

    private static readonly string[] Fields = ["line", "lines", "styled"];

    // A field of the given kind on the edit state, focused while `focus` is
    // set; `left` is what the last frame's key-downs left to the app after it.
    // A read-only field takes the read-only events; `initial` is its text.
    private static (BibuiRuntime, BibuiStr, List<BibUiEventKind>, StrongBox<bool>) Mount(string field, TextEditState edit,
        bool readOnly = false, string initial = "")
    {
        var runtime = BibuiRuntime.Create();
        var focus = new StrongBox<bool>(true);
        var text = new BibuiStr(64);
        text.ReplaceRange((0, 0), initial);
        uint single = readOnly ? Bibui.Core.Runtime.TextField.SingleLineReadOnlyEvents : Bibui.Core.Runtime.TextField.SingleLineEvents;
        uint multi = readOnly ? Bibui.Core.Runtime.TextField.MultiLineReadOnlyEvents : Bibui.Core.Runtime.TextField.MultiLineEvents;
        var styled = new StyledTextState { Edit = edit };
        var left = new List<BibUiEventKind>();
        runtime.SetBuild(() =>
        {
            var parent = runtime.BoxFromId("parent").Sized(Size.Px(300f), Size.Px(100f));
            runtime.Focus(focus.Value ? "field" : "elsewhere");   // focus moved to another box
            using (runtime.Parent(parent))
            using (runtime.SizeY(Bibui.Core.Runtime.TextField.Rows(runtime, 3)))
            {
                if (field == "line") runtime.TextField("field", text, edit, single);
                else if (field == "lines") runtime.MultilineTextField("field", text, edit, multi);
                else runtime.StyledTextField("field", text, styled, [], multi);
            }
            left.Clear();
            foreach (var ev in runtime.UnconsumedEvents)
                if (ev.IsKeyDown) left.Add(ev.Kind);
            return parent;
        }, TestBuild.Window(400, 200));
        runtime.Step();
        return (runtime, text, left, focus);
    }

    private static void Key1(BibuiRuntime runtime, Key key, KeyModifiers held = KeyModifiers.None)
        => runtime.Step([WindowEvent.KeyPress(key, held)]);

    // A press and release at the field's first char.
    private static void ClickStart(BibuiRuntime runtime)
    {
        var field = Nodes.FindById(runtime.Root, "field")!;
        float x = field.Rect.X + 1f, y = field.Rect.Y + 4f;
        runtime.Step([WindowEvent.Mouse(WindowEventKind.MouseMove, x, y, MouseButton.Left),
            WindowEvent.Mouse(WindowEventKind.MouseDown, x, y, MouseButton.Left),
            WindowEvent.Mouse(WindowEventKind.MouseUp, x, y, MouseButton.Left)]);
    }

    private static void Type(BibuiRuntime runtime, string typed)
    {
        foreach (char c in typed) runtime.Step([WindowEvent.Text(new Rune(c))]);
    }

    private static void Expect(string what, string expected, int cursor, int mark, BibuiStr text, TextEditState edit)
    {
        if (edit.Mark != mark) throw new Exception($"{what}: expected the mark at {mark} but it is at {edit.Mark}");
        if (text.ToString() != expected) throw new Exception($"{what}: expected \"{expected}\" but got \"{text}\"");
        if (edit.Cursor != cursor) throw new Exception($"{what}: expected the caret at {cursor} but it is at {edit.Cursor}");
    }
}

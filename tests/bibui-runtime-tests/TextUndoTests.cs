using System.Runtime.CompilerServices;
using System.Text;
using Bibui.Core;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Core.TextEdit;
using Bibui.Stdlib;

/// <summary>
/// Undo and redo in the text fields (#177), first step: the events and who
/// takes them. Nothing records history yet, so a field that takes them changes
/// nothing.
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
        run("Undo: a field with no undo memory leaves Ctrl+Z, Ctrl+Shift+Z and Ctrl+Y to the app, as Undo and Redo, and changes nothing", () =>
        {
            foreach (var field in Fields)
            {
                var edit = TextEditState.ZeroEditState();
                var (runtime, text, left, _) = Mount(field, edit);
                Type(runtime, "abc");
                Expect(field, "abc", 3, 3, text, edit);
                foreach (var (key, held, kind) in UndoKeys)
                {
                    runtime.Step([WindowEvent.KeyPress(key, held)]);
                    Expect($"{field}, {held}+{key}", "abc", 3, 3, text, edit);
                    if (left.Count != 1 || left[0] != kind)
                        throw new Exception($"{field}, {held}+{key}: expected {kind} left to the app, but {string.Join(",", left)}");
                }
            }
        });

        run("Undo: a field with an empty undo arena takes Undo and Redo, and changes nothing", () =>
        {
            foreach (var field in Fields)
            {
                var arena = Arena.Create(64 * 1024);
                var edit = TextEditState.ZeroEditState();
                edit.UndoArena = arena;
                var (runtime, text, left, _) = Mount(field, edit);
                Type(runtime, "abc");
                runtime.Step([WindowEvent.KeyPress(Key.Left, KeyModifiers.Shift)]);   // a selection, to keep
                Expect(field, "abc", 2, 3, text, edit);
                foreach (var (key, held, _) in UndoKeys)
                {
                    runtime.Step([WindowEvent.KeyPress(key, held)]);
                    Expect($"{field}, {held}+{key}", "abc", 2, 3, text, edit);
                    if (left.Count != 0)
                        throw new Exception($"{field}, {held}+{key}: expected the field to take it, but {string.Join(",", left)} left");
                }
                arena.Release();
            }
        });

        run("Undo: a history lasts one editing session; the field clears it when focus leaves, and Ctrl+Z after focus returns changes nothing", () =>
        {
            foreach (var field in Fields)
            {
                var arena = Arena.Create(64 * 1024);
                var edit = TextEditState.ZeroEditState();
                edit.UndoArena = arena;
                var (runtime, text, left, focus) = Mount(field, edit);
                Type(runtime, "abc");
                // What a session's history will hold, set by hand: nothing records yet.
                var record = new UndoRecord { Start = 0, Length = 3, Text = arena.PushSlice<char>(3) };
                edit.UndoFirst = edit.UndoLast = edit.UndoAt = record;
                edit.UndoCount = 1;

                focus.Value = false;
                runtime.Step();
                runtime.Step();
                if (edit.UndoFirst != null || edit.UndoLast != null || edit.UndoAt != null || edit.UndoCount != 0)
                    throw new Exception($"{field}: the history outlived the session");
                if (arena.Pos != 0) throw new Exception($"{field}: the undo arena was not rewound ({arena.Pos} bytes)");
                if (!edit.UndoArena.Is(arena)) throw new Exception($"{field}: clearing let go of the arena");

                focus.Value = true;
                runtime.Step();
                runtime.Step([WindowEvent.KeyPress(Key.Z, KeyModifiers.Ctrl)]);
                Expect($"{field}, Ctrl+Z after focus returns", "abc", 3, 3, text, edit);
                if (left.Count != 0) throw new Exception($"{field}: Ctrl+Z after focus returns was left to the app");
                arena.Release();
            }
        });
    }

    private static readonly string[] Fields = ["line", "lines", "styled"];

    // A field of the given kind on the edit state, focused while `focus` is
    // set; `left` is what the last frame's key-downs left to the app after it.
    private static (BibuiRuntime, BibuiStr, List<BibUiEventKind>, StrongBox<bool>) Mount(string field, TextEditState edit)
    {
        var runtime = BibuiRuntime.Create();
        var focus = new StrongBox<bool>(true);
        var text = new BibuiStr(64);
        var styled = new StyledTextState { Edit = edit };
        var left = new List<BibUiEventKind>();
        runtime.SetBuild(() =>
        {
            var parent = runtime.BoxFromId("parent").Sized(Size.Px(300f), Size.Px(100f));
            runtime.Focus(focus.Value ? "field" : "elsewhere");   // focus moved to another box
            using (runtime.Parent(parent))
            using (runtime.SizeY(Bibui.Core.Runtime.TextField.Rows(runtime, 3)))
            {
                if (field == "line") runtime.TextField("field", text, edit);
                else if (field == "lines") runtime.MultilineTextField("field", text, edit);
                else runtime.StyledTextField("field", text, styled, []);
            }
            left.Clear();
            foreach (var ev in runtime.UnconsumedEvents)
                if (ev.IsKeyDown) left.Add(ev.Kind);
            return parent;
        }, TestBuild.Window(400, 200));
        runtime.Step();
        return (runtime, text, left, focus);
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

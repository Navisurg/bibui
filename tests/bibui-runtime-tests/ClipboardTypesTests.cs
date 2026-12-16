using Bibui.Core;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Core.TextEdit;
using Fields = Bibui.Core.Runtime.TextField;

/// <summary>
/// A paste and the types the clipboard offers (#190): a focused text field
/// takes every paste and inserts text when there is text; a paste nothing
/// focused takes reaches the app, with where it came from and what was offered.
/// </summary>
static class ClipboardTypesTests
{
    public static void Register(Action<string, Action> run)
    {
        run("Paste: a focused field takes every paste and inserts offered text; with no field focused "
            + "the paste reaches the app, with its source and types", () =>
        {
            foreach (var field in new[] { "line", "lines", "styled" })
            {
                var runtime = BibuiRuntime.Create();
                var text = new BibuiStr(64);
                var edit = TextEditState.ZeroEditState();
                var styled = new StyledTextState { Edit = edit };
                // What each key-down the field left to the app said: its kind,
                // source, the types it offers and its text.
                var left = new List<string>();
                bool focused = true;
                runtime.SetBuild(() =>
                {
                    var parent = runtime.BoxFromId("parent").Sized(Size.Px(300f), Size.Px(100f));
                    runtime.Focus(focused ? "field" : "elsewhere");
                    using (runtime.Parent(parent))
                    using (runtime.SizeY(Fields.Rows(runtime, 3)))
                    {
                        if (field == "line") runtime.TextField("field", text, edit, Fields.SingleLineEvents);
                        else if (field == "lines")
                            runtime.MultilineTextField("field", text, edit, Fields.MultiLineEvents);
                        else runtime.StyledTextField("field", text, styled, [], Fields.MultiLineEvents);
                    }
                    left.Clear();
                    foreach (var ev in runtime.UnconsumedEvents)
                    {
                        if (!ev.IsKeyDown) continue;
                        var types = string.Join(",", BibUiEvent.MimeTypesFromEvent(runtime.OS, ev).ToArray());
                        left.Add($"{ev.Kind} {ev.Source} [{types}] {ev.PasteData ?? "null"}");
                    }
                    return parent;
                }, TestBuild.Window(400, 200));
                runtime.Step();

                string clipboard = "";
                string[] offers = [];
                int reads = 0;
                runtime.OS.GetClipboardText = () => { reads++; return clipboard; };
                runtime.OS.GetClipboardTypes = () => offers;
                void Paste() => runtime.Step([WindowEvent.KeyPress(Key.V, KeyModifiers.Ctrl)]);
                void Expect(string what, string expected, string expectedLeft)
                {
                    if (text.ToString() != expected)
                        throw new Exception($"{field}, {what}: expected \"{expected}\" but got \"{text}\"");
                    string got = string.Join(" | ", left);
                    if (got != expectedLeft)
                        throw new Exception($"{field}, {what}: expected \"{expectedLeft}\" left to the app, but \"{got}\"");
                }

                // A browser's picture: offered as a picture, a page and text.
                (offers, clipboard) = (["image/png", "text/html", "text/plain;charset=utf-8"], "hello");
                Paste();
                Expect("text offered", "hello", "");

                // An X11 owner's name for text is text too.
                (offers, clipboard) = (["UTF8_STRING"], "!");
                Paste();
                Expect("UTF8_STRING offered", "hello!", "");

                // A screenshot: no text, so the clipboard's text is not read.
                // The focused field is what Ctrl+V pastes into: it takes the
                // paste and changes nothing.
                (offers, clipboard, reads) = (["image/png"], "stale", 0);
                Paste();
                Expect("only image/png offered", "hello!", "");
                if (reads != 0) throw new Exception($"{field}: the text was read {reads} times with none offered");

                // With no field focused, the paste is the app's, with what was offered.
                focused = false;
                runtime.Step();
                Paste();
                Expect("unfocused, only image/png offered", "hello!", "Edit Clipboard [image/png] null");
                offers = [];
                Paste();
                Expect("unfocused, nothing offered", "hello!", "Edit Clipboard [] null");
                focused = true;
                runtime.Step();

                // Any other event carries no data from outside, whatever the clipboard holds.
                offers = ["image/png"];
                runtime.Step([WindowEvent.KeyPress(Key.F1, KeyModifiers.None)]);
                Expect("a key that is no paste", "hello!", "Press None [] null");

                // A host that cannot list types reads the text as before, and offers none.
                runtime.OS.GetClipboardTypes = null;
                clipboard = "?";
                Paste();
                Expect("no types hook", "hello!?", "");
                var paste = new BibUiEvent { Source = DataSource.Clipboard };
                if (BibUiEvent.MimeTypesFromEvent(runtime.OS, paste).Length != 0)
                    throw new Exception($"{field}: with no types hook a paste offers types");
            }
        });
    }
}

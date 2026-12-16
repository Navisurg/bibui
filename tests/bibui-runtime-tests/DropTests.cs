using Bibui.Core;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Core.TextEdit;

/// <summary>
/// A drop is a paste (#192): while another app's drag is over the window only a
/// box that claims Paste goes hot, and the drop goes to it, as Ctrl+V goes to
/// it when it has focus.
/// </summary>
static class DropTests
{
    public static void Register(Action<string, Action> run)
    {
        run("Drop: under an outside drag only the Paste box under the pointer is hot, and "
            + "takes the drop; a drop on no such box is lost; Ctrl+V gives it the same paste "
            + "when focused", () =>
        {
            var runtime = BibuiRuntime.Create();
            // What the frame showed: who was hot, and what the panel took.
            string hot = "", pasted = "";
            runtime.SetBuild(() =>
            {
                // A panel that takes pastes with a button drawn over it, a second
                // panel beside it, and room that takes nothing.
                var row = runtime.Row().Sized(Size.Px(400f), Size.Px(200f));
                using (runtime.Parent(row))
                {
                    var panel = runtime.BoxFromId("panel", InteractionKinds.Paste)
                        .Sized(Size.Px(200f), Size.Fill);
                    var other = runtime.BoxFromId("other", InteractionKinds.Paste)
                        .Sized(Size.Px(100f), Size.Fill);
                    Interaction button;
                    using (runtime.Parent(panel))
                        button = runtime.InteractionsFor(runtime
                            .BoxFromId("button", InteractionKinds.LeftPress)
                            .Sized(Size.Px(50f), Size.Px(50f)));
                    var p = runtime.InteractionsFor(panel);
                    var o = runtime.InteractionsFor(other);
                    hot = (button.Hovering ? "button " : "") + (p.Hovering ? "panel " : "")
                        + (o.Hovering ? "other " : "") + (runtime.Dragging ? "dragging" : "");
                    var types = BibUiEvent.MimeTypesFromEvent(runtime.OS, p.Pasted).ToArray();
                    pasted = p.Pasted.Source == DataSource.None ? ""
                        : $"{p.Pasted.Source} [{string.Join(",", types)}] {p.Pasted.PasteData}";
                }
                return row;
            }, TestBuild.Window(400, 200));

            string[] dropTypes = [], clipboardTypes = ["text/plain"];
            string dropText = "";
            runtime.OS.GetDropTypes = () => dropTypes;
            runtime.OS.GetDropText = () => dropText;
            runtime.OS.GetClipboardTypes = () => clipboardTypes;
            runtime.OS.GetClipboardText = () => "/tmp/b.png";
            static WindowEvent Move(float x, float y)
                => WindowEvent.Mouse(WindowEventKind.MouseMove, x, y, MouseButton.Unknown);
            void Expect(string what, string expectedHot, string expectedPasted)
            {
                if (hot.Trim() != expectedHot || pasted != expectedPasted)
                    throw new Exception($"{what}: expected hot \"{expectedHot}\", pasted "
                        + $"\"{expectedPasted}\", but got \"{hot.Trim()}\", \"{pasted}\"");
            }

            runtime.Step();
            runtime.Step([Move(25f, 25f)]);
            Expect("pointer over the button", "button", "");

            // A file manager's drag: the button is not in its way.
            (dropTypes, dropText) = (["text/uri-list", "text/plain"], "file:///tmp/a.png\r\n");
            runtime.Step([WindowEvent.DragEnter(), Move(30f, 30f)]);
            Expect("dragged over the button", "panel dragging", "");
            runtime.Step([Move(250f, 30f)]);
            Expect("dragged over the other panel", "other dragging", "");
            runtime.Step([Move(30f, 30f), WindowEvent.Drop()]);
            Expect("dropped on the panel", "panel dragging",
                "Drop [text/uri-list,text/plain] file:///tmp/a.png\r\n");
            runtime.Step();
            Expect("the frame after the drop", "button", "");

            // Where no box takes a paste, a drop is lost, and so is the drag.
            runtime.Step([WindowEvent.DragEnter(), Move(350f, 30f), WindowEvent.Drop()]);
            Expect("dropped on nothing", "dragging", "");
            runtime.Step([Move(30f, 30f)]);
            Expect("after a lost drop", "button", "");

            // Ctrl+V with the panel focused: the same paste, from the clipboard.
            runtime.Focus("panel");
            runtime.Step();
            runtime.Step([WindowEvent.KeyPress(Key.V, KeyModifiers.Ctrl)]);
            Expect("Ctrl+V, focused", "button", "Clipboard [text/plain] /tmp/b.png");

            // A drag that leaves gives hot back as it was.
            runtime.Step([WindowEvent.DragEnter(), Move(30f, 30f)]);
            Expect("dragged again", "panel dragging", "");
            runtime.Step([WindowEvent.DragLeave()]);
            Expect("after the drag left", "button", "");
        });

        run("UriList: local file URIs become paths, in order; the rest is left out", () =>
        {
            const string list = "# a comment file:///not\r\nfile:///tmp/a%20b.png\r\n"
                + "https://example.com/c.png\r\nfile://localhost/tmp/%C3%A6.png\r\n"
                + "file://elsewhere/tmp/d.png\nfile://here/tmp/e.png\r\nfile:///tmp/%FF.png\r\n"
                + "file:/tmp/no-slashes.png\r\nfile:///tmp/f.png?x#y file:///tmp/g%2.png";
            string got = string.Join("|", UriList.PathsFromText(list, "here"));
            const string expected = "/tmp/a b.png|/tmp/æ.png|/tmp/e.png|/tmp/no-slashes.png"
                + "|/tmp/f.png|/tmp/g%2.png";
            if (got != expected) throw new Exception($"expected \"{expected}\" but got \"{got}\"");
        });
    }
}

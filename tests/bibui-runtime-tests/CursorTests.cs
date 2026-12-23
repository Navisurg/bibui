using Bibui.Core;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Core.TextEdit;
using Bibui.Testing;

/// <summary>
/// The pointer's shape (#178): what reaches <see cref="OSWindow.SetCursor"/> as
/// the pointer moves over a page, from each <see cref="Box.Cursor"/>.
/// </summary>
static class CursorTests
{
    public static void Register(Action<string, Action> run)
    {
        run("Pointer shape: Text over a field and through a drag out of it; Default elsewhere; the innermost scope wins and Cursor overrides it", () =>
        {
            var runtime = BibuiRuntime.Create();
            var text = BibuiStr.FromStrLit("Some text to select");
            var edit = new TextEditState();
            runtime.SetBuild(() => Page(runtime, text, edit), TestBuild.Window(400, 400));
            var shape = CursorShape.Default;
            runtime.OS.SetCursor = s => shape = s;
            runtime.Step();
            runtime.Step();   // laid out: from here a box is where it was drawn

            (float X, float Y) At(string id)
            {
                var node = Nodes.FindById(runtime.Root, id)!;
                return (node.Rect.X + node.Extent.X / 2f, node.Rect.Y + node.Extent.Y / 2f);
            }
            void Expect(CursorShape expected, WindowEventKind kind, (float X, float Y) at, string what)
            {
                runtime.Step([WindowEvent.Mouse(kind, at.X, at.Y, MouseButton.Left)]);
                if (shape != expected) throw new Exception($"{what}: expected {expected} but got {shape}");
            }
            const WindowEventKind move = WindowEventKind.MouseMove;
            var nothing = (390f, 390f);

            Expect(CursorShape.Text, move, At("field"), "over the field");
            Expect(CursorShape.Default, move, At("ok"), "over a button");
            Expect(CursorShape.Default, move, At("plain"), "over a plain box");
            Expect(CursorShape.Default, move, nothing, "over nothing");

            Expect(CursorShape.Text, move, At("field"), "back over the field");
            Expect(CursorShape.Text, WindowEventKind.MouseDown, At("field"), "pressed in the field");
            Expect(CursorShape.Text, move, nothing, "dragged out, over nothing");
            Expect(CursorShape.Text, move, At("own"), "dragged over another box");
            Expect(CursorShape.Pointer, WindowEventKind.MouseUp, At("own"), "released");

            Expect(CursorShape.ResizeHorizontal, move, At("inner"), "the innermost scope");
            Expect(CursorShape.Pointer, move, At("own"), "Cursor set on the box");
        });
    }

    private static UiNode Page(BibuiRuntime runtime, BibuiStr text, TextEditState edit)
    {
        var page = runtime.Column().Sized(Size.Fill, Size.Fill);
        using (runtime.Parent(page))
        {
            var frame = runtime.Box().Sized(Size.Px(300f), Bibui.Core.Runtime.TextField.Rows(runtime, 1));
            using (runtime.Parent(frame)) runtime.TextField("field", text, edit);
            runtime.Button("ok", "OK");
            runtime.InteractionsFor(runtime.BoxFromId("plain", InteractionKinds.LeftPress).Sized(Size.Px(100f), Size.Px(40f)));

            using var outerScope = runtime.Cursor(CursorShape.Crosshair);
            var outer = runtime.BoxFromId("outer", InteractionKinds.LeftPress).Sized(Size.Px(200f), Size.Px(80f));
            using (runtime.Parent(outer))
            {
                using (runtime.Cursor(CursorShape.ResizeHorizontal))
                    runtime.InteractionsFor(runtime.BoxFromId("inner", InteractionKinds.LeftPress).Sized(Size.Px(60f), Size.Px(60f)));
                var own = runtime.BoxFromId("own", InteractionKinds.LeftPress).Sized(Size.Px(60f), Size.Px(60f));
                own.Cursor = CursorShape.Pointer;
                runtime.InteractionsFor(own);
            }
            runtime.InteractionsFor(outer);
        }
        return page;
    }
}

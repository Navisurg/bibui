using Bibui.Core;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Core.TextEdit;

/// <summary>
/// The pointer's shape (#178): a node's <see cref="UiNode.Cursor"/>, taken from
/// the cursor scope when it is made, and the one shape the runtime hands
/// <see cref="OSWindow.SetCursor"/> at the end of every build: the active box's,
/// else the hot box's, else Default. Driven as a window drives it, with pointer
/// events, and checked by what reaches the hook.
/// </summary>
static class CursorTests
{
    public static void Register(Action<string, Action> run)
    {
        run("Pointer shape: a field gives Text, a button, a plain box or nothing Default; nested scopes and an override; a drag out of a field keeps Text until the release; one call a build", () =>
        {
            var runtime = BibuiRuntime.Create();
            var text = BibuiStr.FromStrLit("Some text to select");
            var edit = new TextEditState();
            runtime.SetBuild(() => Page(runtime, text, edit), TestBuild.Window(400, 400));
            var shapes = new List<CursorShape>();
            runtime.OS.SetCursor = shapes.Add;

            // Each frame hands over exactly one shape, whatever changed or did not.
            CursorShape Frame(params WindowEvent[] events)
            {
                shapes.Clear();
                runtime.Step([.. events]);
                Equal(1, shapes.Count, "SetCursor calls in one build");
                return shapes[0];
            }
            CursorShape MoveTo((float X, float Y) at) => Frame(Move(at));

            Equal(CursorShape.Default, Frame(), "the first frame, the pointer nowhere yet");
            Frame();   // laid out: from here a box is where it was drawn

            Equal(CursorShape.Text, MoveTo(Inside(runtime, "field")), "over a text field");
            Equal(CursorShape.Text, Frame(), "a frame in which nothing happens hands it over again");
            Equal(CursorShape.Text, Frame(), "and again: nothing is remembered to compare");
            Equal(CursorShape.Default, MoveTo(Inside(runtime, "ok")), "over a button");
            Equal(CursorShape.Default, MoveTo(Inside(runtime, "plain")), "over a box that claims a press and asks for no shape");
            Equal(CursorShape.Default, MoveTo((390f, 390f)), "over nothing");

            Equal(CursorShape.ResizeHorizontal, MoveTo(Inside(runtime, "inner")), "the innermost scope wins");
            Equal(CursorShape.Pointer, MoveTo(Inside(runtime, "own")), "a Cursor set on the node overrides its scope");
            var outer = runtime.FindById("outer")!;
            Equal(CursorShape.Crosshair, MoveTo((outer.Rect.X + outer.Extent.X - 10f, outer.Rect.Y + 10f)),
                "the outer scope, beside what is nested in it");

            // Press in the field and drag out of it, over nothing and then over
            // another box: the field is active, and its I-beam stays until the release.
            var field = Inside(runtime, "field");
            Equal(CursorShape.Text, Frame(Move(field), Press(field)), "pressed in the field");
            Equal(CursorShape.Text, MoveTo((390f, 390f)), "dragged out, over nothing");
            var own = Inside(runtime, "own");
            Equal(CursorShape.Text, MoveTo(own), "dragged over a box with a shape of its own");
            Equal(CursorShape.Text, Frame(), "held still there");
            IsTrue(edit.Cursor != edit.Mark, "the drag selected");
            Equal(CursorShape.Pointer, Frame(Release(own)), "released: the shape of what is under the pointer");
            Equal(CursorShape.Pointer, Frame(), "and it stays");
        });

        run("Pointer shape: with no SetCursor hook a drag in a field still selects; a steady frame allocates nothing for the shape", () =>
        {
            var runtime = BibuiRuntime.Create();
            var text = BibuiStr.FromStrLit("Some text to select");
            var edit = new TextEditState();
            runtime.SetBuild(() => Page(runtime, text, edit), TestBuild.Window(400, 400));
            IsTrue(runtime.OS.SetCursor is null, "a runtime with no window has no hook");
            runtime.Step();
            runtime.Step();

            // No hook: the pointer is left as it is, and the field works as ever.
            var field = Inside(runtime, "field");
            runtime.Step([Move(field), Press(field)]);
            runtime.Step([Move((1f, 390f))]);   // to the left, below everything: back to the start
            runtime.Step([Release((1f, 390f))]);
            IsTrue(edit.Cursor != edit.Mark, "the drag selected, with nothing to show the pointer");

            // With a hook, the pointer resting on the field. A steady frame's build,
            // through the cursor scopes, allocates nothing; nor does handing the
            // shape over: its end allocates what it did with no hook.
            // NOTE(k): not the whole frame's bytes; EndBuild's own (the
            // interactive boxes' dictionary, made each frame) predate the shape.
            int calls = 0;
            CursorShape last = default;
            runtime.OS.SetCursor = shape => { calls++; last = shape; };
            runtime.Step([Move(field)]);
            calls = 0;
            var (build, end) = SteadyFrame(runtime);
            Equal(9, calls, "the nine steady builds each hand the shape over");
            Equal(CursorShape.Text, last, "the field's");
            Equal(0L, build, "bytes a steady frame's build allocated");
            runtime.OS.SetCursor = null;
            var (_, endWithout) = SteadyFrame(runtime);
            Equal(endWithout, end, "bytes the end of a steady build allocated, with the hook against without it");
        });
    }

    // A frame after eight that were the same: the bytes its build allocated,
    // and the bytes EndBuild did.
    private static (long Build, long End) SteadyFrame(BibuiRuntime runtime)
    {
        for (int k = 0; k < 8; k++) runtime.Step();
        runtime.BeginBuild(runtime.WindowOf());
        long built = GC.GetAllocatedBytesForCurrentThread();
        runtime.BuildTree();
        long ended = GC.GetAllocatedBytesForCurrentThread();
        runtime.EndBuild();
        long done = GC.GetAllocatedBytesForCurrentThread();
        return (ended - built, done - ended);
    }

    // A page of what the pointer can be over, top to bottom: a text field in an
    // input's frame, a button, a box that claims a press and asks for no shape,
    // a box that claims nothing, and a box under a Crosshair scope holding one
    // under a ResizeHorizontal scope and one whose Cursor is set to Pointer.
    // What is nested asks first, so it is hot over its parent.
    private static UiNode Page(BibuiRuntime runtime, BibuiStr text, TextEditState edit)
    {
        var page = runtime.Column().Sized(Size.Fill, Size.Fill);
        using (runtime.Parent(page))
        {
            var frame = runtime.Box().Sized(Size.Px(300f), Bibui.Core.Runtime.TextField.Rows(runtime, 1));
            using (runtime.Parent(frame)) runtime.TextField("field", text, edit);

            runtime.Button("ok", "OK");

            var plain = runtime.BoxFromId("plain", InteractionKinds.LeftPress).Sized(Size.Px(100f), Size.Px(40f));
            runtime.InteractionsFor(plain);

            runtime.Box().Sized(Size.Px(100f), Size.Px(40f));

            using (runtime.Cursor(CursorShape.Crosshair))
            {
                var outer = runtime.BoxFromId("outer", InteractionKinds.LeftPress).Sized(Size.Px(200f), Size.Px(80f));
                using (runtime.Parent(outer))
                {
                    using (runtime.Cursor(CursorShape.ResizeHorizontal))
                    {
                        var inner = runtime.BoxFromId("inner", InteractionKinds.LeftPress).Sized(Size.Px(60f), Size.Px(60f));
                        runtime.InteractionsFor(inner);
                    }
                    var own = runtime.BoxFromId("own", InteractionKinds.LeftPress).Sized(Size.Px(60f), Size.Px(60f));
                    own.Cursor = CursorShape.Pointer;
                    runtime.InteractionsFor(own);
                }
                runtime.InteractionsFor(outer);
            }
        }
        return page;
    }

    // A point well inside the node named id, as it was last laid out.
    private static (float X, float Y) Inside(BibuiRuntime runtime, string id)
    {
        var node = runtime.FindById(id) ?? throw new Exception($"no node '{id}'");
        IsTrue(node.Extent.X > 4f && node.Extent.Y > 4f, $"'{id}' was laid out");
        return (node.Rect.X + node.Extent.X / 2f, node.Rect.Y + node.Extent.Y / 2f);
    }

    private static WindowEvent Move((float X, float Y) at) => WindowEvent.Mouse(WindowEventKind.MouseMove, at.X, at.Y, MouseButton.Left);
    private static WindowEvent Press((float X, float Y) at) => WindowEvent.Mouse(WindowEventKind.MouseDown, at.X, at.Y, MouseButton.Left);
    private static WindowEvent Release((float X, float Y) at) => WindowEvent.Mouse(WindowEventKind.MouseUp, at.X, at.Y, MouseButton.Left);

    private static void IsTrue(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }

    private static void Equal<T>(T expected, T actual, string what)
    {
        if (!Equals(expected, actual)) throw new Exception($"{what}: expected {expected} but got {actual}");
    }
}

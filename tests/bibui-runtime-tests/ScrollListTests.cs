using Bibui.Core;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Core.Theming;
using Bibui.Testing;

/// <summary>RowScrollList and ScrollList, and the bar beside either: where a list rests, checked to the pixel.</summary>
static class ScrollListTests
{
    const int Count = 1000;
    const float Height = 300f;   // the surface's, and so the list's
    const float Pitch = 24f;

    static void Eq<T>(T expected, T actual, string message)
    {
        if (!Equals(expected, actual)) throw new Exception($"{message}: expected {expected} but got {actual}");
    }

    static void Near(double expected, double actual, double tolerance, string message)
    {
        if (Math.Abs(expected - actual) > tolerance) throw new Exception($"{message}: expected {expected} ± {tolerance} but got {actual}");
    }

    // Rows of 20, 35 and 50 px in turn, and row 100 taller than the view.
    static float Uneven(int i) => i == 100 ? 10_000f : 20f + (i % 3) * 15f;

    /// <summary>A list of 1000 rows in a 400×300 surface with its bar: RowScrollList, or ScrollList given heights.</summary>
    sealed class Lab
    {
        public ScrollPt Pt;
        public readonly BibuiRuntime Runtime = BibuiRuntime.Create();
        readonly Func<int, float> _height;
        public int First, Last;
        public float Bottom;   // where the last row built ends, from the top of the view

        public Lab(ScrollBy by, Func<int, float>? heightOf = null, ScrollPt start = default)
        {
            _height = heightOf ?? (_ => Pitch);
            Pt = start;   // a point kept from before the list was built, as a view state keeps one
            Runtime.SetBuild(() =>
            {
                var panel = Runtime.BoxFromId("panel").Sized(Size.Fill, Size.Fill);
                using (Runtime.Parent(panel))
                {
                    var area = Runtime.BeginParent(Runtime.Row().Sized(Size.Fill, Size.Fill));
                    float built = 0f;
                    if (heightOf is null)
                    {
                        (First, Last) = Runtime.BeginRowScrollList("list", ref Pt, Pitch, Count, by);
                        for (int i = First; i < Last; i++) { Runtime.Box().Sized(Size.Fill, Size.Px(Pitch)); built += Pitch; }
                        Bottom = built - ((Box)Runtime.ParentInScope).ViewOffset.Y;
                        Runtime.EndRowScrollList(ref Pt, Pitch, Count, by);
                    }
                    else
                    {
                        var rows = Runtime.BeginScrollList("list", ref Pt, Count);
                        for (int i = rows.Row; rows.More; i = rows.Row)
                            if (rows.Next(ref Pt, heightOf(i))) { Runtime.Box().Sized(Size.Fill, Size.Px(heightOf(i))); built += heightOf(i); }
                        (First, Last) = (Pt.Idx, Pt.Idx + rows.Built);
                        Bottom = built - ((Box)Runtime.ParentInScope).ViewOffset.Y;
                        Runtime.EndScrollList(ref Pt, rows);
                    }
                    Runtime.Scrollbar("list-bar", ref Pt, Count, First, Last);
                    Runtime.EndParent(area);
                }
                return panel;
            }, ThemeRegistry.Load("bibui-dark"), TestBuild.Window(400, (int)Height, 1f));
            Frame();
            Frame();   // laid out: the view has its height
        }

        public void Frame(params WindowEvent[] events) => Runtime.Step([.. events]);
        public void Wheel(float pixels) => Frame(WindowEvent.Wheel(100f, 100f, 0f, -pixels / 32f));   // down the list when positive
        public void Settle() { for (int f = 0; f < 300; f++) Frame(); }

        /// <summary>Pixels from the top of row 0 to the top of row <paramref name="row"/>, plus <paramref name="px"/>.</summary>
        public double At(int row, float px = 0f)
        {
            double y = px;
            for (int i = 0; i < row; i++) y += _height(i);
            return y;
        }

        public double Target => At(Pt.Idx, Pt.Px);
        public double Shown => At(Pt.Idx, Pt.Px + Pt.Off);   // what is shown at the top of the view
        public double End => At(Count) - Height;   // the top of the last screenful
    }

    public static void Register(Action<string, Action> run)
    {
        run("RowScrollList: the rows in sight and the view's offset follow from the scroll point", () =>
        {
            var list = new Lab(ScrollBy.Pixels);
            list.Pt = new ScrollPt { Idx = 50, Px = 10f };
            list.Frame();
            Eq((50, 50 + 14), (list.First, list.Last), "row 50, part of it above, to the spare row below");
            Near(10f, ((Box)Nodes.FindById(list.Runtime.Root, "list")!).ViewOffset.Y, 0.01f, "offset by the pixels into row 50");
        });

        run("RowScrollList: a list built again, not measured yet, keeps the point it is given, not clamped to a guessed height", () =>
        {
            // Row 980 is within the last screenful of the 300 px view, but a view not laid out yet has no height to
            // find that screenful by: clamped to one it guessed, a list shown again (a page gone back to) would lose
            // its place.
            var list = new Lab(ScrollBy.Pixels, start: new ScrollPt { Idx = 980 });
            Eq((980, 0f), (list.Pt.Idx, list.Pt.Px), "the point kept through its first frames");
            Eq(980, list.First, "row 980 at the top");
        });

        run("ScrollList: a list built again, not measured yet, keeps the point it is given, not clamped to a guessed height", () =>
        {
            var list = new Lab(ScrollBy.Pixels, _ => Pitch, start: new ScrollPt { Idx = 980 });
            Eq((980, 0f), (list.Pt.Idx, list.Pt.Px), "the point kept through its first frames");
            Eq(980, list.First, "row 980 at the top");
        });

        run("RowScrollList: the wheel moves whole rows by rows and pixels by pixels, from the first row to the last", () =>
        {
            var rows = new Lab(ScrollBy.Rows);
            for (int k = 0; k < 40; k++) rows.Wheel(7f);
            rows.Settle();
            Eq((11, 16f), (rows.Pt.Idx, rows.Pt.Px), "by rows, 280 px: 11 rows, 16 px held unseen");
            rows.Wheel(1_000_000f);
            rows.Settle();
            Eq(987, rows.Pt.Idx, "at the end, the last whole row whose screenful reaches the last row");
            Eq(true, rows.Bottom >= Height, "the last row clipped, not a gap left");
            var pixels = new Lab(ScrollBy.Pixels);
            pixels.Wheel(1_000_000f);
            pixels.Settle();
            Near(pixels.End, pixels.Target, 0.01, "by pixels, the last row on the bottom");
            pixels.Wheel(-2_000_000f);
            pixels.Settle();
            Eq((0, 0f), (pixels.Pt.Idx, pixels.Pt.Px), "and back, not above the first row");
        });

        run("ScrollList: the wheel moves the target exactly through rows of their own heights, a tall one too, and what is shown eases there", () =>
        {
            var list = new Lab(ScrollBy.Pixels, Uneven);
            for (int k = 0; k < 40; k++) list.Wheel(7f);
            Near(280, list.Target, 0.01, "40 × 7 px down");
            Eq(true, list.Pt.Off != 0f, "what is shown still easing there");
            list.Wheel(7000f);
            Near(7280, list.Target, 0.01, "a fling of 7,000 px, into the row taller than the view");
            list.Wheel(-6000f);
            list.Settle();
            Near(1280, list.Target, 0.01, "and 6,000 px back up, out of it");
            Near(list.Pt.Px, ((Box)Nodes.FindById(list.Runtime.Root, "list")!).ViewOffset.Y, 0.01, "at rest, shown where the target is");
        });

        run("ScrollList: the end, reached by the wheel or by a target on the last row, is the last row on the bottom", () =>
        {
            var wheel = new Lab(ScrollBy.Pixels, Uneven);
            for (int k = 0; k < 3000 && wheel.Last < Count; k++) wheel.Wheel(32f);
            for (int k = 0; k < 20; k++) wheel.Wheel(32f);
            wheel.Settle();
            Near(wheel.End, wheel.Target, 0.01, "by the wheel, the last screenful, and no further");
            Near(Height, wheel.Bottom, 0.01, "the last row on the bottom");
            var target = new Lab(ScrollBy.Pixels, Uneven);
            target.Pt.Target(Count - 1);
            target.Settle();
            Near(target.End, target.Target, 0.01, "by a target, the same");
        });

        run("ScrollList: rows measured by building them, handed a lower bound until then, reach the view's bottom on every frame", () =>
        {
            // Rows of 30 to 90 px, known only once built and laid out: until then the caller hands in 20 px, no more
            // than any of them. However fast it scrolls, and on its first frame, the list never stops short.
            var runtime = BibuiRuntime.Create();
            var pt = new ScrollPt();
            var measured = new Dictionary<int, float>();
            var builtRows = new List<int>();
            float bottom = 0f;
            runtime.SetBuild(() =>
            {
                var panel = runtime.BoxFromId("panel").Sized(Size.Fill, Size.Fill);
                using (runtime.Parent(panel))
                {
                    var rows = runtime.BeginScrollList("list", ref pt, Count);
                    float built = 0f;
                    builtRows.Clear();
                    for (int i = rows.Row; rows.More; i = rows.Row)
                    {
                        if (!rows.Next(ref pt, measured.TryGetValue(i, out var h) ? h : 20f)) continue;
                        float real = 30f + (i * 7 % 4) * 20f;
                        runtime.BoxFromId("row-" + i).Sized(Size.Fill, Size.Px(real));
                        builtRows.Add(i);
                        built += real;
                    }
                    bottom = built - ((Box)runtime.ParentInScope).ViewOffset.Y;
                    runtime.EndScrollList(ref pt, rows);
                }
                return panel;
            }, ThemeRegistry.Load("bibui-dark"), TestBuild.Window(400, (int)Height, 1f));
            for (int f = 0; f < 150; f++)
            {
                runtime.Step(f < 2 ? [] : [WindowEvent.Wheel(100f, 100f, 0f, -(40f + f % 5 * 60f) / 32f)]);
                foreach (int i in builtRows) measured[i] = Nodes.FindById(runtime.Root, "row-" + i)!.Extent.Y;   // laid out: known from now on
                Eq(true, bottom >= Height - 0.01f, $"frame {f}: the rows built reach the view's bottom ({bottom} of {Height})");
            }
        });

        run("ScrollList: a last row taller than the view can be scrolled to its bottom", () =>
        {
            // A chat's last row is often the answer still coming in, taller than the window: all of it is readable.
            var list = new Lab(ScrollBy.Pixels, i => i == Count - 1 ? 800f : 20f);
            list.Pt = new ScrollPt { Idx = 990 };
            list.Frame();
            for (int k = 0; k < 200; k++) list.Wheel(40f);
            list.Settle();
            Near(Height, list.Bottom, 0.5, "the last row's bottom on the view's bottom");
        });

        run("ScrollList: the wheel up at the top, or past it, leaves the first row on the top and does not move what is shown down", () =>
        {
            var list = new Lab(ScrollBy.Pixels, Uneven);
            var view = (Box)Nodes.FindById(list.Runtime.Root, "list")!;
            for (int k = 0; k < 10; k++)
            {
                list.Wheel(-120f);
                Eq((0, 0f, 0f), (list.Pt.Idx, list.Pt.Px, list.Pt.Off), $"wheel {k + 1} up at the top: nothing moves");
                Near(0, view.ViewOffset.Y, 0.01, "the first row on the top");
            }
            list.Wheel(200f);
            list.Settle();
            double shown = list.Shown;
            for (int k = 0; k < 12; k++)
            {
                list.Wheel(-120f);   // a notch a frame, past the top
                Eq(true, list.Shown <= shown + 0.01, $"wheel {k + 1} up past the top: what is shown moves up, never down ({shown} to {list.Shown})");
                shown = list.Shown;
            }
            list.Frame();
            Eq((0, 0f), (list.Pt.Idx, list.Pt.Px), "the target is the top");
            list.Settle();
            Near(0, view.ViewOffset.Y, 0.01, "at rest, on the top");
        });

        run("ScrollList: rows of one height scroll as RowScrollList's do by pixels", () =>
        {
            var rows = new Lab(ScrollBy.Pixels);
            var heights = new Lab(ScrollBy.Pixels, _ => Pitch);
            foreach (float px in new[] { 30f, 700f, -125f, 4000f, -2200f })
            {
                rows.Wheel(px);
                heights.Wheel(px);
                rows.Settle();
                heights.Settle();
                Near(rows.Target, heights.Target, 0.01, $"the same place after {px} px");
                Eq(rows.First, heights.First, "the same row at the top");
            }
        });

        run("Scrollbar: a press on the lane shows the row under it; a press on the thumb moves nothing until it drags", () =>
        {
            var list = new Lab(ScrollBy.Pixels, Uneven);
            var lane = (Box)Nodes.FindById(list.Runtime.Root, "list-bar")!;
            float x = lane.Rect.X + lane.Extent.X / 2f;
            list.Frame(WindowEvent.Mouse(WindowEventKind.MouseDown, x, lane.Rect.Y + 150f, MouseButton.Left));
            list.Frame(WindowEvent.Mouse(WindowEventKind.MouseUp, x, lane.Rect.Y + 150f, MouseButton.Left));
            list.Frame();
            var thumb = (Box)Nodes.FindById(list.Runtime.Root, "list-bar-thumb")!;
            Near(150f, thumb.Rect.Y - lane.Rect.Y + thumb.Extent.Y / 2f, 1f, "the thumb's centre at the press");
            int idx = list.Pt.Idx;
            float y = thumb.Rect.Y + 3f;   // near its top edge, not its centre
            list.Frame(WindowEvent.Mouse(WindowEventKind.MouseDown, x, y, MouseButton.Left));
            list.Frame();
            Eq(idx, list.Pt.Idx, "pressed on the thumb and held, not moved");
            list.Frame(WindowEvent.Mouse(WindowEventKind.MouseMove, x, y + 60f, MouseButton.Left));
            Eq(true, list.Pt.Idx > idx, "dragged down, the list follows");
        });
    }
}

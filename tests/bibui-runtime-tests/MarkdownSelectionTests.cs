using Bibui.Core;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Core.TextEdit;

/// <summary>
/// The Markdown viewer given a selection: what a drag, a double and a triple
/// press select, what Ctrl+A and Ctrl+C copy, and that a viewer with nothing
/// selected draws what one without a selection does.
/// </summary>
static class MarkdownSelectionTests
{
    private const string Sample =
        "# Title\n"
        + "\n"
        + "First paragraph with **bold** and `code`, long enough to wrap at this width.\n"
        + "\n"
        + "- one\n"
        + "- two\n"
        + "\n"
        + "```\n"
        + "code line 1\n"
        + "code line 2\n"
        + "```\n"
        + "\n"
        + "| a | b |\n"
        + "|---|---|\n"
        + "| 1 | 2 |\n"
        + "\n"
        + "> quoted\n";

    // The plain text of Sample, written out by hand: lines of a paragraph
    // joined by the space the wrap took, list items and code lines by a line
    // break, blocks by a blank line, cells by a tab.
    private const string SamplePlain =
        "Title\n\n"
        + "First paragraph with bold and code, long enough to wrap at this width.\n\n"
        + "one\ntwo\n\n"
        + "code line 1\ncode line 2\n\n"
        + "a\tb\n1\t2\n\n"
        + "quoted";

    private const float Width = 220f;

    private sealed class Viewer
    {
        public required BibuiRuntime Runtime;
        public required TextEditState Edit;
        public MarkdownWidget Last;
        public string Copied = "";
        public CursorShape Shape;
    }

    public static void Register(Action<string, Action> run)
    {
        run("Markdown selection: Ctrl+A and Ctrl+C copy the document as plain text, in reading order", () =>
        {
            var viewer = Show(Sample);
            Press(viewer, Row(viewer, 0).Rect.X + 1f, Middle(Row(viewer, 0)), 1);
            Keys(viewer, Key.A, Key.C);
            Equal(SamplePlain, viewer.Copied, "the copied text");
            // A row a line: the title, two list items, two code lines, four cells and the quote, and the paragraph's.
            IsTrue(Rows(viewer).Count > 11, "the paragraph should wrap at this width, so its lines are joined by a space");
        });

        run("Markdown selection: a drag from one paragraph into the next selects across them", () =>
        {
            var viewer = Show("Alpha beta gamma.\n\nDelta epsilon.");
            UiNode first = Row(viewer, 0), second = Row(viewer, 1);
            Press(viewer, first.Rect.X + 1f, Middle(first), 1, hold: true);
            Drag(viewer, second.Rect.X + RightEdge(second) - 1f, Middle(second));
            Keys(viewer, Key.C);
            Equal("Alpha beta gamma.\n\nDelta epsilon.", viewer.Copied, "the copied text");
        });

        run("Markdown selection: a double press selects a word, a triple press its paragraph", () =>
        {
            var viewer = Show("One two three.\n\nFour five.");
            var two = TextOf(viewer, "One two three.");
            float x = two.Rect.X + two.Extent.X / 2f, y = two.Rect.Y + two.Extent.Y / 2f;
            Press(viewer, x, y, 1);
            Press(viewer, x, y, 2);
            Keys(viewer, Key.C);
            Equal("two", viewer.Copied, "a double press");
            Press(viewer, x, y, 3);
            Keys(viewer, Key.C);
            Equal("One two three.", viewer.Copied, "a triple press");
        });

        run("Markdown selection: a press on a link is the link's, and leaves the selection alone", () =>
        {
            var viewer = Show("Go to [the docs](https://example.com/docs) now.");
            Press(viewer, Row(viewer, 0).Rect.X + 1f, Middle(Row(viewer, 0)), 1);
            Keys(viewer, Key.A);
            int cursor = viewer.Edit.Cursor, mark = viewer.Edit.Mark;
            var link = viewer.Runtime.FindById("md/0") ?? throw new Exception("the link was not built");
            Press(viewer, link.Rect.X + link.Extent.X / 2f, link.Rect.Y + link.Extent.Y / 2f, 1);
            Equal("https://example.com/docs", viewer.Last.ClickedLink, "the clicked link");
            Equal((cursor, mark), (viewer.Edit.Cursor, viewer.Edit.Mark), "the selection");
        });

        run("Markdown selection: the pointer is an I-beam over its text, as over a text field, and not over a link or an unselectable viewer", () =>
        {
            var viewer = Show("Go to [the docs](https://example.com/docs) now.");
            var row = Row(viewer, 0);
            var link = viewer.Runtime.FindById("md/0") ?? throw new Exception("the link was not built");
            Move(viewer, row.Rect.X + 1f, Middle(row));
            Equal(CursorShape.Text, viewer.Shape, "over the text");
            Move(viewer, link.Rect.X + link.Extent.X / 2f, link.Rect.Y + link.Extent.Y / 2f);
            Equal(CursorShape.Default, viewer.Shape, "over the link");

            var plain = Show("Go to [the docs](https://example.com/docs) now.", selectable: false);
            var text = TextOf(plain, "Go to ");
            Move(plain, text.Rect.X + 1f, text.Rect.Y + text.Extent.Y / 2f);
            Equal(CursorShape.Default, plain.Shape, "over an unselectable viewer's text");
        });

        run("Markdown selection: with nothing selected the viewer draws what it draws without a selection", () =>
        {
            foreach (string source in new[] { Sample, MarkdownTests.TableSample })
            {
                var plain = Show(source, selectable: false).Runtime.LastFrame();
                var selectable = Show(source).Runtime.LastFrame();
                IsTrue(plain.RawBgraBytes.AsSpan().SequenceEqual(selectable.RawBgraBytes), "the frames differ");
            }
        });

        run("Markdown selection: the selection is drawn behind its text, and only there", () =>
        {
            var viewer = Show(Sample);
            var before = viewer.Runtime.LastFrame();
            string shown = string.Concat(Texts(viewer));
            Press(viewer, Row(viewer, 0).Rect.X + 1f, Middle(Row(viewer, 0)), 1);
            Keys(viewer, Key.A);
            var after = viewer.Runtime.Frame();
            IsTrue(!before.RawBgraBytes.AsSpan().SequenceEqual(after.RawBgraBytes), "the highlight should show");
            Equal(shown, string.Concat(Texts(viewer)), "the texts, split or not");
            Equal(Pieces(viewer), Highlighted(viewer).Count, "every piece of text on the highlight");
        });

        run("Markdown selection: a steady frame of a selected viewer allocates what an unselected one does", () =>
        {
            var text = string.Concat(Enumerable.Repeat("## Section\n\nSome *text* with `code` and a [link](https://x.dev).\n\n- one\n- two\n\n", 20));
            long plain = SteadyFrame(Show(text, selectable: false));
            var viewer = Show(text);
            Press(viewer, Row(viewer, 0).Rect.X + 1f, Middle(Row(viewer, 0)), 1);
            Keys(viewer, Key.A);
            long selected = SteadyFrame(viewer);
            IsTrue(selected <= plain, $"a selected viewer's frame allocated {selected} bytes, an unselected one's {plain}");
        });
    }

    private static Viewer Show(string markdown, bool selectable = true)
    {
        var source = BibuiStr.FromStrLit(markdown);
        var viewer = new Viewer { Runtime = BibuiRuntime.Create(), Edit = new TextEditState() };
        var runtime = viewer.Runtime;
        runtime.OS.SetClipboardText = t => viewer.Copied = new string(t);
        runtime.OS.SetCursor = s => viewer.Shape = s;
        runtime.SetBuild(() => runtime.Into(runtime.Column().Sized(Size.Fill, Size.Fill),
                () => viewer.Last = runtime.Markdown("md", source, Width, selection: selectable ? viewer.Edit : null)),
            TestBuild.Window((int)Width + 40, 900, 1f));
        runtime.Step();
        runtime.Step();
        return viewer;
    }

    private static void Press(Viewer viewer, float x, float y, int streak, bool hold = false)
    {
        var runtime = viewer.Runtime;
        runtime.ProcessEvent(new BibUiEvent { Kind = BibUiEventKind.MouseMove, X = x, Y = y });
        runtime.ProcessEvent(new BibUiEvent { Kind = BibUiEventKind.MouseDown, Button = MouseButton.Left, X = x, Y = y, ClickCount = streak });
        runtime.Step();
        if (hold) return;
        runtime.ProcessEvent(new BibUiEvent { Kind = BibUiEventKind.MouseUp, Button = MouseButton.Left, X = x, Y = y });
        runtime.Step();
    }

    private static void Move(Viewer viewer, float x, float y)
    {
        viewer.Runtime.ProcessEvent(new BibUiEvent { Kind = BibUiEventKind.MouseMove, X = x, Y = y });
        viewer.Runtime.Step();
    }

    private static void Drag(Viewer viewer, float x, float y)
    {
        var runtime = viewer.Runtime;
        runtime.ProcessEvent(new BibUiEvent { Kind = BibUiEventKind.MouseMove, X = x, Y = y });
        runtime.Step();
        runtime.ProcessEvent(new BibUiEvent { Kind = BibUiEventKind.MouseUp, Button = MouseButton.Left, X = x, Y = y });
        runtime.Step();
    }

    // Each with Ctrl held, as the window sends them.
    private static void Keys(Viewer viewer, params Key[] keys)
    {
        foreach (var key in keys)
        {
            viewer.Runtime.Step([WindowEvent.KeyPress(key, KeyModifiers.Ctrl)]);
            viewer.Runtime.Step();
        }
    }

    private static long SteadyFrame(Viewer viewer)
    {
        viewer.Runtime.Step();
        viewer.Runtime.Step();
        long before = GC.GetAllocatedBytesForCurrentThread();
        viewer.Runtime.Step();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    // The viewer's rows, in reading order: its lines and code lines.
    private static List<UiNode> Rows(Viewer viewer)
    {
        var rows = new List<UiNode>();
        for (int k = 0; viewer.Runtime.FindById($"md/s{k}") is { } row; k++) rows.Add(row);
        return rows;
    }

    private static UiNode Row(Viewer viewer, int k) =>
        viewer.Runtime.FindById($"md/s{k}") ?? throw new Exception($"no row {k}");

    private static float Middle(UiNode node) => node.Rect.Y + node.Extent.Y / 2f;

    // How far right a row's text goes, from the row's left edge.
    private static float RightEdge(UiNode row) =>
        Descendants(row).OfType<Text>().Max(t => t.Rect.X + t.Extent.X) - row.Rect.X;

    private static Text TextOf(Viewer viewer, string content) =>
        Descendants(viewer.Runtime.FindById("md")!).OfType<Text>().FirstOrDefault(t => t.Content.SequenceEqual(content))
        ?? throw new Exception($"no text \"{content}\"");

    private static List<string> Texts(Viewer viewer) =>
        Descendants(viewer.Runtime.FindById("md")!).OfType<Text>().Select(t => new string(t.Content)).ToList();

    // The texts with letters in them: the pieces the selection covers.
    private static int Pieces(Viewer viewer) =>
        Descendants(viewer.Runtime.FindById("md")!).OfType<Text>().Count(t => t.Content.ContainsAnyExcept(' '));

    private static List<Text> Highlighted(Viewer viewer) =>
        Descendants(viewer.Runtime.FindById("md")!).OfType<Box>()
            .Where(b => b.Style.BackgroundColor is { } color && color.Equals(Bibui.Core.Runtime.TextField.Highlight))
            .SelectMany(b => Descendants(b).OfType<Text>())
            .Where(t => t.Content.ContainsAnyExcept(' '))
            .ToList();

    private static IEnumerable<UiNode> Descendants(UiNode node)
    {
        for (var child = node.FirstChild; child is not null; child = child.Next == child ? null : child.Next)
        {
            yield return child;
            foreach (var deeper in Descendants(child)) yield return deeper;
        }
    }

    private static void IsTrue(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }

    private static void Equal<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{what}: expected {Quote(expected)}, got {Quote(actual)}");
    }

    private static string Quote<T>(T value) => value is string s ? "\"" + s.Replace("\n", "\\n").Replace("\t", "\\t") + "\"" : $"{value}";
}

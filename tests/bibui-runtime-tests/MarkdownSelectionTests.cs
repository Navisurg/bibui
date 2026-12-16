using Bibui.Core;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Core.TextEdit;
using static MarkdownTests;

/// <summary>
/// The Markdown viewer given an edit state (#107): what a person selects and
/// copies out of it, and that with nothing selected it draws as the viewer
/// without one does.
/// </summary>
static class MarkdownSelectionTests
{
    private const string Sample =
        "# Notes\n\nAlpha beta gamma.\n\nDelta epsilon.\n\nGo to [the docs](https://x.dev) now.\n\n"
        + "- one\n- two\n\n```\ncode 1\ncode 2\n```\n\n| a | b |\n|---|---|\n| 1 | 2 |\n\n> quoted\n\n"
        + "A last paragraph, long enough that it has to wrap at this width.\n";

    // Sample's plain text, written out: blocks apart by a blank line, list
    // items and code lines by a line break, cells by a tab, wrapped lines by
    // the space the wrap took.
    private const string SamplePlain =
        "Notes\n\nAlpha beta gamma.\n\nDelta epsilon.\n\nGo to the docs now.\n\n"
        + "one\ntwo\n\ncode 1\ncode 2\n\na\tb\n1\t2\n\nquoted\n\n"
        + "A last paragraph, long enough that it has to wrap at this width.";

    private const float Width = 220f;

    public static void Register(Action<string, Action> run)
    {
        run("Markdown selection: drag, words, paragraphs, shift, Ctrl+A and Ctrl+C, links and focus, as a person uses them", () =>
        {
            var runtime = BibuiRuntime.Create();
            var source = BibuiStr.FromStrLit(Sample);
            var edit = new TextEditState();
            string copied = "";
            var shape = CursorShape.Default;
            string? clicked = null;
            runtime.OS.SetClipboardText = t => copied = new string(t);
            runtime.OS.SetCursor = s => shape = s;
            runtime.SetBuild(() => runtime.Into(runtime.Column().Sized(Size.Fill, Size.Fill), () =>
            {
                if (runtime.Markdown("md", source, edit, width: Width).ClickedLink is { } url) clicked = url;
            }), TestBuild.Window((int)Width + 40, 900, 1f));
            runtime.Step();
            runtime.Step();

            // Where a text was laid out, found by what it says before anything is
            // selected: the texts are made again each frame, split at the selection.
            (float Left, float Right, float Y) Of(string start)
            {
                var t = Descendants(runtime.FindById("md")!).OfType<Text>().First(t => t.Content.StartsWith(start));
                return (t.Rect.X, t.Rect.X + t.Extent.X, t.Rect.Y + t.Extent.Y / 2f);
            }
            void Mouse(BibUiEventKind kind, float x, float y, int count = 1, KeyModifiers mods = default)
            {
                runtime.ProcessEvent(new BibUiEvent
                    { Kind = kind, Button = MouseButton.Left, X = x, Y = y, ClickCount = count, Modifiers = mods });
                runtime.Step();
            }
            void Click(float x, float y, int count = 1, KeyModifiers mods = default)
            {
                Mouse(BibUiEventKind.MouseMove, x, y);
                Mouse(BibUiEventKind.MouseDown, x, y, count, mods);
                Mouse(BibUiEventKind.MouseUp, x, y);
            }
            void Key(Key key, KeyModifiers mods = KeyModifiers.Ctrl)
            {
                runtime.Step([WindowEvent.KeyPress(key, mods)]);
                runtime.Step();
            }
            string Copy() { Key(Bibui.Core.Key.C); return copied; }

            var (alpha, delta, now) = (Of("Alpha beta gamma."), Of("Delta epsilon."), Of(" now."));
            var (link, wrapped) = (Of("the docs"), Of("A last"));
            Mouse(BibUiEventKind.MouseMove, alpha.Left + 1f, alpha.Y);
            Equal(CursorShape.Text, shape, "the pointer over text");
            Mouse(BibUiEventKind.MouseDown, alpha.Left + 1f, alpha.Y);
            Mouse(BibUiEventKind.MouseMove, delta.Right - 1f, delta.Y);
            Mouse(BibUiEventKind.MouseUp, delta.Right - 1f, delta.Y);
            Equal("Alpha beta gamma.\n\nDelta epsilon.", Copy(), "a drag across two paragraphs");

            Click(now.Right - 1f, now.Y, mods: KeyModifiers.Shift);
            Equal("Alpha beta gamma.\n\nDelta epsilon.\n\nGo to the docs now.", Copy(), "shift extends it");

            Click(delta.Left + 2f, delta.Y, 2);
            Equal("Delta", Copy(), "a double press at a word's start takes that word");

            float inEpsilon = delta.Left + (delta.Right - delta.Left) * 0.75f;
            Mouse(BibUiEventKind.MouseDown, alpha.Left + 2f, alpha.Y, 2);
            Mouse(BibUiEventKind.MouseMove, inEpsilon, delta.Y);
            Mouse(BibUiEventKind.MouseUp, inEpsilon, delta.Y);
            Equal("Alpha beta gamma.\n\nDelta epsilon.", Copy(), "a double press dragged goes by whole words");

            Click(wrapped.Left + 2f, wrapped.Y, 3);
            Equal("A last paragraph, long enough that it has to wrap at this width.", Copy(), "a triple press");

            Key(Bibui.Core.Key.A);
            Equal(SamplePlain, Copy(), "Ctrl+A, Ctrl+C");
            var focused = runtime.Frame();
            Key(Bibui.Core.Key.Escape, KeyModifiers.None);
            MarkdownTests.IsTrue(!runtime.IsFocused("md"), "Escape gives focus up");
            MarkdownTests.IsTrue(!focused.RawBgraBytes.AsSpan().SequenceEqual(runtime.Frame().RawBgraBytes),
                "without focus the highlight is dimmer");

            Mouse(BibUiEventKind.MouseMove, link.Left + 2f, link.Y);
            Equal(CursorShape.Default, shape, "the pointer over a link");
            Click(link.Left + 2f, link.Y);
            Equal("https://x.dev", clicked, "a press on a link is the link's");
            Equal((SamplePlain.Length, 0), (edit.Cursor, edit.Mark), "and leaves the selection alone");
        });

        run("Markdown selection: with nothing selected it draws as the viewer without an edit state", () =>
        {
            foreach (string markdown in new[] { Sample, TableSample })
            {
                var plain = Frame(markdown, null);
                MarkdownTests.IsTrue(plain.AsSpan().SequenceEqual(Frame(markdown, new TextEditState())), "the frames differ");
            }
        });
    }

    private static byte[] Frame(string markdown, TextEditState? edit)
    {
        var runtime = BibuiRuntime.Create();
        var source = BibuiStr.FromStrLit(markdown);
        runtime.SetBuild(() => runtime.Into(runtime.Column().Sized(Size.Fill, Size.Fill), () =>
        {
            if (edit is null) runtime.Markdown("md", source, width: Width);
            else runtime.Markdown("md", source, edit, width: Width);
        }), TestBuild.Window((int)Width + 40, 900, 1f));
        runtime.Step();
        runtime.Step();
        return runtime.LastFrame().RawBgraBytes;
    }
}

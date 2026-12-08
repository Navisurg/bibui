using Bibui.Core;
using Bibui.Core.Runtime;
using Bibui.Text;

namespace BibuiBench;

/// <summary>The text scenes, from #144's benchmark, and one of paths. Each is one case of <see cref="Scenes.Build"/>.</summary>
internal enum SceneKind
{
    /// <summary>A large text streamed through a view: a new page of lines every frame, to the end.</summary>
    Throughput,
    /// <summary>One long paragraph, wrapped at the view's width.</summary>
    LongLine,
    /// <summary>Many short lines: columns of one-word texts.</summary>
    ShortLines,
    /// <summary>A colour and a weight change on every character: a styled field whose every char is a range.</summary>
    Styled,
    /// <summary>Combining marks, right-to-left text, emoji, wide glyphs.</summary>
    Unicode,
    /// <summary>A page of steady text and a counter that changes every frame.</summary>
    Changing,
    /// <summary>A page of text at a size no frame before it used: every glyph is new.</summary>
    ColdAtlas,
    /// <summary>
    /// Paths (#144, section 9): a grid of icons, as a toolbar or a list shows
    /// them, unchanged from frame to frame, and three spinners, whose arcs
    /// are new paths every frame.
    /// </summary>
    Paths,
    /// <summary>Not text: a page of text under four panels of frosted glass (backdrop blur), one of them faded (an opacity layer), moving a pixel a frame.</summary>
    Blur,
}

/// <summary>
/// What the scenes draw, made once before a run: the streamed text and the
/// fixed pages. Nothing here changes while frames are measured, except the
/// styled field's ranges, which the field moves and are copied back each frame.
/// </summary>
internal sealed class BenchData
{
    // The streamed text: one char array, and where each line starts (and the end, last).
    public char[] Stream = [];
    public int[] LineStarts = [];
    public string Paragraph = "";
    public string[] Words = [];
    public string[] Page = [];
    public string[] UnicodeLines = [];
    public BibuiStr StyledText = new(16);
    public StyledTextState StyledState = new();
    public TextStyleRange[] StyledRanges = [], StyledWork = [];

    // A fixed vocabulary, so the stream's glyphs are a realistic set and its lines differ.
    private static readonly string[] Vocabulary =
    [
        "the", "frame", "glyph", "atlas", "render", "layout", "buffer", "shader", "vertex", "draw", "text", "line",
        "width", "height", "0x7f3a", "error:", "warning", "info", "=>", "{", "}", "(i", "+=", "1);", "return", "null",
        "Wayland", "compositor", "surface", "commit", "12.5ms", "[ok]", "fn", "let", "x", "y", "size_t", "#include",
        "quick", "brown", "fox", "jumps", "over", "lazy", "dog", "Ångström", "naïve", "café", "über", "Привет", "Ωμέγα",
    ];

    public static BenchData Make(int streamBytes)
    {
        var d = new BenchData();
        var rng = new Random(144);
        // The stream: streamBytes chars (nearly all ASCII, so about as many bytes of UTF-8), in lines of 0 to ~110 chars, words from the vocabulary.
        var chars = new List<char>(streamBytes / 2 + 256);
        var starts = new List<int>();
        while (chars.Count < streamBytes)
        {
            starts.Add(chars.Count);
            int target = rng.Next(0, 110);
            int at = chars.Count;
            while (chars.Count - at < target)
            {
                if (chars.Count > at) chars.Add(' ');
                chars.AddRange(Vocabulary[rng.Next(Vocabulary.Length)]);
            }
        }
        starts.Add(chars.Count);
        d.Stream = chars.ToArray();
        d.LineStarts = starts.ToArray();

        var paragraph = new System.Text.StringBuilder();
        while (paragraph.Length < 12_000) paragraph.Append(Vocabulary[rng.Next(Vocabulary.Length)]).Append(' ');
        d.Paragraph = paragraph.ToString();

        d.Words = new string[8 * 48];
        for (int i = 0; i < d.Words.Length; i++) d.Words[i] = Vocabulary[rng.Next(Vocabulary.Length)];

        d.Page = new string[36];
        for (int i = 0; i < d.Page.Length; i++)
            d.Page[i] = new string(d.Stream, d.LineStarts[i * 7], d.LineStarts[i * 7 + 1] - d.LineStarts[i * 7]);

        d.UnicodeLines =
        [
            "Combining: é à́̂ ȫ Z̵̡a̶̛l̷g̸o̴ Tiếng Việt có dấu",
            "Right to left: مرحبا بالعالم — שלום עולם — mixed 123 עם מספרים and English",
            "Emoji: 👍 👍🏽 👨‍👩‍👧‍👦 🇩🇰 🇯🇵 ❤️ 🧪 🚀 1️⃣ ✔️ 🙂 🐧",
            "Wide: 漢字 かな カナ 한국어 中文排版 ＡＢＣ　全角",
            "Scripts: नमस्ते दुनिया · สวัสดีชาวโลก · Γειά σου Κόσμε · Здравствуй, мир",
            "Mixed: Grüße, 你好, مرحبا, 👋🏼, naïve café, ﬁ ﬂ ligatures, x² ½ ∑ ∫ √ ≠ ≤",
        ];

        // Code-like text, every char its own range: a colour from six, and every other char bold.
        var lines = new System.Text.StringBuilder();
        for (int i = 0; i < 20; i++) lines.Append("for (int i = 0; i < glyphs.Length; i++) total += Advance(glyphs[i]) * scale;\n");
        string code = lines.ToString();
        d.StyledText = BibuiStr.FromStrLit(code);
        UiColor[] colors = [UiColor.Hex("#E06C75"), UiColor.Hex("#98C379"), UiColor.Hex("#E5C07B"), UiColor.Hex("#61AFEF"), UiColor.Hex("#C678DD"), UiColor.Hex("#56B6C2")];
        d.StyledRanges = new TextStyleRange[code.Length];
        for (int i = 0; i < code.Length; i++)
            d.StyledRanges[i] = new TextStyleRange(i, 1, colors[i % colors.Length], (i & 1) == 0 ? FontWeight.Bold : FontWeight.Regular);
        d.StyledWork = new TextStyleRange[code.Length];
        return d;
    }
}

internal static class Scenes
{
    public const float TextPx = 13f;

    // The paths scene's icons: the registry's, stroked as an app shows them.
    private static readonly string[] Icons =
    [
        "chevron-down", "plus", "minus", "x", "check", "trash", "edit", "pencil", "copy", "save", "upload", "download",
        "search", "play", "pause", "stop", "skip-forward", "skip-back", "settings", "sliders", "user", "users", "log-out",
        "log-in", "home", "menu", "more-horizontal", "more-vertical", "external-link", "link", "filter", "refresh-cw",
        "alert-circle", "info", "check-circle", "eye", "eye-off", "camera", "image",
    ];
    public const int StreamLinesPerFrame = 40;

    /// <summary>The frames a scene measures by default; the throughput scene measures until its text is shown.</summary>
    public static int FramesFor(SceneKind kind, BenchData d, int frames, int warmup) => kind switch
    {
        SceneKind.Throughput => (d.LineStarts.Length - 1) / StreamLinesPerFrame - warmup,
        SceneKind.ColdAtlas => Math.Min(frames, 300),
        _ => frames,
    };

    /// <summary>
    /// Frame <paramref name="frame"/> of a scene (warm-up frames count from 0
    /// too, so every frame of a run is distinct where the scene changes),
    /// between the runtime's BeginBuild and EndBuild.
    /// </summary>
    public static void Build(SceneKind kind, BibuiRuntime r, BenchData d, int frame)
    {
        var page = r.BeginParent(r.Column().Sized(Size.Fill, Size.Fill));
        page.Style = new Style { Padding = EdgeInsets.All(12f), BackgroundColor = UiColor.Background };
        switch (kind)
        {
            case SceneKind.Throughput:
            {
                int first = frame * StreamLinesPerFrame;
                for (int i = first; i < first + StreamLinesPerFrame && i + 1 < d.LineStarts.Length; i++)
                    r.Text(d.Stream.AsSpan(d.LineStarts[i], d.LineStarts[i + 1] - d.LineStarts[i]), FontSize.Px(TextPx));
                break;
            }
            case SceneKind.LongLine:
            {
                var font = r.FontInScope(FontSize.Px(TextPx));
                var style = TextLayer.StyleFromFont(r.Fonts, font, font.Scale);
                float width = r.SurfaceWidth - 24f;
                foreach (var line in TextLayer.LinesFromText(r.Fonts, d.Paragraph, style, font.Scale, width, TextWrap.Words))
                    r.Text(d.Paragraph.AsSpan(line.Start, line.End - line.Start), FontSize.Px(TextPx));
                break;
            }
            case SceneKind.ShortLines:
            {
                var row = r.BeginParent(r.Row().Sized(Size.Fill, Size.Fill));
                for (int c = 0; c < 8; c++)
                {
                    var column = r.BeginParent(r.Column().Sized(Size.Px(150f), Size.Fill));
                    for (int i = 0; i < 48; i++) r.Text(d.Words[c * 48 + i], FontSize.Px(TextPx));
                    r.EndParent(column);
                }
                r.EndParent(row);
                break;
            }
            case SceneKind.Styled:
            {
                d.StyledRanges.CopyTo(d.StyledWork, 0);
                var field = r.BeginParent(r.Column().Sized(Size.Fill, Size.Fill));
                using (r.FontSize(FontSize.Px(TextPx)))
                {
                    r.BeginSizeY(Size.Fill);
                    r.StyledTextField("styled", d.StyledText, d.StyledState, d.StyledWork);
                    r.EndSizeY();
                }
                r.EndParent(field);
                break;
            }
            case SceneKind.Unicode:
                for (int i = 0; i < 30; i++) r.Text(d.UnicodeLines[i % d.UnicodeLines.Length], FontSize.Px(15f));
                break;
            case SceneKind.Changing:
            {
                Span<char> counter = stackalloc char[32];
                "frame ".AsSpan().CopyTo(counter);
                frame.TryFormat(counter[6..], out int n);
                r.Text(counter[..(6 + n)], FontSize.Px(20f), weight: FontWeight.Bold);
                for (int i = 0; i < d.Page.Length; i++) r.Text(d.Page[i], FontSize.Px(TextPx));
                break;
            }
            case SceneKind.Paths:
            {
                for (int row = 0; row < 12; row++)
                {
                    var line = r.BeginParent(r.Row().Sized(Size.Fill, Size.Fit));
                    for (int i = 0; i < 40; i++) r.Icon(Icons[(row * 40 + i) % Icons.Length], 20f);
                    r.EndParent(line);
                }
                var spinners = r.BeginParent(r.Row().Sized(Size.Fill, Size.Fit));
                for (int i = 0; i < 3; i++) r.Spinner(24f + 8f * i);
                r.EndParent(spinners);
                break;
            }
            case SceneKind.ColdAtlas:
            {
                // A size no earlier frame drew: 1/16 px apart, so every strike, and every glyph, is new.
                float px = 9f + frame / 16f;
                for (int i = 0; i < 12; i++) r.Text(d.Page[i], FontSize.Px(px));
                break;
            }
            case SceneKind.Blur:
            {
                for (int i = 0; i < d.Page.Length; i++) r.Text(d.Page[i], FontSize.Px(TextPx));
                for (int k = 0; k < 4; k++)
                {
                    var glass = r.BeginParent(r.Column().Sized(Size.Px(280f), Size.Px(160f)));
                    (glass.FloatingX, glass.FloatingY) = (true, true);
                    glass.FixedPosition = new System.Numerics.Vector2(40f + k * 300f + frame % 40, 80f + (k & 1) * 280f);
                    glass.Style = new Style
                    {
                        BackdropBlur = 10f, BackgroundColor = "#0A0E2499", CornerRadius = 12f, Padding = EdgeInsets.All(12f),
                        Opacity = k == 3 ? 0.7f : 1f,
                    };
                    r.Text("Frosted glass", FontSize.Px(TextPx));
                    r.EndParent(glass);
                }
                break;
            }
        }
        r.EndParent(page);
    }
}

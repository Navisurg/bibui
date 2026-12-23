using System.Numerics;
using System.Runtime.InteropServices;
using Bibui.Core;
using Bibui.Core.Theming;
using Bibui.Models;

/// <summary>
/// The tree read into the app's types, at the top of every frame, before the build: the context, the theme (and the
/// runtime's theme made from it), the panels, and each panel's view state. Nothing here writes the tree.
/// </summary>
static class Read
{
    /// <summary>The context commands pushed with no scope run in: the panel under floating that carries selected; none when no panel does.</summary>
    public static Context ContextFromModelNode(ModelTree tree)
    {
        var floating = tree.Child(tree.Root, "floating");
        foreach (var panel in tree.Children(floating, "panel"))
            if (tree.Child(panel, "selected") is not null) return new Context { Panel = panel.Id };
        return default;
    }

    /// <summary>
    /// theme's children as a Theme. Each value says here how it is read, and what it is when missing: a value that
    /// does not read is the zero its parse gives (a colour transparent black), and a size is kept to its slider's range.
    /// </summary>
    public static Theme ThemeFromModelNode(ModelTree tree)
    {
        var node = tree.Child(tree.Root, "theme");
        var theme = new Theme();

        // background: a colour, #rrggbbaa; #14141aff when missing
        string background = tree.ValueOfChild(node, "background");
        theme.Background = UiColorFromRgba(background.Length == 0 ? 0x14141affu : Parse.U32HexFromString(background));

        // surface: a colour; #1c1c24ff when missing
        string surface = tree.ValueOfChild(node, "surface");
        theme.Surface = UiColorFromRgba(surface.Length == 0 ? 0x1c1c24ffu : Parse.U32HexFromString(surface));

        // text: a colour; #e6e6eaff when missing
        string text = tree.ValueOfChild(node, "text");
        theme.Text = UiColorFromRgba(text.Length == 0 ? 0xe6e6eaffu : Parse.U32HexFromString(text));

        // text_weak: a colour; #9a9aa6ff when missing
        string textWeak = tree.ValueOfChild(node, "text_weak");
        theme.TextWeak = UiColorFromRgba(textWeak.Length == 0 ? 0x9a9aa6ffu : Parse.U32HexFromString(textWeak));

        // hot: a colour; #2a2a36ff when missing
        string hot = tree.ValueOfChild(node, "hot");
        theme.Hot = UiColorFromRgba(hot.Length == 0 ? 0x2a2a36ffu : Parse.U32HexFromString(hot));

        // active: a colour; #3b82f6ff when missing
        string active = tree.ValueOfChild(node, "active");
        theme.Active = UiColorFromRgba(active.Length == 0 ? 0x3b82f6ffu : Parse.U32HexFromString(active));

        // font: a family's name, as written; Inter, the one built in, when missing. A family nobody registered is drawn in Inter.
        string font = tree.ValueOfChild(node, "font");
        theme.Font = font.Length == 0 ? "Inter" : font;

        // font_size: a number, 8 to 24; 13 when missing
        string fontSize = tree.ValueOfChild(node, "font_size");
        theme.FontSize = fontSize.Length == 0 ? 13f : Math.Clamp((float)Parse.DoubleFromString(fontSize), 8f, 24f);

        // heading_size: a number, 12 to 48; 20 when missing
        string headingSize = tree.ValueOfChild(node, "heading_size");
        theme.HeadingSize = headingSize.Length == 0 ? 20f : Math.Clamp((float)Parse.DoubleFromString(headingSize), 12f, 48f);

        // radius: a number, 0 to 20; 6 when missing
        string radius = tree.ValueOfChild(node, "radius");
        theme.Radius = radius.Length == 0 ? 6f : Math.Clamp((float)Parse.DoubleFromString(radius), 0f, 20f);

        return theme;
    }

    /// <summary>
    /// The runtime's theme made from <paramref name="theme"/>: bibui-dark with each value put where bibui's components
    /// read it. Made only when the theme changed (it allocates a theme's worth of objects and strings).
    /// </summary>
    public static ThemeTokens ThemeTokensFromTheme(in Theme theme)
    {
        var basis = ThemeLoader.BibuiDark();
        var colors = basis.Colors;

        // A colour token is a hex string; each of ours is a literal, so it resolves without the tokens.
        string background = theme.Background.Resolve(colors);
        string surface = theme.Surface.Resolve(colors);
        string text = theme.Text.Resolve(colors);
        string textWeak = theme.TextWeak.Resolve(colors);
        string hot = theme.Hot.Resolve(colors);
        string active = theme.Active.Resolve(colors);

        var mapped = colors with
        {
            Background = background,
            Surface = surface,
            SurfaceRaised = surface,          // buttons, cards and the slider's groove rest on it
            TextPrimary = text,
            TextSecondary = textWeak,
            SurfaceRaisedHover = hot,         // a button or row under the pointer
            BorderHover = hot,
            Accent = active,                  // the slider's fill, a selected row
            AccentHover = active,
            AccentActive = active,
            BorderFocus = active,             // the focused text field's edge
        };

        // Sizes as the type scale: Md is the text size, Xl the heading's; the steps between follow from them.
        var type = basis.Typography;
        var typography = new TypographyTokens
        {
            SizeSm = theme.FontSize - 2f,
            SizeMd = theme.FontSize,
            SizeLg = theme.FontSize + 2f,
            SizeXl = theme.HeadingSize,
            Size2Xl = theme.HeadingSize + 4f,
            WeightNormal = type.WeightNormal,
            WeightSemiBold = type.WeightSemiBold,
            FontFamilyBody = theme.Font,
            FontFamilyDisplay = type.FontFamilyDisplay,
            FontFamilyHeading = type.FontFamilyHeading,
            FontFamilyMono = type.FontFamilyMono,
        };

        var radii = new RadiiTokens
        {
            Sm = theme.Radius * 2f / 3f,
            Md = theme.Radius,
            Lg = theme.Radius * 4f / 3f,
            Full = basis.Radii.Full,
        };

        return basis with { Name = "themepicker", Colors = mapped, Typography = typography, Radii = radii };
    }

    /// <summary>floating's panels into state.Panels, in tree order: the last is drawn on top.</summary>
    public static void PanelsFromModelNode(AppState state)
    {
        var tree = state.Model.Tree;
        var floating = tree.Child(tree.Root, "floating");
        state.PanelCount = 0;
        foreach (var node in tree.Children(floating, "panel"))
        {
            if (state.PanelCount == state.Panels.Length) Array.Resize(ref state.Panels, state.Panels.Length * 2);
            ref var panel = ref state.Panels[state.PanelCount++];

            string shows = tree.ValueOfChild(node, "shows");
            float x = (float)Parse.DoubleFromString(tree.ValueOfChild(node, "x"));
            float y = (float)Parse.DoubleFromString(tree.ValueOfChild(node, "y"));

            panel.Id = node.Id;
            panel.Shows = shows switch
            {
                "theme" => PanelKind.Theme,
                "color" => PanelKind.Color,
                "font" => PanelKind.Font,
                _ => PanelKind.None,
            };
            panel.Edits = Parse.NodeIdFromString(tree.ValueOfChild(node, "edits"));
            panel.At = new Vector2(x, y);
            panel.Selected = tree.Child(node, "selected") is not null;
        }
    }

    /// <summary>
    /// Each panel's view state found or made, and stamped touched. A colour picker's HSVA is remade from the tree when
    /// the colour there is not the one it was made from or last wrote: it changed elsewhere (node.set, a load).
    /// </summary>
    public static void ViewStatesFromPanels(AppState state)
    {
        var tree = state.Model.Tree;
        for (int i = 0; i < state.PanelCount; i++)
        {
            ref var panel = ref state.Panels[i];
            ref var view = ref CollectionsMarshal.GetValueRefOrAddDefault(state.Views, panel.Id, out bool existed);
            view.TouchedFrame = state.Frame;
            if (panel.Shows != PanelKind.Color) continue;

            uint rgba = Parse.U32HexFromString(tree.ValueOf(tree.FromId(panel.Edits)?.First));
            if (existed && rgba == view.StartRgba) continue;

            // HSVA from RGBA, each 0..1. A grey has no hue: the one HSVA held is kept.
            float r = (rgba >> 24) / 255f, g = ((rgba >> 16) & 0xff) / 255f, b = ((rgba >> 8) & 0xff) / 255f, a = (rgba & 0xff) / 255f;
            float max = MathF.Max(r, MathF.Max(g, b));
            float min = MathF.Min(r, MathF.Min(g, b));
            float chroma = max - min;
            float hue = view.Hsva.X;
            if (chroma > 0f && max == r) hue = ((g - b) / chroma / 6f + 1f) % 1f;
            else if (chroma > 0f && max == g) hue = ((b - r) / chroma + 2f) / 6f;
            else if (chroma > 0f) hue = ((r - g) / chroma + 4f) / 6f;
            float saturation = max > 0f ? chroma / max : 0f;

            view.Hsva = new Vector4(hue, saturation, max, a);
            view.StartRgba = rgba;
        }
    }

    /// <summary>A colour 0xrrggbbaa from HSVA, each 0..1.</summary>
    public static uint RgbaFromHsva(Vector4 hsva)
    {
        float h = (hsva.X % 1f) * 6f, s = hsva.Y, v = hsva.Z;
        int sector = (int)MathF.Floor(h) % 6;
        float f = h - MathF.Floor(h);
        float p = v * (1f - s), q = v * (1f - s * f), t = v * (1f - s * (1f - f));
        var (r, g, b) = sector switch
        {
            0 => (v, t, p),
            1 => (q, v, p),
            2 => (p, v, t),
            3 => (p, q, v),
            4 => (t, p, v),
            _ => (v, p, q),
        };
        uint R = (uint)MathF.Round(r * 255f), G = (uint)MathF.Round(g * 255f), B = (uint)MathF.Round(b * 255f), A = (uint)MathF.Round(hsva.W * 255f);
        return R << 24 | G << 16 | B << 8 | A;
    }

    /// <summary>A colour 0xrrggbbaa as a UiColor: numbers, no string.</summary>
    public static UiColor UiColorFromRgba(uint rgba) =>
        UiColor.Rgba((byte)(rgba >> 24), (byte)(rgba >> 16), (byte)(rgba >> 8), (byte)rgba);
}

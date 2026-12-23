using System.Numerics;
using System.Runtime.InteropServices;
using Bibui.Core;
using Bibui.Core.Runtime;
using Bibui.Core.TextEdit;
using Bibui.Models;
using Bibui.Stdlib;

/// <summary>
/// The frame's UI, from the app's types: the floating panels over the surface. The build reads Theme, Panels and the
/// views, and writes only what the frame's end writes back (a panel's place, a picker's HSVA, Theme's sizes and font)
/// and the commands it pushes. Colours are the runtime theme's tokens, so the whole UI follows theme.
/// </summary>
static class Ui
{
    // The colour picker's shades, the same for every colour: over the hue's pure colour, white fading out to the
    // right and black fading in to the bottom; the hues; grey fading out over the opaque colour for alpha.
    static readonly Gradient Whiten = Gradient.Horizontal(new ColorStop(0f, "#ffffffff"), new ColorStop(1f, "#ffffff00"));
    static readonly Gradient Darken = Gradient.Vertical(new ColorStop(0f, "#00000000"), new ColorStop(1f, "#000000ff"));
    static readonly Gradient Hues = Gradient.Horizontal(
        new ColorStop(0f, "#ff0000ff"), new ColorStop(1f / 6f, "#ffff00ff"), new ColorStop(2f / 6f, "#00ff00ff"),
        new ColorStop(3f / 6f, "#00ffffff"), new ColorStop(4f / 6f, "#0000ffff"), new ColorStop(5f / 6f, "#ff00ffff"),
        new ColorStop(1f, "#ff0000ff"));
    static readonly Gradient Fade = Gradient.Horizontal(new ColorStop(0f, "#808080ff"), new ColorStop(1f, "#80808000"));
    static readonly BoxShadow PanelShadow = new() { OffsetY = 8f, Blur = 24f, Color = "#00000080" };
    static readonly string[] SampleRows = ["Inbox", "Drafts", "Sent", "Archive"];

    const float Pad = 12f;

    public static void Build(BibuiRuntime runtime, AppState state)
    {
        var root = runtime.BeginParent(runtime.Column().Sized(Size.Fill, Size.Fill));

        //- the floating panels, the top one first: of siblings, the one built first takes the pointer and is drawn on top
        for (int i = state.PanelCount - 1; i >= 0; i--)
        {
            ref var panel = ref state.Panels[i];
            ref var view = ref CollectionsMarshal.GetValueRefOrNullRef(state.Views, panel.Id);
            // What a panel pushes is about that panel: panel.close closes it.
            using var inPanel = state.Model.ContextScope(state.Model.GetCtx() with { Panel = panel.Id });
            switch (panel.Shows)
            {
                case PanelKind.Theme: ThemePanel(runtime, state, ref panel, ref view); break;
                case PanelKind.Color: ColorPicker(runtime, state, ref panel, ref view); break;
                case PanelKind.Font: FontChooser(runtime, state, ref panel, ref view); break;
            }
        }

        //- the surface, under them
        Surface(runtime, state);

        runtime.EndParent(root);
    }

    // The UI the theme is for: a heading, text in two more sizes, buttons, a text field, a slider and a list.
    static void Surface(BibuiRuntime runtime, AppState state)
    {
        var page = runtime.BeginParent(runtime.Column().Sized(Size.Fill, Size.Fill));
        page.Style.Padding = EdgeInsets.All(28f);
        page.Style.BackgroundColor = UiColor.Background;

        var header = runtime.BeginParent(runtime.Row().Sized(Size.Fill, Size.Px(40f)));
        runtime.BeginCenterAcross();
        runtime.Text("Theme picker", ComponentSize.Xl, weight: FontWeight.Bold);
        runtime.EndCenterAcross();
        runtime.Spacer(Size.Fill);
        runtime.BeginCenterAcross();
        if (runtime.Button("theme-open", "Theme").Clicked) state.Model.Cmds.ThemeOpen();
        runtime.EndCenterAcross();
        runtime.EndParent(header);
        runtime.Gap(20f);

        var card = runtime.BeginParent(runtime.Column().Sized(Size.Px(520f)));
        card.Style.BackgroundColor = UiColor.SurfaceRaised;
        card.Style.BorderColor = UiColor.Border;
        card.Style.BorderWidth = 1f;
        card.Style.CornerRadius = state.Theme.Radius;
        card.Style.Padding = EdgeInsets.All(20f);

        runtime.Text("A heading", ComponentSize.Xl, weight: FontWeight.Bold);
        runtime.Gap(8f);
        runtime.Text("Normal text, what most of an app is written in.");
        runtime.Gap(6f);
        runtime.Text("Small text, weaker: a hint or a caption.", ComponentSize.Sm, TextColor.Secondary);
        runtime.Gap(16f);

        var buttons = runtime.BeginParent(runtime.Row());
        runtime.Button("sample-save", "Save");
        runtime.Gap(8f);
        runtime.Button("sample-cancel", "Cancel");
        runtime.Gap(8f);
        runtime.Button("sample-more", "More", ghost: true);
        runtime.EndParent(buttons);
        runtime.Gap(16f);

        var field = runtime.BeginParent(runtime.Box().Sized(Size.Fill, Size.Px(36f)));
        TextField.InputStyle(runtime, field, runtime.IsFocused("sample-text"));
        runtime.TextField("sample-text", state.SampleText, state.SampleEdit, placeholder: "Type here…");
        runtime.EndParent(field);
        runtime.Gap(16f);

        state.SampleValue = runtime.Slider("sample-slider", state.SampleValue, 0f, 100f, 1f, "Volume").Value;
        runtime.Gap(16f);

        for (int i = 0; i < SampleRows.Length; i++)
        {
            bool chosen = i == state.SampleRow;
            var row = runtime.BoxFromId($"sample-row-{i}", InteractionKinds.LeftPress);
            var press = runtime.InteractionsFor(row);
            row.Sized(Size.Fill, Size.Fit);
            row.Style.Padding = EdgeInsets.Symmetric(horizontal: 10f, vertical: 6f);
            row.Style.CornerRadius = state.Theme.Radius;
            row.Style.BackgroundColor = chosen ? UiColor.Accent : (UiColor?)null;
            row.Style.HoverBackgroundColor = chosen ? UiColor.Accent : UiColor.SurfaceRaisedHover;
            runtime.BeginParent(row);
            runtime.Text(SampleRows[i], textColor: chosen ? UiColor.AccentForeground : UiColor.TextPrimary);
            runtime.EndParent(row);
            if (press.Clicked) state.SampleRow = i;
        }

        runtime.EndParent(card);
        runtime.EndParent(page);
    }

    // The theme's values: a swatch for each colour, the font on a button, a slider for each size.
    static void ThemePanel(BibuiRuntime runtime, AppState state, ref FloatingPanel panel, ref ViewState view)
    {
        var frame = BeginPanel(runtime, state, ref panel, ref view, "Theme", 300f);
        var tree = state.Model.Tree;
        var theme = tree.Child(tree.Root, "theme");

        ColorRow(runtime, state, panel, tree.Child(theme, "background"), "swatch-background", "Background", state.Theme.Background);
        ColorRow(runtime, state, panel, tree.Child(theme, "surface"), "swatch-surface", "Surface", state.Theme.Surface);
        ColorRow(runtime, state, panel, tree.Child(theme, "text"), "swatch-text", "Text", state.Theme.Text);
        ColorRow(runtime, state, panel, tree.Child(theme, "text_weak"), "swatch-text_weak", "Weak text", state.Theme.TextWeak);
        ColorRow(runtime, state, panel, tree.Child(theme, "hot"), "swatch-hot", "Hover", state.Theme.Hot);
        ColorRow(runtime, state, panel, tree.Child(theme, "active"), "swatch-active", "Active", state.Theme.Active);
        runtime.Gap(8f);

        // font: its name on a button that opens the chooser. The row is a font box: it asks after the button, so the
        // button keeps its clicks, and a drag from outside passes the button by.
        var font = runtime.BoxFromId("font-drop", InteractionKinds.LeftPress | InteractionKinds.Keyboard | InteractionKinds.Paste);
        runtime.BeginParent(font);
        font.ChildLayoutAxis = LayoutAxis.X;
        font.Sized(Size.Fill, Size.Px(36f));
        runtime.BeginCenterAcross();
        runtime.Text("Font");
        runtime.EndCenterAcross();
        runtime.Spacer(Size.Fill);
        if (runtime.Dragging)
        {
            runtime.BeginCenterAcross();
            runtime.Text("Drop a font", ComponentSize.Sm, TextColor.Secondary);
            runtime.EndCenterAcross();
            runtime.Gap(8f);
        }
        runtime.BeginCenterAcross();
        if (runtime.Button("font-open", state.Theme.Font, size: ComponentSize.Sm).Clicked)
        {
            Focus(state, panel);
            state.Model.Cmds.FontOpen(Parse.StringFromNodeId(tree.Child(theme, "font")?.Id ?? NodeId.None));
        }
        runtime.EndCenterAcross();
        runtime.EndParent(font);
        FontBox(runtime, state, panel, ref view, font);
        runtime.Gap(8f);

        // the sizes, each a slider over its range
        state.Theme.FontSize = SizeRow(runtime, state, panel, "font_size-slider", "Text size", state.Theme.FontSize, 8f, 24f);
        state.Theme.HeadingSize = SizeRow(runtime, state, panel, "heading_size-slider", "Heading size", state.Theme.HeadingSize, 12f, 48f);
        state.Theme.Radius = SizeRow(runtime, state, panel, "radius-slider", "Corner radius", state.Theme.Radius, 0f, 20f);

        EndPanel(runtime, state, panel, frame);
    }

    // A colour's row in the theme panel: its label, and its swatch, which opens a picker for its node.
    static void ColorRow(BibuiRuntime runtime, AppState state, in FloatingPanel panel, ModelNode? node, string id, string label, UiColor color)
    {
        var row = runtime.BeginParent(runtime.Row().Sized(Size.Fill, Size.Px(28f)));
        runtime.BeginCenterAcross();
        runtime.Text(label);
        runtime.EndCenterAcross();
        runtime.Spacer(Size.Fill);
        runtime.BeginCenterAcross();
        var swatch = runtime.BoxFromId(id, InteractionKinds.LeftPress);
        var press = runtime.InteractionsFor(swatch);
        swatch.Sized(Size.Px(64f), Size.Px(22f));
        swatch.Style.BackgroundColor = color;
        swatch.Style.BorderColor = UiColor.Border;
        swatch.Style.HoverBorderColor = UiColor.TextPrimary;
        swatch.Style.BorderWidth = 1f;
        swatch.Style.CornerRadius = 4f;
        runtime.EndCenterAcross();
        runtime.EndParent(row);
        runtime.Gap(4f);
        if (!press.Clicked) return;
        Focus(state, panel);
        state.Model.Cmds.ColorOpen(Parse.StringFromNodeId(node?.Id ?? NodeId.None));
    }

    // A size's row in the theme panel: its label and value over a slider; the value under the pointer handed back.
    static float SizeRow(BibuiRuntime runtime, AppState state, in FloatingPanel panel, string id, string label, float value, float min, float max)
    {
        var row = runtime.BeginParent(runtime.Row().Sized(Size.Fill));
        runtime.Text(label, ComponentSize.Sm, TextColor.Secondary);
        runtime.Spacer(Size.Fill);
        runtime.Text($"{value:0}", ComponentSize.Sm);
        runtime.EndParent(row);
        runtime.Gap(4f);
        var slider = runtime.Slider(id, value, min, max, step: 1f);
        runtime.Gap(10f);
        if (slider.Interaction.Pressed) Focus(state, panel);
        return slider.Value;
    }

    // A colour picker over the colour node it edits: saturation and value in a square, the hue and the alpha in
    // strips, all three on the panel's HSVA; the frame's end writes the colour from it.
    static void ColorPicker(BibuiRuntime runtime, AppState state, ref FloatingPanel panel, ref ViewState view)
    {
        var edits = state.Model.Tree.FromId(panel.Edits);
        var frame = BeginPanel(runtime, state, ref panel, ref view, edits?.Value ?? "Colour", 248f);
        long id = panel.Id.Value;

        //- acquired in the order they stand, asked, and only then described: the square's colour is the hue strip's
        var square = runtime.BoxFromId($"sv-{id}", InteractionKinds.LeftPress);
        runtime.Gap(10f);
        var hue = runtime.BoxFromId($"hue-{id}", InteractionKinds.LeftPress);
        runtime.Gap(10f);
        var alpha = runtime.BoxFromId($"alpha-{id}", InteractionKinds.LeftPress);
        runtime.Gap(10f);

        var onSquare = runtime.InteractionsFor(square);
        var onHue = runtime.InteractionsFor(hue);
        var onAlpha = runtime.InteractionsFor(alpha);
        if ((onSquare.Pressed || onSquare.Dragging) && square.Extent.X > 0f && square.Extent.Y > 0f)
        {
            view.Hsva.Y = Math.Clamp((onSquare.X - square.Rect.X) / square.Extent.X, 0f, 1f);
            view.Hsva.Z = 1f - Math.Clamp((onSquare.Y - square.Rect.Y) / square.Extent.Y, 0f, 1f);
        }
        if ((onHue.Pressed || onHue.Dragging) && hue.Extent.X > 0f)
            view.Hsva.X = Math.Clamp((onHue.X - hue.Rect.X) / hue.Extent.X, 0f, 1f);
        if ((onAlpha.Pressed || onAlpha.Dragging) && alpha.Extent.X > 0f)
            view.Hsva.W = Math.Clamp((onAlpha.X - alpha.Rect.X) / alpha.Extent.X, 0f, 1f);
        if (onSquare.Pressed || onHue.Pressed || onAlpha.Pressed) Focus(state, panel);

        uint rgba = Read.RgbaFromHsva(view.Hsva);
        uint pure = Read.RgbaFromHsva(new Vector4(view.Hsva.X, 1f, 1f, 1f));

        //- the square: the hue's pure colour, whitened and darkened; its mark first, over the shades
        square.Sized(Size.Fill, Size.Px(160f));
        square.Style.BackgroundColor = Read.UiColorFromRgba(pure);
        runtime.BeginParent(square);
        Mark(runtime, view.Hsva.Y * square.Extent.X - 6f, (1f - view.Hsva.Z) * square.Extent.Y - 6f, 12f, 12f);
        runtime.Box().Sized(Size.Fill, Size.Fill).At(0f, 0f).Style.BackgroundGradient = Darken;
        runtime.Box().Sized(Size.Fill, Size.Fill).At(0f, 0f).Style.BackgroundGradient = Whiten;
        runtime.EndParent(square);

        //- the hues
        hue.Sized(Size.Fill, Size.Px(16f));
        hue.Style.BackgroundGradient = Hues;
        hue.Style.CornerRadius = 4f;
        runtime.BeginParent(hue);
        Mark(runtime, view.Hsva.X * hue.Extent.X - 3f, -2f, 6f, 20f);
        runtime.EndParent(hue);

        //- alpha: the colour opaque, grey fading out over it from the left
        alpha.Sized(Size.Fill, Size.Px(16f));
        alpha.Style.BackgroundColor = Read.UiColorFromRgba(rgba | 0xffu);
        alpha.Style.CornerRadius = 4f;
        runtime.BeginParent(alpha);
        Mark(runtime, view.Hsva.W * alpha.Extent.X - 3f, -2f, 6f, 20f);
        var fade = runtime.Box().Sized(Size.Fill, Size.Fill).At(0f, 0f);
        fade.Style.BackgroundGradient = Fade;
        fade.Style.CornerRadius = 4f;
        runtime.EndParent(alpha);

        //- the colour as it is, and as the tree writes it
        var preview = runtime.BeginParent(runtime.Row().Sized(Size.Fill, Size.Px(28f)));
        var swatch = runtime.Box().Sized(Size.Px(48f), Size.Fill);
        swatch.Style.BackgroundColor = Read.UiColorFromRgba(rgba);
        swatch.Style.BorderColor = UiColor.Border;
        swatch.Style.BorderWidth = 1f;
        swatch.Style.CornerRadius = 4f;
        runtime.Gap(10f);
        runtime.BeginCenterAcross();
        runtime.Text(Parse.StringFromU32Hex(rgba), ComponentSize.Sm);
        runtime.EndCenterAcross();
        runtime.EndParent(preview);

        EndPanel(runtime, state, panel, frame);
    }

    // The font chooser: each family offered, the theme's chosen; a click chooses one for the frame's end to write.
    static void FontChooser(BibuiRuntime runtime, AppState state, ref FloatingPanel panel, ref ViewState view)
    {
        var frame = BeginPanel(runtime, state, ref panel, ref view, "Font", 220f);
        // The list is a font box: it asks after its rows, so each row keeps its clicks, and a drag from outside passes them by.
        var list = runtime.BoxFromId("font-list", InteractionKinds.LeftPress | InteractionKinds.Keyboard | InteractionKinds.Paste);
        runtime.BeginParent(list);
        list.ChildLayoutAxis = LayoutAxis.Y;
        list.Sized(Size.Fill, Size.Fit);
        for (int i = 0; i < state.Fonts.Length; i++)
        {
            bool chosen = state.Fonts[i] == state.Theme.Font;
            var row = runtime.BoxFromId($"font-{i}", InteractionKinds.LeftPress);
            var press = runtime.InteractionsFor(row);
            row.Sized(Size.Fill, Size.Fit);
            row.Style.Padding = EdgeInsets.Symmetric(horizontal: 10f, vertical: 6f);
            row.Style.CornerRadius = 4f;
            row.Style.BackgroundColor = chosen ? UiColor.Accent : (UiColor?)null;
            row.Style.HoverBackgroundColor = chosen ? UiColor.Accent : UiColor.SurfaceRaisedHover;
            runtime.BeginParent(row);
            runtime.Text(state.Fonts[i], textColor: chosen ? UiColor.AccentForeground : UiColor.TextPrimary);
            runtime.EndParent(row);
            if (!press.Clicked) continue;
            Focus(state, panel);
            state.Theme.Font = state.Fonts[i];
        }
        if (runtime.Dragging)
        {
            var hint = runtime.BeginParent(runtime.Row().Sized(Size.Fill, Size.Fit));
            hint.Style.Padding = EdgeInsets.Symmetric(horizontal: 10f, vertical: 6f);
            runtime.Text("Drop a font", ComponentSize.Sm, TextColor.Secondary);
            runtime.EndParent(hint);
        }
        runtime.EndParent(list);
        FontBox(runtime, state, panel, ref view, list);
        EndPanel(runtime, state, panel, frame);
    }

    // A font box, after its children: a font file dropped on it, or a path pasted into it while it has focus (a click
    // on it gives it), pushes font.load in its panel. While a file is dragged over the window its edge says so, a
    // little more under the pointer, where a drop would land; under it, a refusal for its time.
    static void FontBox(BibuiRuntime runtime, AppState state, in FloatingPanel panel, ref ViewState view, Box box)
    {
        var drop = runtime.InteractionsFor(box);
        bool dragging = runtime.Dragging;
        bool over = dragging && drop.Hovering;

        // Padded always, so the edge a drag shows moves nothing.
        box.Style.Padding = EdgeInsets.Symmetric(horizontal: 4f, vertical: 2f);
        box.Style.CornerRadius = 4f;
        box.Style.BorderColor = dragging ? UiColor.Accent : (UiColor?)null;
        box.Style.BorderWidth = dragging ? 1f : 0f;
        box.Style.BackgroundColor = over ? UiColor.SurfaceRaisedHover : (UiColor?)null;

        if (drop.Pressed) Focus(state, panel);

        // A drop carries a URI list, its first file the one loaded; Ctrl+V the path as text.
        var pasted = drop.Pasted;
        if (pasted.Source != DataSource.None)
        {
            string data = pasted.PasteData ?? "";
            string path = data.Trim();
            if (pasted.Source == DataSource.Drop)
            {
                var paths = UriList.PathsFromText(data);
                path = paths.Count > 0 ? paths[0] : "";
            }
            state.Model.Cmds.FontLoad(path);
        }

        // Shown until its time passes; frames asked for meanwhile, so it goes when it is up, not at the next input.
        long now = Environment.TickCount64;
        if (view.Refusal.UntilMs <= now) return;
        runtime.Gap(4f);
        runtime.Text(view.Refusal.Why, ComponentSize.Sm, TextColor.Secondary);
        runtime.RequestFrame();
    }

    // A panel's frame and title bar, begun: the frame floats at the panel's place, which a drag on the title moves.
    // The close mark asks before the bar, the bar before the frame (EndPanel), so each takes its own presses.
    static Box BeginPanel(BibuiRuntime runtime, AppState state, ref FloatingPanel panel, ref ViewState view, string title, float width)
    {
        long id = panel.Id.Value;
        var frame = runtime.BoxFromId($"panel-{id}", InteractionKinds.LeftPress);
        runtime.BeginParent(frame);
        frame.ChildLayoutAxis = LayoutAxis.Y;
        frame.Sized(Size.Px(width), Size.Fit);
        frame.Style.BackgroundColor = UiColor.Surface;
        frame.Style.BorderColor = panel.Selected ? UiColor.Accent : UiColor.Border;
        frame.Style.BorderWidth = panel.Selected ? 2f : 1f;
        frame.Style.CornerRadius = state.Theme.Radius;
        frame.Style.Padding = EdgeInsets.All(Pad);
        frame.Style.Shadow = PanelShadow;

        var bar = runtime.BoxFromId($"title-{id}", InteractionKinds.LeftPress);
        runtime.BeginParent(bar);
        bar.Sized(Size.Fill, Size.Px(28f));
        runtime.BeginCenterAcross();
        runtime.Text(title, weight: FontWeight.Bold);
        runtime.EndCenterAcross();
        runtime.Spacer(Size.Fill);
        runtime.BeginCenterAcross();
        bool close = runtime.Button($"close-{id}", "×", ghost: true, size: ComponentSize.Sm).Clicked;
        runtime.EndCenterAcross();
        runtime.EndParent(bar);
        var drag = runtime.InteractionsFor(bar);
        runtime.Gap(8f);

        if (drag.Pressed) view.DragOffset = new Vector2(drag.X, drag.Y) - panel.At;
        view.Dragging = drag.Pressed || drag.Dragging;
        if (view.Dragging) panel.At = new Vector2(drag.X, drag.Y) - view.DragOffset;
        if (drag.Pressed || close) Focus(state, panel);
        if (close) state.Model.Cmds.PanelClose();
        frame.At(panel.At.X, panel.At.Y);
        return frame;
    }

    // A panel's frame, ended: it asks last, for a press on it that nothing in it took.
    static void EndPanel(BibuiRuntime runtime, AppState state, in FloatingPanel panel, Box frame)
    {
        runtime.EndParent(frame);
        if (runtime.InteractionsFor(frame).Pressed) Focus(state, panel);
    }

    // A press on a panel that is not the selected one: panel.focus first, so the command it sets off runs in it.
    static void Focus(AppState state, in FloatingPanel panel)
    {
        if (!panel.Selected) state.Model.Cmds.PanelFocus(Parse.StringFromNodeId(panel.Id));
    }

    // A ring marking where a picker's value is.
    static void Mark(BibuiRuntime runtime, float x, float y, float width, float height)
    {
        var mark = runtime.Box().Sized(Size.Px(width), Size.Px(height)).At(x, y);
        mark.Style.BorderColor = "#ffffffff";
        mark.Style.BorderWidth = 2f;
        mark.Style.CornerRadius = MathF.Min(width, height) / 2f;
    }
}

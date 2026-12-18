using Bibui.Core;
using Bibui.Core.Runtime;
using Bibui.Text;

namespace ComponentGallery;

/// <summary>
/// The gallery's window, as functions of the runtime and the gallery's state:
/// the sidebar, the page, and the list of pages. Program.cs runs it in a
/// window and headless; tests/bibui-bench draws its pages on each renderer.
/// </summary>
internal static class GalleryShell
{
    // ── Sidebar ───────────────────────────────────────────────────────────────────

    internal static (string Group, string[] Routes)[] NavGroups() => new[]
        {
            ("Inputs & Forms", new[] { "Button", "Input", "Textarea", "TextField", "StyledTextField", "MarkdownEditor", "Checkbox", "Switch", "RadioGroup",
                "Select", "Slider", "Toggle",
                "ToggleGroup", "DatePicker", "Calendar", "TimePicker", "ColorPicker", "Drop" }),
            ("Display", new[] { "Text", "Badge", "Avatar", "Card", "Alert", "Separator", "Label",
                "Progress", "Skeleton", "Spinner", "RatioBox", "KeyboardShortcut", "Table", "Markdown", "Texture",
                "PagedTable", "FormField", "ListItem", "EmptyState", "Toast" }),
            ("Overlays", new[] { "Dialog", "AlertDialog", "Popover", "HoverPreview", "Tooltip",
                "Drawer", "DropdownMenu", "ContextMenu", "CommandPalette" }),
            ("Navigation", new[] { "Tabs", "Accordion", "Expander", "NavBar", "Sidebar",
                "Breadcrumb", "Pagination", "MenuBar" }),
            ("Layout", new[] { "SplitPane", "Carousel", "ButtonStrip", "Stack", "InteractiveBox", "Section", "Scrollbar", "ScrollList" }),
        };

    // Beside the page at its width, or, folded (width 0), the whole window under
    // the menu bar, which carries the title instead.
    internal static void BuildSidebar(BibuiRuntime runtime, GalleryState state, Gallery gallery, float width)
    {
        var groups = NavGroups();
        bool folded = width == 0f;

        var sidebar = runtime.BoxFromId("sidebar");
        sidebar.ChildLayoutAxis = LayoutAxis.Y;
        if (folded) sidebar.Sized(Size.Fill);
        else sidebar.Sized(Size.Px(width));
        sidebar.Style = new Style
        {
            BackgroundColor = UiColor.Background,
            BorderColor = UiColor.Border,
            BorderWidth = 1f,
        };
        sidebar.Sized(y: Size.Fill);

        runtime.BeginParent(sidebar);
        if (!folded)
        {
            // Logo / title
            var logo = runtime.BeginParent(runtime.Column().Sized(Size.Fill));
            logo.Style.Padding = new EdgeInsets(16, 20, 12, 20);
            Bold(runtime, "Gallery", ComponentSize.Lg, TextColor.Primary);
            runtime.EndParent(logo);
            Separator.Build(runtime).Sized(Size.Fill);
        }

        // The list and its bar side by side. Entries are acquired under the list,
        // so they lay out along its axis and are clipped to it; the list asks
        // after them.
        var nav = runtime.BoxFromId("sidebar-nav");
        var list = runtime.BoxFromId("sidebar-scroll",
            InteractionKinds.ViewScrollY | InteractionKinds.ClampY | InteractionKinds.Clip, nav);
        list.ChildLayoutAxis = LayoutAxis.Y;

        bool Entry(string id, string label, float height, bool raised)
        {
            var entry = runtime.Button(id, label, ghost: true);
            (entry.Node.SizeX, entry.Node.SizeY) = (SemanticSize.ParentPct(1f), SemanticSize.Pixels(height));
            var style = entry.Node.Style;
            if (raised) style.Draw = DrawFlags.Background;
            style.CornerRadius = 6f;
            float padY = (height - runtime.Fonts.LineHeight(runtime.FontInScope())) / 2f;
            style.Padding = new EdgeInsets(padY, 8, padY, 8);
            return entry.Clicked;
        }

        runtime.BeginParent(list);
        foreach (var (groupLabel, components) in groups)
        {
            bool groupOpen = state.OpenSidebarGroup == groupLabel;
            if (Entry($"nav-group-{GalleryHelpers.Slug(groupLabel)}",
                    groupOpen ? $"{groupLabel} -" : $"{groupLabel} +",
                    36f, groupOpen))
                gallery.State = state with { OpenSidebarGroup = groupOpen ? null : groupLabel };

            if (!groupOpen) continue;
            foreach (var comp in components)
            {
                if (Entry($"nav-{comp}", comp, 32f, state.Route == comp))
                    gallery.State = state with { Route = comp, OpenSidebarGroup = groupLabel, MenuOpen = false };
            }
        }
        runtime.EndParent(list);

        runtime.BeginParent(nav);
        runtime.Scrollbar("sidebar-bar", list);
        runtime.EndParent(nav);

        runtime.InteractionsFor(list);
        (list.SizeX, list.SizeY) = (SemanticSize.ParentPct(1f), SemanticSize.ParentPct(1f));
        list.AllowOverflowY = true;
        list.Style.Padding = folded ? new EdgeInsets(8, 0, 12, 8) : new EdgeInsets(0, 0, 12, 12);
        nav.Sized(Size.Fill, Size.Fill);
        runtime.EndParent(sidebar);
    }

    // The bar across the top of a window too narrow for the sidebar: the title, and
    // the button that shows the sidebar in place of the page, or the page again.
    internal static void BuildMenuBar(BibuiRuntime runtime, GalleryState state, Gallery gallery)
    {
        var bar = runtime.BoxFromId("menu-bar");
        bar.ChildLayoutAxis = LayoutAxis.X;
        bar.Style = new Style
        {
            Padding = new EdgeInsets(10, 12, 10, 16),
            BackgroundColor = UiColor.Background,
            BorderColor = UiColor.Border,
            BorderWidth = 1f,
        };
        bar.Sized(Size.Fill, Size.Px(ShellLayout.BarHeight));

        runtime.BeginParent(bar);
        runtime.BeginCenterAcross();
        Bold(runtime, "Gallery", ComponentSize.Lg, TextColor.Primary);
        runtime.EndCenterAcross();
        runtime.Spacer(Size.Fill);
        runtime.BeginCenterAcross();
        var toggle = runtime.Button("nav-menu",
            state.MenuOpen ? "Close" : "Components", ghost: true, size: ComponentSize.Sm);
        if (toggle.Clicked) gallery.State = state with { MenuOpen = !state.MenuOpen };
        runtime.EndCenterAcross();
        runtime.EndParent(bar);
    }

    // ── Content panel ─────────────────────────────────────────────────────────────
    // The page scrolls in a view with its bar beside it, so a page taller than the
    // window is all there; its text wraps at the width the window leaves it.

    internal static void BuildContentPanel(BibuiRuntime runtime, GalleryState state, Gallery gallery, ShellLayout shell)
    {
        var panel = runtime.BoxFromId("content");
        var view = runtime.BoxFromId("content-scroll",
            InteractionKinds.ViewScrollY | InteractionKinds.ClampY | InteractionKinds.Clip, panel);

        float width = ShellLayout.PageWidth(runtime);

        runtime.BeginParent(view);
        var page = runtime.BeginParent(runtime.Column().Sized(Size.Fill));
        // Page title
        var title = runtime.BoxFromId("page-title");
        title.ChildLayoutAxis = LayoutAxis.X;
        (title.SizeX, title.SizeY) = (SemanticSize.ParentPct(1f), SemanticSize.ChildrenSum());
        runtime.BeginParent(title);
        Bold(runtime, state.Route, ComponentSize.Xxl, TextColor.Primary);
        runtime.EndParent(title);
        runtime.Gap(24f);
        Wrapped(runtime, GalleryHelpers.ComponentDescription(state.Route), width, ComponentSize.Sm, TextColor.Secondary);
        runtime.Gap(24f);
        Separator.Build(runtime);
        runtime.Gap(24f);
        // Demo content: each page builds into a column the panel's width
        var demo = runtime.BeginParent(runtime.Column().Sized(Size.Fill));
        BuildDemo(runtime, state, gallery);
        runtime.EndParent(demo);
        runtime.EndParent(page);
        runtime.EndParent(view);

        runtime.BeginParent(panel);
        runtime.Scrollbar("content-bar", view);
        runtime.EndParent(panel);
        runtime.InteractionsFor(view);

        view.ChildLayoutAxis = LayoutAxis.Y;
        (view.SizeX, view.SizeY) = (SemanticSize.ParentPct(1f), SemanticSize.ParentPct(1f));
        view.AllowOverflowY = true;
        var p = shell.Padding;
        view.Style.Padding = new EdgeInsets(p.Top, p.Right, p.Bottom, p.Left);
        panel.Style.BackgroundColor = UiColor.Background;
        panel.Sized(Size.Fill, Size.Fill);
    }

    // Text in lines no wider than width, broken between words.
    internal static void Wrapped(BibuiRuntime runtime, string text, float width, ComponentSize size, TextColor color)
    {
        var lines = runtime.BeginParent(runtime.Column().Sized(Size.Fill));
        var font = runtime.FontInScope(size);
        var style = TextLayer.StyleFromFont(runtime.Fonts, font, font.Scale);
        // Nothing to say is one empty line, which still takes its height.
        foreach (var line in TextLayer.LinesFromText(runtime.Fonts, text, style, font.Scale, width, TextWrap.Words))
            runtime.Text(text.AsSpan(line.Start, line.End - line.Start), size, color);
        runtime.EndParent(lines);
    }

    // ── Per-component demos (delegated to per-category classes) ──────────────────

    internal static void BuildDemo(BibuiRuntime runtime, GalleryState state, Gallery gallery)
    {
        switch (state.Route)
        {
            case "Button" or "Input" or "Textarea" or "TextField" or "StyledTextField" or "MarkdownEditor" or "Checkbox" or "Switch" or "RadioGroup"
                or "Select" or "Slider" or "Toggle" or "ToggleGroup" or "DatePicker" or "Calendar"
                or "TimePicker" or "ColorPicker":
                DemoInputs.Build(runtime, state.Route, state.Inputs, s => gallery.State = state with { Inputs = s }); break;
            case "Text" or "Badge" or "Avatar" or "Card" or "Alert" or "Separator" or "Label"
                or "Progress" or "Skeleton" or "Spinner" or "RatioBox"
                or "KeyboardShortcut" or "Table" or "Markdown" or "Texture" or "PagedTable" or "FormField" or "ListItem" or "EmptyState"
                or "Toast":
                DemoDisplay.Build(runtime, state.Route, state.Display, s => gallery.State = state with { Display = s }); break;
            case "Dialog" or "AlertDialog" or "Popover" or "HoverPreview" or "Tooltip"
                or "Drawer" or "DropdownMenu" or "ContextMenu" or "CommandPalette":
                DemoOverlays.Build(runtime, state.Route, state.Overlays, s => gallery.State = state with { Overlays = s }); break;
            case "Tabs" or "Accordion" or "Expander" or "NavBar" or "Sidebar"
                or "Breadcrumb" or "Pagination" or "MenuBar":
                DemoNavigation.Build(runtime, state.Route, state.Navigation, s => gallery.State = state with { Navigation = s }); break;
            case "Scrollbar": DemoScrollbar.Build(runtime); break;
            case "Drop": DemoDrop.Build(runtime); break;
            case "ScrollList": DemoScrollList.Build(runtime); break;
            case "SplitPane" or "Carousel" or "ButtonStrip" or "Stack" or "InteractiveBox" or "Section":
                DemoLayout.Build(runtime, state.Route, state.Layout, s => gallery.State = state with { Layout = s }); break;
            default: runtime.Text("Select a component from the sidebar.", textColor: TextColor.Secondary); break;
        }
    }

    // ── The whole window ──────────────────────────────────────────────────────────

    // Wide, the sidebar sits beside the page; narrow, it folds behind a menu bar and
    // takes the page's place while it is open. Returns the gallery's box: the
    // frame's tree once the build returns, and the root a layout check walks.
    internal static Box BuildGallery(BibuiRuntime runtime, Gallery gallery)
    {
        var state = gallery.State;
        var shell = ShellLayout.For(runtime.SurfaceWidth);
        // Under the frame's root: the sidebar beside the page, or the bar over one
        // of them.
        var page = runtime.BoxFromId("gallery");
        page.ChildLayoutAxis = shell.Folded ? LayoutAxis.Y : LayoutAxis.X;
        page.Sized(Size.Fill, Size.Fill);
        page.Style = new Style { BackgroundColor = UiColor.Background };
        runtime.BeginParent(page);
        if (!shell.Folded)
        {
            BuildSidebar(runtime, state, gallery, shell.SidebarWidth);
            BuildContentPanel(runtime, state, gallery, shell);
        }
        else
        {
            BuildMenuBar(runtime, state, gallery);
            if (state.MenuOpen) BuildSidebar(runtime, state, gallery, 0f);
            else BuildContentPanel(runtime, state, gallery, shell);
        }
        runtime.EndParent(page);
        return page;
    }

    internal static GalleryState InitialState() => new(Route: "Button", OpenSidebarGroup: "Inputs & Forms");

    // Every page, and open where it opens, as the sidebar opens it: its open
    // state, or the dropdown to open in its runtime.
    internal static IEnumerable<(string Name, GalleryState State, string? DropDown)> Pages()
    {
        foreach (var (group, routes) in NavGroups())
            foreach (var route in routes)
            {
                var state = InitialState() with { Route = route, OpenSidebarGroup = group };
                yield return (route, state, null);
                if (Opened(state) is { } open) yield return (route + "-open", open, null);
                else if (OpenedDropDown(route) is { } dropDown) yield return (route + "-open", state, dropDown);
            }
    }

    // The page's open state, for a page that has one.
    internal static GalleryState? Opened(GalleryState state) =>
        state.Display.Opened(state.Route) is { } display ? state with { Display = display }
        : state.Overlays.Opened(state.Route) is { } overlays ? state with { Overlays = overlays }
        : null;

    // The dropdown a page opens, for a page whose open state is one.
    internal static string? OpenedDropDown(string route) => route switch
    {
        "Select" => "demo-select-list",
        "DatePicker" => "demo-datepicker-popup",
        "TimePicker" => "demo-timepicker-popup",
        "ColorPicker" => "demo-colorpicker-popup",
        "Popover" => "demo-popover-content",
        "HoverPreview" => "demo-hover-preview-content",
        "DropdownMenu" => "demo-dropdown-menu-list",
        "ContextMenu" => "demo-context-menu-list",
        "MenuBar" => "demo-menu-bar-file-menu",
        "Section" => "demo-colormap-list",
        _ => null,
    };
}

/// <summary>The gallery's state: one record, replaced as the gallery's controls change it.</summary>
internal sealed class Gallery
{
    public GalleryState State = null!;
}

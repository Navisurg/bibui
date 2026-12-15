using Bibui.Core;
using Bibui.Core.TextEdit;
using Bibui.Core.Theming;
using static Bibui.Core.Runtime.Menu;

namespace Bibui.Core.Runtime;

/// <summary>
/// A menu: a raised list of actions in a dropdown of the runtime's, built
/// between <see cref="Begin"/> and <see cref="MenuScope.End"/> out of
/// <see cref="Item"/>, <see cref="Separator"/> and <see cref="Label"/> rows,
/// or rows of the caller's own. One menu serves a dropdown menu — opened under
/// a trigger — and a context menu — opened where the right button went down:
/// where it opens is the caller's to say.
///
/// <para>It is a dropdown of the runtime's, open from
/// <see cref="BibuiRuntime.OpenDropDown"/> until
/// <see cref="BibuiRuntime.CloseDropDown"/> or a press that dismisses it: a
/// press a box outside it takes, or one nothing takes. A dropdown menu's
/// trigger opens it with itself as the anchor, so the trigger's own press
/// leaves it to the trigger; a context menu opens on the press that wants it
/// there, and so moves rather than closes. A dropdown menu floats in place,
/// under its trigger (<see cref="BeginBelow"/>); a context menu is a root of
/// its own, over everything (<see cref="Begin"/>). The caller applies what the items
/// report: an item clicked is typically its cue to act and close the menu.</para>
/// </summary>
public static class Menu
{
    internal const float Radius = 8f;
    internal const float ListPad = 4f;
    internal const float ItemPadX = 8f;
    internal const float ItemPadY = 7.5f;   // a 32 px row around a body line
    internal const float ItemRadius = 4f;
    internal const float LabelPadY = 4f;
    internal const float IconSize = 14f;
    internal const float IconGap = 8f;
    internal const float RuleInset = 4f;
    internal const float RuleGap = 2f;

    /// <summary>
    /// Begins the menu named <paramref name="id"/>, when it is open, at
    /// (<paramref name="x"/>, <paramref name="y"/>) in window coordinates,
    /// <paramref name="width"/> px wide and as tall as its rows, and pushes it,
    /// so what is built until <see cref="MenuScope.End"/> goes into it. A root
    /// of its own, drawn over everything. Null when it is not open.
    /// </summary>
    public static MenuScope? Begin(BibuiRuntime runtime, string id, float x, float y, float width = 220f)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(id);

        if (runtime.BeginDropDown(id) is not { } list) return null;
        list.At(x, y);
        return BeginList(runtime, list, width);
    }

    /// <summary>
    /// Begins the menu named <paramref name="id"/>, when it is open, as a
    /// floating box under <paramref name="anchor"/>, a child of it: left edges
    /// aligned, <paramref name="gap"/> px below it. What a dropdown menu does
    /// with its trigger, which opens it with
    /// <c>runtime.OpenDropDown(id, trigger)</c>. Begun right after the anchor,
    /// before what it covers is built, so it asks before that does, as it is
    /// drawn over it. Null when it is not open.
    /// </summary>
    public static MenuScope? BeginBelow(BibuiRuntime runtime, string id, UiNode anchor, float width = 220f, float gap = 4f)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(anchor);

        if (!runtime.IsDropDownOpen(id)) return null;
        Box list = runtime.BoxFromId(id, parent: anchor);
        list.ChildLayoutAxis = LayoutAxis.Y;
        list.FloatingX = list.FloatingY = true;
        list.At(0f, anchor.Extent.Y + gap);
        return BeginList(runtime, list, width);
    }

    // The raised list, wherever it floats, pushed for its rows.
    private static MenuScope BeginList(BibuiRuntime runtime, Box list, float width)
    {
        list.SizeX = SemanticSize.Pixels(width);
        list.SizeY = SemanticSize.ChildrenSum();
        var theme = runtime.Theme;
        Style style = list.Style;
        style.Padding = EdgeInsets.All(ListPad);
        style.CornerRadius = Radius;
        style.BorderWidth = theme.Borders.Width;
        style.Shadow = theme.Elevation.Level(ElevationTokens.Overlay);
        style.BorderColor = UiColor.Border;
        style.BackgroundColor = UiColor.SurfaceRaised;
        runtime.BeginParent(list);
        return new MenuScope(runtime, list);
    }


    /// <summary>A rule across the menu, between groups of rows.</summary>
    public static Box Separator(BibuiRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        Box band = runtime.Box();
        band.ChildLayoutAxis = LayoutAxis.X;
        band.SizeX = SemanticSize.ParentPct(1f);
        band.SizeY = SemanticSize.ChildrenSum();
        band.Style.Padding = EdgeInsets.Symmetric(horizontal: RuleInset, vertical: RuleGap);
        using (runtime.Parent(band))
        {
            Box rule = runtime.Box();
            rule.SizeX = SemanticSize.ParentPct(1f);
            rule.SizeY = SemanticSize.Pixels(runtime.Theme.Borders.Width);
            rule.Style.BackgroundColor = UiColor.Border;
        }
        return band;
    }

    /// <summary>A caption over a group of rows: small, bold and quiet. Takes nothing.</summary>
    public static Box Label(BibuiRuntime runtime, ReadOnlySpan<char> text)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        Box band = runtime.Box();
        band.ChildLayoutAxis = LayoutAxis.X;
        band.SizeX = SemanticSize.ParentPct(1f);
        band.SizeY = SemanticSize.ChildrenSum();
        band.Style.Padding = EdgeInsets.Symmetric(horizontal: ItemPadX, vertical: LabelPadY);
        using (runtime.Parent(band))
            using (runtime.FontFace(weight: FontWeight.Bold)) runtime.Text(text, ComponentSize.Sm, UiColor.TextSecondary);
        return band;
    }
}

/// <summary>The Menu component, called on the runtime that builds it.</summary>
public static class MenuExtensions
{
    /// <summary>
    /// A row of the menu: an optional <paramref name="icon"/>, the
    /// <paramref name="label"/>, and an optional <paramref name="shortcut"/>
    /// at the far end. Lit under the pointer and taking the press, unless
    /// <paramref name="disabled"/> — which still takes the press, and reports
    /// nothing, so it does not fall through to what is beneath.
    /// </summary>
    public static BibuiWidget MenuItem(this BibuiRuntime runtime, string id, ReadOnlySpan<char> label,
        string? icon = null, ReadOnlySpan<char> shortcut = default, bool disabled = false)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(id);

        Box row = runtime.BoxFromId(id, disabled ? InteractionKinds.Disabled : InteractionKinds.LeftPress);
        Interaction interaction = runtime.InteractionsFor(row);
        row.ChildLayoutAxis = LayoutAxis.X;
        row.SizeX = SemanticSize.ParentPct(1f);
        row.SizeY = SemanticSize.ChildrenSum();
        row.Style.Padding = EdgeInsets.Symmetric(horizontal: ItemPadX, vertical: runtime.Theme.Density.Of(ItemPadY));
        row.Style.CornerRadius = ItemRadius;
        row.Style.HoverBackgroundColor = disabled ? (UiColor?)null : UiColor.SurfaceRaisedHover;

        UiColor ink = disabled ? UiColor.TextDisabled : UiColor.TextPrimary;
        using (runtime.Parent(row))
        {
            if (icon is not null)
            {
                // Down a little, about level with the label's glyphs.
                Box cell = runtime.Box();
                cell.ChildLayoutAxis = LayoutAxis.Y;
                cell.SizeX = cell.SizeY = SemanticSize.ChildrenSum();
                using (runtime.Parent(cell))
                {
                    runtime.Gap(3f);
                    runtime.Icon(icon, IconSize, ink);
                }
                runtime.Gap(IconGap);
            }
            runtime.Text(label, textColor: ink);
            if (!shortcut.IsEmpty)
            {
                runtime.Spacer(Size.Fill);
                runtime.Text(shortcut, ComponentSize.Sm, UiColor.TextDisabled);
            }
        }
        return new BibuiWidget(row, interaction);
    }
}

/// <summary>A menu between <see cref="Menu.Begin"/> and <see cref="End"/>.</summary>
public readonly struct MenuScope
{
    internal readonly BibuiRuntime _runtime;
    internal readonly Box _list;   // begun as the parent until End

    internal MenuScope(BibuiRuntime runtime, Box list)
    {
        _runtime = runtime;
        _list = list;
    }

    /// <summary>
    /// Stops building into the menu and returns it and what happened to it.
    /// The list asks after its rows, so a press on its padding or a rule stops
    /// there rather than reaching what is beneath, and dismisses nothing. An
    /// Escape no one has eaten closes the menu, and is eaten, so it does not
    /// also close what is under it.
    /// </summary>
    public BibuiWidget End()
    {
        _runtime.EndParent(_list);
        _list.Claims = InteractionKinds.Press;
        var widget = new BibuiWidget(_list, _runtime.InteractionsFor(_list));
        foreach (var ev in _runtime.UnconsumedEvents)
            if (ev is { IsKeyDown: true, Key: Key.Escape })
            {
                ev.Eat();
                _runtime.CloseDropDown(_list.Id!);
            }
        return widget;
    }
}

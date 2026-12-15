using Bibui.Core;
using Bibui.Core.Theming;

namespace Bibui.Core.Runtime;

/// <summary>
/// A popover: a raised panel under a box the caller holds, built between
/// <see cref="Begin"/> and <see cref="PopoverScope.End"/>. Whatever the caller
/// builds in between goes into it. It has no trigger of its own — the caller
/// builds one, a button or anything else it can ask about, which opens it with
/// <c>runtime.OpenDropDown(id, trigger)</c>.
///
/// <para>It is a floating box under its anchor, a child of it: drawn over
/// what is built after the anchor, and cut by the clips the anchor is built
/// in. It asks where it is begun, so it is begun before what it covers is
/// built, right after its anchor; then nothing beneath it gets a press there.
/// Whether it is open is the runtime's dropdown state under its name. It is open until <see cref="BibuiRuntime.CloseDropDown"/> or a
/// press that dismisses it: one a box outside it and its trigger takes, or one
/// nothing takes. A caller that keeps it open while the pointer is over it
/// opens it every frame it is.</para>
/// </summary>
public static class Popover
{
    private const float Pad = 12f;
    private const float Radius = 8f;
    private const float Gap = 8f;

    /// <summary>
    /// Begins the popover named <paramref name="id"/>, when it is open,
    /// <paramref name="width"/> px wide, centred under <paramref name="anchor"/>
    /// as a child of it, and pushes it, so what is built until
    /// <see cref="PopoverScope.End"/> goes into it. As tall as what is built.
    /// Null when it is not open.
    /// </summary>
    public static PopoverScope? Begin(BibuiRuntime runtime, string id, UiNode anchor, float width = 280f)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(anchor);

        if (!runtime.IsDropDownOpen(id)) return null;
        Box panel = runtime.BoxFromId(id, parent: anchor);
        panel.ChildLayoutAxis = LayoutAxis.Y;
        panel.FloatingX = panel.FloatingY = true;
        panel.SizeX = SemanticSize.Pixels(width);
        panel.SizeY = SemanticSize.ChildrenSum();
        panel.At((anchor.Extent.X - width) / 2f, anchor.Extent.Y + Gap);
        var theme = runtime.Theme;
        Style style = panel.Style;
        style.Padding = EdgeInsets.All(Pad);
        style.CornerRadius = Radius;
        style.BorderWidth = theme.Borders.Width;
        style.Shadow = theme.Elevation.Level(ElevationTokens.Overlay);
        style.BorderColor = UiColor.Border;
        style.BackgroundColor = UiColor.SurfaceRaised;
        runtime.BeginParent(panel);
        return new PopoverScope(runtime, panel);
    }
}

/// <summary>A popover between <see cref="Popover.Begin"/> and <see cref="End"/>.</summary>
public readonly struct PopoverScope
{
    private readonly BibuiRuntime _runtime;
    private readonly Box _panel;   // begun as the parent until End

    internal PopoverScope(BibuiRuntime runtime, Box panel)
    {
        _runtime = runtime;
        _panel = panel;
    }

    /// <summary>
    /// Stops building into the popover and returns its panel and what happened
    /// to it. The panel asks after what is in it, so a press on its padding
    /// stops there rather than reaching what is beneath; and it reports the
    /// pointer over it, for a caller that keeps it open while it is.
    /// </summary>
    public BibuiWidget End()
    {
        _runtime.EndParent(_panel);
        _panel.Claims = InteractionKinds.Press;
        return new BibuiWidget(_panel, _runtime.InteractionsFor(_panel));
    }
}

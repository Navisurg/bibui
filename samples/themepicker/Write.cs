using Bibui.Models;

/// <summary>
/// The frame's edits written back to the tree, at the frame's end, after the build: what a panel's view state or the
/// build's Theme says that the tree does not. Written directly, not by commands: they are UI edits, a drag or a
/// slider while it is held.
/// </summary>
static class Write
{
    public static void ModelNodeFromViewStates(AppState state)
    {
        var tree = state.Model.Tree;
        var theme = tree.Child(tree.Root, "theme")!;   // setup's: subtrees are never deleted

        //- each panel: its place while its title is dragged; a colour picker's colour when HSVA moved off the tree's
        for (int i = 0; i < state.PanelCount; i++)
        {
            ref var panel = ref state.Panels[i];
            ref var view = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrNullRef(state.Views, panel.Id);
            var node = tree.FromId(panel.Id);
            if (node is null) continue;

            if (view.Dragging)
            {
                tree.AddChildOrWrite(node, "x", Parse.StringFromLong((long)MathF.Round(panel.At.X)));
                tree.AddChildOrWrite(node, "y", Parse.StringFromLong((long)MathF.Round(panel.At.Y)));
            }

            if (panel.Shows != PanelKind.Color) continue;
            var edits = tree.FromId(panel.Edits);
            uint rgba = Read.RgbaFromHsva(view.Hsva);
            if (edits is null || rgba == view.StartRgba) continue;
            string hex = Parse.StringFromU32Hex(rgba);
            if (edits.First is { } atom) tree.SetValue(atom, hex);
            else tree.ModelNodeFromParent(edits, hex);
            view.StartRgba = rgba;
        }

        //- the theme's values the build changed: what it reads now against what the tree says
        var read = Read.ThemeFromModelNode(tree);
        if (state.Theme.Font != read.Font) tree.AddChildOrWrite(theme, "font", state.Theme.Font);
        if (state.Theme.FontSize != read.FontSize) tree.AddChildOrWrite(theme, "font_size", Parse.StringFromDouble(state.Theme.FontSize));
        if (state.Theme.HeadingSize != read.HeadingSize) tree.AddChildOrWrite(theme, "heading_size", Parse.StringFromDouble(state.Theme.HeadingSize));
        if (state.Theme.Radius != read.Radius) tree.AddChildOrWrite(theme, "radius", Parse.StringFromDouble(state.Theme.Radius));
    }

    /// <summary>The view states no panel stamped this frame: their panel is closed.</summary>
    public static void EvictViewStates(AppState state)
    {
        foreach (var (id, view) in state.Views)
            if (view.TouchedFrame != state.Frame) state.Views.Remove(id);
    }
}

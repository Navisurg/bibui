using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Bibui.Models;
using Bibui.Stdlib;
using Bibui.Text;

/// <summary>The app's setup of its tree and fonts, and the apply its commands run in.</summary>
static class App
{
    /// <summary>
    /// The app's subtrees, under the root beside scratch, made at setup before any command runs: theme with every
    /// value at its default, and floating, empty. Written as the text a save writes.
    /// </summary>
    public static void ModelNodeFromDefaults(ModelTree tree)
    {
        var theme = tree.ModelNodeFromParent(tree.Root, "theme");
        tree.ModelNodeFromParent(tree.Root, "floating");
        Parse.ModelNodeFromString(tree, theme, """
            background: "#14141aff"
            surface: "#1c1c24ff"
            text: "#e6e6eaff"
            text_weak: "#9a9aa6ff"
            hot: "#2a2a36ff"
            active: "#3b82f6ff"
            font: Inter
            font_size: 13
            heading_size: 20
            radius: 6
            """);
    }

    /// <summary>
    /// The families the font chooser offers: Inter, built into bibui, and each Liberation family found on this
    /// machine, registered with bibui's text layer from its regular and bold files.
    /// </summary>
    public static string[] FontsFromDisk()
    {
        const string Folder = "/usr/share/fonts/liberation";
        var fonts = new List<string> { "Inter" };
        foreach (var (family, stem) in new[] { ("Liberation Sans", "LiberationSans"), ("Liberation Serif", "LiberationSerif"), ("Liberation Mono", "LiberationMono") })
        {
            string regular = Path.Combine(Folder, stem + "-Regular.ttf");
            string bold = Path.Combine(Folder, stem + "-Bold.ttf");
            if (!File.Exists(regular) || !File.Exists(bold)) continue;
            FontRegistry.Register(family, File.ReadAllBytes(regular), File.ReadAllBytes(bold));
            fonts.Add(family);
        }
        return [.. fonts];
    }

    /// <summary>
    /// The theme picker's commands, applied to the tree. A command that opens a panel focuses it with a follow-up,
    /// so the log says both. A node named by an argument that is not what the command edits is refused.
    /// </summary>
    public static void Apply(AppState state, Model<Context> model, Cmd cmd, in Context ctx, Pushes<Context> push)
    {
        var tree = model.Tree;
        var theme = tree.Child(tree.Root, "theme")!;         // setup's: subtrees are never deleted
        var floating = tree.Child(tree.Root, "floating")!;

        switch (cmd)
        {
            case ThemeCmd.Theme_Open:
            {
                foreach (var open in tree.Children(floating, "panel"))
                    if (tree.ValueOfChild(open, "shows") == "theme")
                    {
                        push.Cmds.PanelFocus(Parse.StringFromNodeId(open.Id));
                        return;
                    }
                var panel = tree.ModelNodeFromParent(floating, "panel");
                tree.AddChildOrWrite(panel, "shows", "theme");
                tree.AddChildOrWrite(panel, "x", "40");
                tree.AddChildOrWrite(panel, "y", "60");
                push.Cmds.PanelFocus(Parse.StringFromNodeId(panel.Id));
                return;
            }

            case ThemeCmd.Color_Open open:
            {
                var node = tree.FromId(Parse.NodeIdFromString(open.Node));
                bool colour = node?.Value is "background" or "surface" or "text" or "text_weak" or "hot" or "active";
                if (node?.Parent != theme || !colour)
                {
                    push.Refuse($"color.open {open.Node}: not a colour of theme.");
                    return;
                }
                int count = 0;
                foreach (var each in tree.Children(floating, "panel"))
                {
                    count++;
                    if (tree.ValueOfChild(each, "shows") != "color" || tree.ValueOfChild(each, "edits") != open.Node) continue;
                    push.Cmds.PanelFocus(Parse.StringFromNodeId(each.Id));
                    return;
                }
                // Beside the theme panel, each new one a step down and right of the last so none hides another.
                var panel = tree.ModelNodeFromParent(floating, "panel");
                tree.AddChildOrWrite(panel, "shows", "color");
                tree.AddChildOrWrite(panel, "edits", Parse.StringFromNodeId(node.Id));
                tree.AddChildOrWrite(panel, "x", Parse.StringFromLong(340 + 24 * count));
                tree.AddChildOrWrite(panel, "y", Parse.StringFromLong(60 + 24 * count));
                push.Cmds.PanelFocus(Parse.StringFromNodeId(panel.Id));
                return;
            }

            case ThemeCmd.Font_Open open:
            {
                var node = tree.FromId(Parse.NodeIdFromString(open.Node));
                if (node?.Parent != theme || node.Value != "font")
                {
                    push.Refuse($"font.open {open.Node}: not theme's font.");
                    return;
                }
                foreach (var each in tree.Children(floating, "panel"))
                    if (tree.ValueOfChild(each, "shows") == "font")
                    {
                        push.Cmds.PanelFocus(Parse.StringFromNodeId(each.Id));
                        return;
                    }
                var panel = tree.ModelNodeFromParent(floating, "panel");
                tree.AddChildOrWrite(panel, "shows", "font");
                tree.AddChildOrWrite(panel, "edits", Parse.StringFromNodeId(node.Id));
                tree.AddChildOrWrite(panel, "x", "340");
                tree.AddChildOrWrite(panel, "y", "380");
                push.Cmds.PanelFocus(Parse.StringFromNodeId(panel.Id));
                return;
            }

            case ThemeCmd.Panel_Focus focus:
            {
                var panel = tree.FromId(Parse.NodeIdFromString(focus.Panel));
                if (panel?.Parent != floating || panel.Value != "panel")
                {
                    push.Refuse($"panel.focus {focus.Panel}: not a panel under floating.");
                    return;
                }
                // selected moves: off every panel, onto this one; and it goes last, drawn on top.
                foreach (var each in tree.Children(floating, "panel"))
                    tree.ReleaseModelNode(tree.Child(each, "selected"));
                tree.ModelNodeFromParent(panel, "selected");
                Dll.Remove(ref floating.First, ref floating.Last, panel);
                Dll.PushBack(ref floating.First, ref floating.Last, panel);
                return;
            }

            case ThemeCmd.Panel_Close:
            {
                var panel = tree.FromId(ctx.Panel);
                if (panel?.Parent != floating)
                {
                    push.Refuse("panel.close: no panel is selected.");
                    return;
                }
                tree.ReleaseModelNode(panel);
                if (floating.Last is { } top) push.Cmds.PanelFocus(Parse.StringFromNodeId(top.Id));
                return;
            }

            case ThemeCmd.Theme_Save save:
            {
                try
                {
                    File.WriteAllText(save.Path, Parse.StringFromModelNode(theme, ids: false));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    push.Refuse($"theme.save: not written: {e.Message}");
                }
                return;
            }

            case ThemeCmd.Theme_Load load:
            {
                string text;
                try
                {
                    text = File.ReadAllText(load.Path);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    push.Refuse($"theme.load: not read: {e.Message}");
                    return;
                }
                // Read after what is there, so a file that does not read leaves theme as it was; then the old children go.
                var oldLast = theme.Last;
                string why = Parse.ModelNodeFromString(tree, theme, text);
                if (why.Length > 0)
                {
                    push.Refuse($"theme.load {load.Path}: {why}");
                    return;
                }
                while (oldLast is not null)
                {
                    var first = theme.First!;
                    tree.ReleaseModelNode(first);
                    if (first == oldLast) break;
                }
                // A picker or chooser edits a node by its id; those ids are gone with the old children.
                bool closed = false;
                foreach (var each in tree.Children(floating, "panel"))
                {
                    string edits = tree.ValueOfChild(each, "edits");
                    if (edits.Length == 0 || tree.FromId(Parse.NodeIdFromString(edits)) is not null) continue;
                    tree.ReleaseModelNode(each);
                    closed = true;
                }
                if (closed && floating.Last is { } top) push.Cmds.PanelFocus(Parse.StringFromNodeId(top.Id));
                return;
            }

            case ThemeCmd.Font_Load load:
            {
                // Each step only while none before it refused: the file's kind, its bytes, then the text layer's read of them.
                string why = "";
                string extension = Path.GetExtension(load.Path);
                bool font = extension.Equals(".ttf", StringComparison.OrdinalIgnoreCase) || extension.Equals(".otf", StringComparison.OrdinalIgnoreCase);
                if (!font) why = "not a .ttf or .otf file";

                byte[] bytes = [];
                if (why.Length == 0)
                {
                    try
                    {
                        bytes = File.ReadAllBytes(load.Path);
                    }
                    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
                    {
                        why = "no such file";
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        why = $"not read: {e.Message}";
                    }
                }

                string family = Path.GetFileNameWithoutExtension(load.Path);
                if (why.Length == 0)
                {
                    try
                    {
                        FontRegistry.Register(family, bytes);
                    }
                    catch (ArgumentException)
                    {
                        why = "not a font bibui can read";
                    }
                }

                // Refused: said to whoever pushed it with the whole path, and, when it was pushed in a panel, under
                // that panel's font box with the file's name only, so it fits the panel.
                if (why.Length > 0)
                {
                    push.Refuse($"font.load {load.Path}: {why}.");
                    ref var view = ref CollectionsMarshal.GetValueRefOrNullRef(state.Views, ctx.Panel);
                    if (!Unsafe.IsNullRef(ref view)) view.Refusal = ($"{Path.GetFileName(load.Path)}: {why}.", Environment.TickCount64 + 3000);
                    return;
                }

                if (Array.IndexOf(state.Fonts, family) < 0) state.Fonts = [.. state.Fonts, family];
                tree.AddChildOrWrite(theme, "font", family);
                return;
            }

            case ThemeCmd.Screenshot asked:
            {
                // Held by Again until the loop has read the frame drawn after it was asked.
                if (state.ShotState == Shot.None) (state.ShotState, state.ShotPath, state.ShotWhy) = (Shot.Asked, asked.Path, "");
                if (state.ShotState == Shot.Asked)
                {
                    push.Again();
                    return;
                }
                if (state.ShotWhy.Length > 0) push.Refuse(state.ShotWhy);
                (state.ShotState, state.ShotPath, state.ShotWhy) = (Shot.None, "", "");
                return;
            }
        }
    }
}

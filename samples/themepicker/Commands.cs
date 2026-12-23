using System.ComponentModel;
using Bibui.Models;

/// <summary>
/// The theme picker's commands, beside the agent's. Every argument a string; a node by its id as the outline writes it
/// (#7). What the panels' controls change while they are held (a colour, a size, a font, a panel's place) is written to
/// the tree directly, not through these: these open, focus and close panels, save and load the theme,
/// and load a font file.
/// </summary>
[CommandSet]
public abstract partial record ThemeCmd
{
    [Description("Opens the theme panel, or focuses it when it is open.")]
    public sealed record Theme_Open : ThemeCmd;

    [Description("Opens a colour picker for a colour of the theme, or focuses the one open for it.")]
    public sealed record Color_Open([Description("The colour's node in theme, by id: background #3.")] string Node) : ThemeCmd;

    [Description("Opens the font chooser for the theme's font, or focuses it when it is open.")]
    public sealed record Font_Open([Description("The font node in theme, by id.")] string Node) : ThemeCmd;

    [Description("Makes a panel the selected one and puts it last under floating, so it is drawn on top.")]
    public sealed record Panel_Focus([Description("The panel's node, by id.")] string Panel) : ThemeCmd;

    [Description("Closes the selected panel; the one on top after it is selected.")]
    [Context.DependsOn(N.Panel)]
    public sealed record Panel_Close : ThemeCmd;

    [Description("Writes theme to a file as text.")]
    public sealed record Theme_Save([Description("The file: absolute, or from the folder the app was started in.")] string Path) : ThemeCmd;

    [Description("Reads theme from a file written by theme.save: its children replaced by the file's. Pickers whose node is gone close.")]
    public sealed record Theme_Load([Description("The file: absolute, or from the folder the app was started in.")] string Path) : ThemeCmd;

    [Description("Loads a font file, .ttf or .otf, as a family named for the file without its extension; the font chooser offers it, and it is made theme's font.")]
    public sealed record Font_Load([Description("The file: absolute, or from the folder the app was started in.")] string Path) : ThemeCmd;

    [ReadsOnly, Description("Writes the frame the window shows as a PNG: it changes no model.")]
    public sealed record Screenshot([Description("The file to write: absolute, or from the folder the app was started in.")] string Path) : ThemeCmd;
}

/// <summary>The node names a command's context names a node by: cmdgen reads [Context.DependsOn(N.Panel)] as Context.Panel.</summary>
static class N
{
    public const string Panel = "panel";
}

namespace Bibui.Commands;

// What an app says about the names its nodes have: a label and a description for people and agents, the parameters a
// node of it has (a drawer's: bitmap's w, h, fmt, each a NodeMeta of its own), the commands a menu on it offers. Written
// by the app, by hand. It describes; nothing checks a node against it. Nothing says what may stand under what: the
// shape of the tree is what the commands that write it give it, and every read is total.

/// <summary>What an app says about a name.</summary>
public sealed class NodeMeta
{
    public string Name = "";
    public string Label = "";           // a few words for people: a menu's line, an editor's field
    public string Description = "";     // what it is: for an agent (the outline's --describe), a tooltip
    public NodeMeta[] Params = [];      // its parameters, in order, the first included (bitmap's pixels, w, h, fmt; range's values, lo, hi): what a call's arguments are named when reflected (a drawer's node names its first expression, the rest by these)
    public Expr? Cell;                  // a parameter's: how a value of it is shown and edited, an expression over it (slider(it, 0, 1, 0), swatches(it)); none: as any value is
    public bool PerPart;                // a parameter's: its drawer evaluates it once per part (a player's frame, it each frame), so it has no one value to show
    public bool Container;              // a node of this name holds parts (a page, a panel), never says a value: written with braces even when its only child is a flag (panel { selected }, not panel: selected)
    public OpInfo[] Row = [];           // the commands a menu on it offers

    /// <summary>A name the app says nothing of: no label, no parameters, no row.</summary>
    public static readonly NodeMeta None = new();
}

public static class NodeMetas
{
    /// <summary>
    /// The commands of <paramref name="meta"/>'s row that <paramref name="offered"/> (the model's Offers: the context
    /// where it is drawn holds what each reads; null: every one), into <paramref name="into"/>. Allocates nothing.
    /// </summary>
    public static void RowOf(NodeMeta meta, Func<OpInfo, bool>? offered, List<OpInfo> into)
    {
        foreach (var op in meta.Row)
            if (op.Cmd is not null && (offered is null || offered(op))) into.Add(op);
    }
}

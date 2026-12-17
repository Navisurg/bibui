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
    public EvalType? ValueType;         // what its value is (its editor, and what node.set takes as a literal; null: any expression
    public bool Editable;               // node.set may write it
    public NodeMeta[] Params = [];      // the children a node of it has by its parameters, in order (a drawer's: what its call's arguments past the first are named)
    public OpInfo[] Row = [];           // the commands a menu on it offers

    /// <summary>A name the app says nothing of: no label, not editable, no row.</summary>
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

    /// <summary>Whether <paramref name="value"/> is one a node of <paramref name="meta"/> may say: any expression, unless its value type is known and the expression is a literal of another kind.</summary>
    public static bool Takes(NodeMeta meta, Expr? value)
    {
        if (meta.ValueType is not { } type || value is not Expr.Lit lit) return true;
        var v = lit.Value;
        if (type == EvalTypes.Node) return v.Type == EvalTypes.Node;
        return type.Kind switch
        {
            EvalKind.Int => v.Kind is EvalKind.Int,
            EvalKind.Real => v.Kind is EvalKind.Real or EvalKind.Int,
            EvalKind.Text => v.Kind is EvalKind.Text,
            EvalKind.Bool => v.Kind is EvalKind.Bool,
            _ => true,
        };
    }
}

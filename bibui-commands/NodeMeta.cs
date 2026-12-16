namespace Bibui.Commands;

// What an app says about the names its nodes have: the whole of its schema. A name is a constant of a class marked
// [NodeNames] (public const string View = "view"), and its attributes say what a node of it is: a label and a
// description for people and agents, the type of its value, whether a person or an agent may set it, and the
// commands a menu on it offers. cmdgen writes the table (NodeMeta[]) from them. Nothing says what may stand under
// what: the shape of the tree is what the commands that write it give it, and every read is total.

/// <summary>A class whose <c>public const string</c> fields are the names of the model's nodes; cmdgen writes its <c>Meta</c> table.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class NodeNamesAttribute : Attribute;

/// <summary>A name's node holds a value of <typeparamref name="T"/> (long, double, string, bool, NodeId; Expr: any expression): what an editor draws it with, and what node.set takes for it as a literal.</summary>
[AttributeUsage(AttributeTargets.Field)]
public sealed class ValueAttribute<T> : Attribute;

/// <summary>A name's node may be set by a person or an agent, by its id (node.set), not only by a command of the app's.</summary>
[AttributeUsage(AttributeTargets.Field)]
public sealed class EditableAttribute : Attribute;

/// <summary>The commands a menu on a node of the name offers (<c>typeof(AppCmd.Panel_Close)</c>), in order: each takes no arguments, and reads what it needs from the context where the menu is drawn.</summary>
[AttributeUsage(AttributeTargets.Field)]
public sealed class RowAttribute(params Type[] commands) : Attribute
{
    public Type[] Commands { get; } = commands;
}

/// <summary>What an app says about a name: cmdgen's, one per constant of a [NodeNames] class.</summary>
public sealed class NodeMeta
{
    public string Name = "";
    public string Label = "";           // a few words for people: a menu's line, an editor's field
    public string Description = "";     // what it is: for an agent (the outline's --describe), a tooltip
    public EvalType? ValueType;         // what its value is ([Value<T>]): its editor, and what node.set takes as a literal; null: any expression
    public bool Editable;               // node.set may write it ([Editable])
    public OpInfo[] Row = [];           // the commands a menu on it offers ([Row])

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

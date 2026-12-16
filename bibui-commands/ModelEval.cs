using Bibui.Stdlib;
namespace Bibui.Commands;

// The model, to the evaluator: a space (SpaceKinds.Model) of nodes, read by name. Its roots are symbols (scratch,
// and the app's), and a node literal, $15, is the node with id 15: a node's id is its name in any expression, stable as long
// as the node lives. What a node is to an expression is what it holds:
//
//   a container   a node with children, or with no value: its parts are its children, in order; of.name is its first
//                 child of that name ($50.title); count(x) how many it has
//   a leaf        a node with a value and no children: its value. A literal is read as itself (a number, a text); a
//                 node literal is read through, as the node it names; any other expression is held as it is written,
//                 not evaluated (the model never evaluates: a view's shows is its expression)
//
// Either way the value's place is its node (ValueId.FromModelNode), so what edits it (Eval.Write) writes there. A leaf of
// a name the app marks editable is of an editable type: it is drawn with the edit lens, and written as typed.
//
// Nothing here is particular to an app: any app's tree reads the same.

public static class ModelEval
{
    /// <summary>A container node: parts its children, a member its first child of the name.</summary>
    public static readonly EvalType NodeType = new()
    {
        Name = "node", Description = "A node of the model: its children, by name.", Kind = EvalKind.Parts,
        Member = (in Value of, string name) => NodeOf(of) is { } n
            ? Nodes.Child(n, name) is { } c ? ValueOf(Store(), c) : Value.None with { Status = Status.NoMember }
            : Value.None with { Status = Status.NodeGone },
        Count = (in Value of) => ChildCountOf(NodeOf(of)),
        Index = (in Value of, in Value at) => at is { Kind: EvalKind.Int, At: >= 0 } ? ValueOf(Store(), ChildAt(NodeOf(of), at.At)) : Value.None,
        Text = (in Value v) => NodeOf(v) is { } n ? $"{n.Name} {n.Id}" : "none",
        Label = (in Value v) => NodeOf(v) is { } n ? $"{n.Name} {n.Id}" : "none",
    };

    // The leaves an app marks editable, by what their value is: drawn with the edit lens, written as typed.
    static readonly EvalType EditableInt = new() { Name = "i64", Kind = EvalKind.Int, Editable = true };
    static readonly EvalType EditableReal = new() { Name = "f64", Kind = EvalKind.Real, Editable = true };
    static readonly EvalType EditableBool = new() { Name = "bool", Kind = EvalKind.Bool, Editable = true };
    static readonly EvalType EditableText = new() { Name = "text", Kind = EvalKind.Text, Editable = true };
    static readonly EvalType EditableExpr = new() { Name = "expr", Kind = EvalKind.Opaque, Editable = true, Text = EvalTypes.Expression.Text };

    /// <summary>
    /// Names the model in <paramref name="ctx"/>: each root of the store <paramref name="store"/> gives, by its name
    /// (scratch, and the app's: added before this is called), and its node literals ($15), each the node it names, read when evaluated.
    /// </summary>
    public static void AddSymbols(EvalContext ctx, Func<ModelStore> store)
    {
        ctx.Model = store;
        foreach (var root in store().Roots)
        {
            var name = root.Name;
            ctx.Add(name, () =>
            {
                var m = store();
                foreach (var r in m.Roots)
                    if (r.Name == name) return ValueOf(m, r.Node);
                return Value.None;
            });
        }
        ctx.AddressLiterals[EvalTypes.Node] = at => Nodes.FromId(store(), at.AsNodeId) is { } n
            ? ValueOf(store(), n) : Value.None with { Status = Status.NodeGone };
    }

    /// <summary>How many node literals a read follows ($16 saying $17 saying …) before it gives up: a node that names itself, or a ring of them, reads as none (Status.TooDeep), never round and round.</summary>
    public const int MaxThrough = 8;

    /// <summary><paramref name="node"/> as an expression reads it: a container, or its value (see above); none for nil.</summary>
    public static Value ValueOf(ModelStore m, ModelNode? node)
    {
        for (int through = 0; through <= MaxThrough; through++)
        {
            if (node is null) return Value.None;
            var place = ValueId.FromModelNode(node.Id.Value);
            if (node.Value is null || node.First is not null) return new Value(NodeType, 0, place, 0, node);
            bool editable = Nodes.MetaOf(m, node).Editable;
            if (node.Value is not Expr.Lit lit)
                return new Value(editable ? EditableExpr : EvalTypes.Expression, 0, place, 0, node.Value);
            var v = lit.Value;
            if (v.Type == EvalTypes.Node)   // a node literal: the node it names, read through
            {
                node = Nodes.FromId(m, v.AsNodeId);
                if (node is null) return Value.None with { Status = Status.NodeGone };
                continue;
            }
            var type = !editable ? v.Type : v.Kind switch
            {
                EvalKind.Int => EditableInt,
                EvalKind.Real => EditableReal,
                EvalKind.Bool => EditableBool,
                EvalKind.Text => EditableText,
                _ => v.Type,
            };
            return v with { Type = type, Id = place };
        }
        return Value.None with { Status = Status.TooDeep };
    }

    /// <summary>The node <paramref name="v"/> is as a container (its Holder, while it still has the id the value names); null for anything else, or a node released.</summary>
    public static ModelNode? NodeOf(in Value v) =>
        v.Holder is ModelNode n && v.Id[0] == SpaceKinds.Model && n.Id.Value == v.Id[1] && n.Id.Value != 0 ? n : null;

    /// <summary>Whether <paramref name="v"/> is a container node, as it is now.</summary>
    public static bool IsNode(in Value v) => NodeOf(v) is not null;

    /// <summary>The id of the node a value's place is: a container's, a leaf's; none for anything else.</summary>
    public static NodeId IdOf(in Value v) => v.Id[0] == SpaceKinds.Model ? new(v.Id[1]) : default;

    /// <summary>
    /// What node.set does: <paramref name="node"/>, or with <paramref name="key"/> its child of that name (made when it
    /// has none), says <paramref name="value"/> from here on, kept as written (the model never evaluates). Why not, and
    /// nothing made or written: a node gone, a name the app does not mark editable, a literal its value type does not
    /// take (NodeMetas.Takes); "" when written. Checked before anything is made.
    /// </summary>
    public static string Set(ModelStore m, ModelNode? node, string key, Expr? value)
    {
        if (node is null) return "no such node: it is gone, or never was.";
        var target = key.Length == 0 ? node : Nodes.Child(node, key);
        var name = key.Length == 0 ? node.Name : key;
        var meta = key.Length == 0 ? Nodes.MetaOf(m, node) : Nodes.MetaOfChild(m, node, key);
        if (!meta.Editable) return $"{name} is not editable: a command of the app's sets it.";
        if (!NodeMetas.Takes(meta, value)) return $"{name} takes a {meta.ValueType!.Name}.";
        if (target is null)
        {
            target = Nodes.ModelNodeFromStore(m, node, key);
            Dll.PushBack(ref node.First, ref node.Last, target);
            target.Parent = node;
        }
        target.Value = value;
        return "";
    }

    // The store the selected context reads; an empty one outside a context that reads a model.
    static ModelStore Store() => Eval.Current?.Model?.Invoke() ?? NoStore;

    static readonly ModelStore NoStore = Nodes.NewStore();

    // How many children a node has: a node's count, as an array's.
    static long ChildCountOf(ModelNode? node)
    {
        long n = 0;
        for (var c = node?.First; c is not null; c = c.Next) n++;
        return n;
    }

    // A node's at-th child; null past the last.
    static ModelNode? ChildAt(ModelNode? node, long at)
    {
        long i = 0;
        for (var c = node?.First; c is not null; c = c.Next, i++)
            if (i == at) return c;
        return null;
    }
}

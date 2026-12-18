using Bibui.Stdlib;
namespace Bibui.Commands;

// The model, to the evaluator: a space (SpaceKinds.Model) of nodes, read by name. The subtrees under its root are symbols (scratch,
// and the app's), and a node literal, $15, is the node with id 15: a node's id is its name in any expression, stable as long
// as the node lives. What a node is to an expression is what it holds:
//
//   a container   a node with children that is no named value: its parts are its children, in order; of.name is
//                 its first child of that name ($50.title); count(x) how many it has
//   a leaf        a named value (title: "nir", its atom child: Nodes.AtomOf, and nothing else) or an atom: what it
//                 says. A literal is read as itself (a number, a text); a
//                 node literal is read through, as the node it names; any other expression is held as it is written,
//                 not evaluated (the model never evaluates: a view's shows is its expression)
//
// Either way the value's place is its node (ValueId.FromModelNode), so what edits it (Eval.Write) writes there. Every
// leaf is of an editable type: drawn as one to edit, written as typed (node.set). Metadata describes; it checks nothing.
//
// Nothing here is particular to an app: any app's tree reads the same.

public static class ModelEval
{
    /// <summary>A container node: parts its children, a member its first child of the name.</summary>
    public static readonly EvalType NodeType = new()
    {
        Name = "node", Description = "A node of the model: its children, by name.", Kind = EvalKind.Parts,
        Member = (in Value of, string name) => NodeOf(of) is { } n
            ? ModelNow().Child(n, name) is { } c ? ValueOf(ModelNow(), c) : Value.None with { Status = Status.NoMember }
            : Value.None with { Status = Status.NodeGone },
        Count = (in Value of) => ChildCountOf(NodeOf(of)),
        Index = (in Value of, in Value at) => at is { Kind: EvalKind.Int, At: >= 0 } ? ValueOf(ModelNow(), ChildAt(NodeOf(of), at.At)) : Value.None,
        Text = (in Value v) => NodeOf(v) is { } n ? $"{Nodes.NameOf(n)} {n.Id}" : "none",
        Label = (in Value v) => NodeOf(v) is { } n ? $"{Nodes.NameOf(n)} {n.Id}" : "none",
    };

    // A leaf, by what its value is: drawn as one to edit, written as typed.
    static readonly EvalType EditableInt = new() { Name = "i64", Kind = EvalKind.Int, Editable = true };
    static readonly EvalType EditableReal = new() { Name = "f64", Kind = EvalKind.Real, Editable = true };
    static readonly EvalType EditableBool = new() { Name = "bool", Kind = EvalKind.Bool, Editable = true };
    static readonly EvalType EditableText = new() { Name = "text", Kind = EvalKind.Text, Editable = true };
    static readonly EvalType EditableExpr = new() { Name = "expr", Kind = EvalKind.Opaque, Editable = true, Text = EvalTypes.Expression.Text };

    /// <summary>
    /// Names the model in <paramref name="ctx"/>: each subtree under the root of the model <paramref name="model"/> gives,
    /// by its name (scratch, and the app's: made before this is called), and its node literals ($15), each the node it
    /// names, read when evaluated.
    /// </summary>
    public static void AddSymbols(EvalContext ctx, Func<Model> model)
    {
        ctx.Model = model;
        for (var subtree = model().Root.First; subtree is not null; subtree = subtree.Next)
        {
            var name = Nodes.NameOf(subtree);
            ctx.Add(name, () => model() is var m && m.Child(m.Root, name) is { } found ? ValueOf(m, found) : Value.None);
        }
        ctx.AddressLiterals[EvalTypes.Node] = at => model().FromId(at.AsNodeId) is { } n
            ? ValueOf(model(), n) : Value.None with { Status = Status.NodeGone };
    }

    /// <summary>How many node literals a read follows ($16 saying $17 saying …) before it gives up: a node that names itself, or a ring of them, reads as none (Status.TooDeep), never round and round.</summary>
    public const int MaxThrough = 8;

    /// <summary><paramref name="node"/> as an expression reads it: a container, or its value (see above); none for nil.</summary>
    public static Value ValueOf(Model m, ModelNode? node)
    {
        for (int through = 0; through <= MaxThrough; through++)
        {
            if (node is null) return Value.None;
            var place = ValueId.FromModelNode(node.Id.Value);
            var atom = Nodes.AtomOf(node);
            bool leaf = node.First is null || (atom is not null && atom.Next is null);
            if (!leaf) return new Value(NodeType, 0, place, 0, node);
            var said = atom?.Value ?? node.Value;
            if (said is not Expr.Lit lit)
                return new Value(EditableExpr, 0, place, 0, said);
            var v = lit.Value;
            if (v.Type == EvalTypes.Node)   // a node literal: the node it names, read through
            {
                node = m.FromId(v.AsNodeId);
                if (node is null) return Value.None with { Status = Status.NodeGone };
                continue;
            }
            var type = v.Kind switch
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
    /// has none), says <paramref name="value"/> from here on, kept as written (the model never evaluates). Why not: a
    /// node gone; "" when written. Nothing is checked against the name's metadata: it describes.
    /// </summary>
    public static string Set(Model m, ModelNode? node, string key, Expr? value)
    {
        if (node is null) return "no such node: it is gone, or never was.";
        var target = key.Length == 0 ? node : m.Child(node, key) ?? m.ModelNodeFromParent(node, key);
        if (target.First is null && key.Length == 0 && Nodes.NameOf(target).Length == 0) target.Value = value ?? Nodes.Nothing;   // an atom: itself
        else m.SetExpr(target, value);
        return "";
    }

    // The model the selected context reads; an empty one outside a context that reads a model.
    static Model ModelNow() => Eval.Current?.Model?.Invoke() ?? NoModel;

    static readonly Model NoModel = Nodes.NewModel();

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

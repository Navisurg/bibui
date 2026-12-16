using System.Text;

namespace Bibui.Commands;

// The tree as text, and back: what a client reads (model.get's outline), what a root is saved as, and what a test
// compares. A node a line, its children indented under it in braces:
//
//   page #15 {
//     title #16: "Cases"
//     panel #49 {
//       view #50 {
//         shows #51: grid(cases.keys)
//       }
//     }
//   }
//
// Its name; its id (#15), in an outline only: on disk a node is new when it is read, so its id is the store's then; its
// value after a colon, as the expression prints (Exprs.Text) and the parser reads it back (ExpParser). An outline may
// mark what changed since a generation (*: the node's own Gen is newer; its subtree's is said by the * of what is under
// it), say what each name is (--describe: its label, description, and what a menu on it offers), and stop at a depth
// (… N under it).

public static class ModelText
{
    /// <summary>How an outline is written: ids, how deep, what changed since, and whether each name is described.</summary>
    public readonly record struct Outline(bool Ids = true, int Depth = int.MaxValue, long Since = -1, bool Describe = false);

    /// <summary><paramref name="node"/> and what is under it, as text, into <paramref name="into"/>.</summary>
    public static void Write(StringBuilder into, ModelStore m, ModelNode node, in Outline how, int level = 0)
    {
        if (node == Nodes.Nil) return;
        into.Append(' ', 2 * level).Append(node.Name);
        if (how.Ids) into.Append(" #").Append(node.Id.Value);
        if (node.Value is { } value) into.Append(": ").Append(Exprs.Text(value));
        if (how.Since >= 0 && node.Gen > how.Since) into.Append(" *");
        if (how.Describe && Nodes.MetaOf(m, node) is { } meta) Describe(into, meta);
        if (node.First == Nodes.Nil)
        {
            into.Append('\n');
            return;
        }
        if (level >= how.Depth)
        {
            into.Append(" { … ").Append(Nodes.ChildCount(node)).Append(" }\n");
            return;
        }
        into.Append(" {\n");
        for (var c = node.First; c != Nodes.Nil; c = c.Next) Write(into, m, c, how, level + 1);
        into.Append(' ', 2 * level).Append("}\n");
    }

    // What a name is, after its line: // its label: its description [editable] [value type] → the commands a menu on it offers.
    static void Describe(StringBuilder into, NodeMeta meta)
    {
        into.Append("   // ").Append(meta.Label);
        if (meta.Description.Length > 0) into.Append(": ").Append(meta.Description);
        if (meta.Editable) into.Append(" [editable]");
        if (meta.ValueType is { } type) into.Append(" [").Append(type.Name).Append(']');
        foreach (var op in meta.Row) into.Append(" → ").Append(op.Wire);
    }

    /// <summary>The children of a root as saved: no ids, no marks.</summary>
    public static string Save(ModelStore m, ModelNode root)
    {
        var text = new StringBuilder();
        for (var c = root.First; c != Nodes.Nil; c = c.Next) Write(text, m, c, new Outline(Ids: false));
        return text.ToString();
    }

    /// <summary>
    /// <paramref name="text"/>, as Save writes it, read under <paramref name="parent"/> (after what is there): each line a
    /// node made. Null, or why not: a line that is no node (its number), a value that does not parse (the parser's
    /// description), braces that do not close. What was read before the line that does not is kept.
    /// </summary>
    public static string? Load(ModelStore m, ModelNode parent, string text)
    {
        var at = parent;
        int line = 0;
        foreach (var raw in text.Split('\n'))
        {
            line++;
            var s = raw.Trim();
            if (s.Length == 0) continue;
            if (s == "}")
            {
                if (at == parent) return $"line {line}: a }} that closes nothing.";
                at = at.Parent;
                continue;
            }
            bool opens = s.EndsWith('{');
            if (opens) s = s[..^1].TrimEnd();
            int colon = s.IndexOf(':');
            var head = colon < 0 ? s : s[..colon].TrimEnd();
            int hash = head.IndexOf(" #", StringComparison.Ordinal);
            var name = hash < 0 ? head : head[..hash];
            if (name.Length == 0 || name.Contains(' ')) return $"line {line}: '{raw.Trim()}' is no node: a name, then : and its value.";
            Expr? value = null;
            if (colon >= 0)
            {
                var written = s[(colon + 1)..].Trim();
                value = ExpParser.Parse(written, out var error);
                if (value is null) return $"line {line}: {ExpParser.Describe(written, error)}";
            }
            var node = Nodes.New(m, at, name, value);
            if (opens) at = node;
        }
        return at == parent ? null : "the text ends inside a node's braces.";
    }

    /// <summary>Each root with a file, written to it: what is under it, as Save writes it.</summary>
    public static void SaveRoots(ModelStore m)
    {
        foreach (var root in m.Roots)
            if (root.File is { } file) File.WriteAllText(file, Save(m, root.Node));
    }

    /// <summary>Each root with a file that is there, read from it in place of what it holds; null, or why one does not read.</summary>
    public static string? LoadRoots(ModelStore m)
    {
        foreach (var root in m.Roots)
        {
            if (root.File is not { } file || !File.Exists(file)) continue;
            Nodes.ReleaseChildren(m, root.Node);
            if (Load(m, root.Node, File.ReadAllText(file)) is { } why) return $"{file}: {why}";
        }
        return null;
    }

    /// <summary>
    /// The node a path names: its first step a root's name or a node's id (#50), then each a child's name (its first of
    /// that name) or id; nil for none. An empty path is nil.
    /// </summary>
    public static ModelNode NodeFromPath(ModelStore m, string path)
    {
        var node = Nodes.Nil;
        bool first = true;
        foreach (var step in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (NodeId.TryParse(step, out var id)) node = Nodes.FromId(m, id) is var n && (first || n.Parent == node) ? n : Nodes.Nil;
            else node = first ? Nodes.Root(m, step) : Nodes.Child(node, step);
            first = false;
            if (node == Nodes.Nil) return node;
        }
        return node;
    }
}

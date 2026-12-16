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
// it, or, past the depth, by a * on the … N that stands for it), say what each name is (--describe: its label,
// description, and what a menu on it offers), and stop at a depth (… N under it). Scratch has no generations: nothing
// in it is marked. A line that starts with // is a comment, skipped when read.

public static class ModelText
{
    /// <summary>How an outline is written: ids, how deep, what changed since, and whether each name is described. <c>new Outline()</c> is every default: ids, all of it, nothing marked or described.</summary>
    public readonly record struct Outline(bool Ids = true, int Depth = int.MaxValue, long Since = -1, bool Describe = false)
    {
        public Outline() : this(true, int.MaxValue, -1, false) { }
    }

    /// <summary><paramref name="node"/> and what is under it, as text, into <paramref name="into"/>.</summary>
    public static void Write(StringBuilder into, ModelStore m, ModelNode node, in Outline how, int level = 0)
    {
        if (node == Nodes.Nil) return;
        into.Append(' ', 2 * level).Append(node.Name);
        if (how.Ids) into.Append(" #").Append(node.Id.Value);
        if (node.Value is { } value) into.Append(": ").Append(Exprs.Text(value));
        if (how.Since >= 0 && node.Gen > how.Since) into.Append(" *");
        if (how.Describe && Nodes.MetaOf(m, node) is var meta && meta != NodeMeta.None) Describe(into, meta);
        if (node.First == Nodes.Nil)
        {
            into.Append('\n');
            return;
        }
        if (level >= how.Depth)
        {
            into.Append(" { … ").Append(Nodes.ChildCount(node));
            if (how.Since >= 0 && node.TreeGen > how.Since) into.Append(" *");   // something under it changed
            into.Append(" }\n");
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

    /// <summary>One node as read: how deep (0 under where it is read), its name and its value.</summary>
    public readonly record struct Read(int Depth, string Name, Expr? Value);

    /// <summary>
    /// <paramref name="text"/>, as Save writes it, read into <paramref name="into"/>, a node a line in order, nothing made;
    /// "" when it all reads, or why not: a line that is no node (its number: a name that does not read back, a value
    /// that does not parse), a brace that closes nothing, braces left open.
    /// </summary>
    public static string Parse(string text, List<Read> into)
    {
        int depth = 0, line = 0;
        foreach (var raw in text.Split('\n'))
        {
            line++;
            var s = raw.Trim();
            if (s.Length == 0 || s.StartsWith("//", StringComparison.Ordinal)) continue;
            if (s == "}")
            {
                if (depth == 0) return $"line {line}: a }} that closes nothing.";
                depth--;
                continue;
            }
            bool opens = s.EndsWith('{');
            if (opens) s = s[..^1].TrimEnd();
            int colon = s.IndexOf(':');
            var head = colon < 0 ? s : s[..colon].TrimEnd();
            int hash = head.IndexOf(" #", StringComparison.Ordinal);
            var name = hash < 0 ? head : head[..hash];
            if (!Nodes.IsName(name)) return $"line {line}: '{raw.Trim()}' is no node: a name (letters, digits and _), then : and its value.";
            Expr? value = null;
            if (colon >= 0)
            {
                var written = s[(colon + 1)..].Trim();
                value = ExpParser.Parse(written, out var error);
                if (value is null) return $"line {line}: {ExpParser.Describe(written, error)}";
            }
            into.Add(new Read(depth, name, value));
            if (opens) depth++;
        }
        return depth == 0 ? "" : "the text ends inside a node's braces.";
    }

    /// <summary>
    /// <paramref name="text"/>, as Save writes it, read under <paramref name="parent"/> (after what is there): each line a
    /// node made. "" when made, or why not (<see cref="Parse"/>): then nothing is made.
    /// </summary>
    public static string Load(ModelStore m, ModelNode parent, string text)
    {
        var read = new List<Read>();
        var why = Parse(text, read);
        if (why.Length > 0) return why;
        Make(m, parent, read);
        return "";
    }

    // The nodes read, made under parent, in order.
    static void Make(ModelStore m, ModelNode parent, List<Read> read)
    {
        var at = parent;
        int depth = 0;
        ModelNode last = Nodes.Nil;
        foreach (var r in read)
        {
            for (; depth < r.Depth; depth++) at = last;
            for (; depth > r.Depth; depth--) at = at.Parent;
            last = Nodes.New(m, at, r.Name, r.Value);
        }
    }

    /// <summary>Each root with a file, written to it: what is under it, as Save writes it; written beside it first and moved over, so a file is whole or as it was.</summary>
    public static void SaveRoots(ModelStore m)
    {
        foreach (var root in m.Roots)
            if (root.File is { } file)
            {
                var beside = file + ".new";
                File.WriteAllText(beside, Save(m, root.Node));
                File.Move(beside, file, overwrite: true);
            }
    }

    /// <summary>
    /// Each root with a file that is there, read from it in place of what it holds: read first, and only what reads
    /// whole replaces what was there. "" when every one read, or why one does not (its file, then why): that root is as it was.
    /// </summary>
    public static string LoadRoots(ModelStore m)
    {
        var read = new List<Read>();
        foreach (var root in m.Roots)
        {
            if (root.File is not { } file || !File.Exists(file)) continue;
            read.Clear();
            var why = Parse(File.ReadAllText(file), read);
            if (why.Length > 0) return $"{file}: {why}";
            Nodes.ReleaseChildren(m, root.Node);
            Make(m, root.Node, read);
        }
        return "";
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

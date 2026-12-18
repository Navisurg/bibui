using Bibui.Stdlib;
using System.Text;

namespace Bibui.Commands;

// The tree as text, and back: what a client reads (model.get's outline), what a subtree is saved as, and what a test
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
// A node is its value (a symbol: its name; any other expression as it prints, Exprs.Text, and the parser reads it back,
// ExpParser), then its id (#15), in an outline only: on disk a node is new when it is read, so its id is the store's
// then. What a named value says (its atom child: Nodes.AtomOf) is written after a colon on its line, not as a line of
// its own; a flag (an atom that is a symbol) is its name alone. A node whose only child is a container named by a symbol
// (a reflected call: values { range { … } }) is written on one line with it, values: range { … }, and read back the
// same; a name its metadata says is a container is written with braces even when its only child is a flag. An outline may
// say what each name is (--describe: its label, description, and what a menu on it offers), and stop at a depth (… N
// under it). What a command changed, a reader sees by getting a subtree before it and after. A line that starts with
// // is a comment, skipped when read.

public static class ModelText
{
    /// <summary>How an outline is written: ids, how deep, and whether each name is described. <c>new Outline()</c> is every default: ids, all of it, nothing described.</summary>
    public readonly record struct Outline(bool Ids = true, int Depth = int.MaxValue, bool Describe = false)
    {
        public Outline() : this(true, int.MaxValue, false) { }
    }

    /// <summary><paramref name="node"/> and what is under it, as text, into <paramref name="into"/>.</summary>
    public static void Write(StringBuilder into, Model m, ModelNode? node, in Outline how, int level = 0)
    {
        if (node is null) return;
        into.Append(' ', 2 * level).Append(Exprs.Text(node.Value));
        if (how.Ids) into.Append(" #").Append(node.Id.Value);
        var meta = Nodes.MetaOf(m, node);
        var said = meta.Container ? null : Nodes.AtomOf(node);
        if (said is not null) into.Append(": ").Append(Exprs.Text(said.Value));
        // a holder of one call: written on its line with it, the call's parts under both; a container (the metadata's)
        // holds parts, so neither it nor what it holds is written so (layout { page { … } })
        if (said is null && !meta.Container && node.First is { Next: null, Value: Expr.Name, First: not null } held && Nodes.AtomOf(held) is null
            && !Nodes.MetaOf(m, held).Container)
        {
            into.Append(": ").Append(Exprs.Text(held.Value));
            if (how.Ids) into.Append(" #").Append(held.Id.Value);
            node = held;
        }
        if (how.Describe && meta != NodeMeta.None) Describe(into, meta);
        var rest = said is null ? node.First : said.Next;
        if (rest is null)
        {
            into.Append('\n');
            return;
        }
        if (level >= how.Depth)
        {
            int count = 0;
            for (var c = rest; c is not null; c = c.Next) count++;
            into.Append(" { … ").Append(count).Append(" }\n");
            return;
        }
        into.Append(" {\n");
        for (var c = rest; c is not null; c = c.Next) Write(into, m, c, how, level + 1);
        into.Append(' ', 2 * level).Append("}\n");
    }

    // What a name is, after its line: // its label: its description → the commands a menu on it offers.
    static void Describe(StringBuilder into, NodeMeta meta)
    {
        into.Append("   // ").Append(meta.Label);
        if (meta.Description.Length > 0) into.Append(": ").Append(meta.Description);
        foreach (var op in meta.Row) into.Append(" → ").Append(op.Wire);
    }

    /// <summary>The children of a node (a subtree of the app's) as saved: no ids, no marks.</summary>
    public static string Save(Model m, ModelNode node)
    {
        var text = new StringBuilder();
        for (var c = node.First; c is not null; c = c.Next) Write(text, m, c, new Outline(Ids: false));
        return text.ToString();
    }

    /// <summary>One node as read: how deep (0 under where it is read), what it is (a symbol, or an atom's expression), and what it says (after a colon: its atom child), none for none.</summary>
    public readonly record struct Read(int Depth, Expr Head, Expr? Said);

    /// <summary>
    /// <paramref name="text"/>, as Save writes it, read into <paramref name="into"/>, a node a line in order, nothing made;
    /// "" when it all reads, or why not: a line that is no node (its number: a name that does not read back, a value
    /// that does not parse), a brace that closes nothing, braces left open.
    /// </summary>
    public static string Parse(string text, List<Read> into)
    {
        int depth = 0, line = 0;
        var opened = new Stack<int>();   // how many levels each open brace opened: 2 for a holder written with its call
        foreach (var raw in text.Split('\n'))
        {
            line++;
            var s = raw.Trim();
            if (s.Length == 0 || s.StartsWith("//", StringComparison.Ordinal)) continue;
            if (s == "}")
            {
                if (opened.Count == 0) return $"line {line}: a }} that closes nothing.";
                depth -= opened.Pop();
                continue;
            }
            bool opens = s.EndsWith('{');
            if (opens) s = s[..^1].TrimEnd();
            int colon = s.IndexOf(':');
            var head = colon < 0 ? s : s[..colon].TrimEnd();
            int hash = head.IndexOf(" #", StringComparison.Ordinal);
            var name = hash < 0 ? head : head[..hash];
            Expr? what = Nodes.IsName(name) ? new Expr.Name(name) : colon < 0 && !opens ? ExpParser.Parse(name, out _) : null;
            if (what is null) return $"line {line}: '{raw.Trim()}' is no node: a name (letters, digits and _), then : and its value.";
            Expr? value = null;
            if (colon >= 0)
            {
                var written = s[(colon + 1)..].Trim();
                int writtenHash = written.IndexOf(" #", StringComparison.Ordinal);
                var held = writtenHash < 0 ? written : written[..writtenHash];
                if (opens && Nodes.IsName(held))
                {
                    // a holder of one call (values: range { … }): the holder, then the call under it, its parts under that
                    into.Add(new Read(depth, what, null));
                    into.Add(new Read(depth + 1, new Expr.Name(held), null));
                    depth += 2;
                    opened.Push(2);
                    continue;
                }
                value = ExpParser.Parse(written, out var error);
                if (value is null) return $"line {line}: {ExpParser.Describe(written, error)}";
            }
            into.Add(new Read(depth, what, value));
            if (opens)
            {
                depth++;
                opened.Push(1);
            }
        }
        return depth == 0 ? "" : "the text ends inside a node's braces.";
    }

    /// <summary>
    /// <paramref name="text"/>, as Save writes it, read under <paramref name="parent"/> (after what is there): each line a
    /// node made. "" when made, or why not (<see cref="Parse"/>): then nothing is made.
    /// </summary>
    public static string Load(Model m, ModelNode parent, string text)
    {
        var read = new List<Read>();
        var why = Parse(text, read);
        if (why.Length > 0) return why;
        Make(m, parent, read);
        return "";
    }

    // The nodes read, made under parent, in order.
    static void Make(Model m, ModelNode parent, List<Read> read)
    {
        var at = parent;
        int depth = 0;
        ModelNode last = parent;
        foreach (var r in read)
        {
            for (; depth < r.Depth; depth++) at = last;
            for (; depth > r.Depth; depth--) at = at.Parent!;
            last = r.Head is Expr.Name name ? m.ModelNodeFromParent(at, name.Id, r.Said) : m.AtomFromParent(at, r.Head);
        }
    }

    /// <summary>What is under <paramref name="node"/> (a subtree of the app's), written to <paramref name="file"/> as Save writes it: beside it first and moved over, so the file is whole or as it was.</summary>
    public static void SaveFile(Model m, ModelNode node, string file)
    {
        var beside = file + ".new";
        File.WriteAllText(beside, Save(m, node));
        File.Move(beside, file, overwrite: true);
    }

    /// <summary>
    /// <paramref name="file"/> read into <paramref name="node"/> in place of what it holds: read first, and only what
    /// reads whole replaces what was there. "" when read, or why not (the file, then why): the node is as it was. Nothing
    /// for a file that is not there.
    /// </summary>
    public static string LoadFile(Model m, ModelNode node, string file)
    {
        if (!File.Exists(file)) return "";
        var read = new List<Read>();
        var why = Parse(File.ReadAllText(file), read);
        if (why.Length > 0) return $"{file}: {why}";
        while (node.First is { } first) m.ReleaseModelNode(first);
        Make(m, node, read);
        return "";
    }

    /// <summary>
    /// The node a path names: its first step a subtree's name (a child of the root: scratch, an app's) or a node's id
    /// (#50), then each a child's name (its first of that name) or id; null for none. An empty path is null.
    /// </summary>
    public static ModelNode? NodeFromPath(Model m, string path)
    {
        ModelNode? node = null;
        bool first = true;
        foreach (var step in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (NodeId.TryParse(step, out var id)) node = m.ById.GetValueOrDefault(id) is { } n && (first || n.Parent == node) ? n : null;
            else node = Nodes.FirstNamed(first ? m.Root : node!, step);
            first = false;
            if (node is null) return null;
        }
        return node;
    }
}

using System.Text;

namespace Bibui.Commands;

// The tree as text, and back: what a client reads (model.get's outline), what a subtree is saved as, and what a test
// compares. A node a line, its children indented under it in braces:
//
//   page #15 {
//     title #16: Cases #17
//     selected #18
//     panel #49 {
//       view #50: "two words" #51
//     }
//   }
//
// A node is its string, then its id (#15), in an outline only: on disk a node is new when it is read, so its id is the
// store's then. A node whose one child is an atom (a named value) is written on one line with it, after a colon, the
// atom's id after it in an outline; an atom alone is itself (selected); any other node with children has them in braces,
// as has a node whose name the metadata says is a container, even with one atom under it (panel { selected }). An
// outline may say what each name is (--describe: its label, description, and what a menu on it offers), and stop at a
// depth (… N under it). A line that starts with // is a comment, skipped when read.
//
// A string is written as it is, or quoted: one that would not read back as written (empty, with whitespace or a control
// character, a :, {, }, # or ", or that starts with //) is written in quotes, a " as \", a \ as \\, a newline as \n, a
// return as \r, a tab as \t. A command line's arguments are written by the same rule (CmdText), so one rule covers both.

public static class ModelText
{
    //- a string: written, read

    /// <summary>Whether <paramref name="s"/> is written in quotes: it would not read back as written bare.</summary>
    public static bool NeedsQuotes(NodeString s)
    {
        if (s.Length == 0 || s.StartsWith("//", StringComparison.Ordinal)) return true;
        foreach (var c in s)
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c is ':' or '{' or '}' or '#' or '"') return true;
        return false;
    }

    /// <summary><paramref name="s"/> as it is written: as it is, or quoted with escapes (see above).</summary>
    public static void AppendString(StringBuilder into, NodeString s)
    {
        if (!NeedsQuotes(s))
        {
            into.Append(s);
            return;
        }
        into.Append('"');
        foreach (var c in s)
        {
            if (c == '"') into.Append("\\\"");
            else if (c == '\\') into.Append("\\\\");
            else if (c == '\n') into.Append("\\n");
            else if (c == '\r') into.Append("\\r");
            else if (c == '\t') into.Append("\\t");
            else into.Append(c);
        }
        into.Append('"');
    }

    /// <summary>
    /// The string written at <paramref name="at"/> in <paramref name="line"/>, after any whitespace: quoted (its escapes
    /// read), or bare up to whitespace, :, {, } or ". <paramref name="at"/> moves past it. False, with why, when there is
    /// none there, or a quote is not closed, or an escape is none of \" \\ \n \r \t.
    /// </summary>
    public static bool ReadString(string line, ref int at, out NodeString s, out string why)
    {
        (s, why) = ("", "");
        at = SkipSpace(line, at);
        if (at >= line.Length || line[at] is ':' or '{' or '}')
        {
            why = "a string was expected.";
            return false;
        }
        if (line[at] != '"')
        {
            int start = at;
            while (at < line.Length && !char.IsWhiteSpace(line[at]) && line[at] is not (':' or '{' or '}' or '"')) at++;
            s = line[start..at];
            return true;
        }
        var text = new StringBuilder();
        for (at++; at < line.Length; at++)
        {
            char c = line[at];
            if (c == '"')
            {
                at++;
                s = text.ToString();
                return true;
            }
            if (c != '\\')
            {
                text.Append(c);
                continue;
            }
            at++;
            char escaped = at < line.Length ? line[at] : ' ';
            if (escaped == '"') text.Append('"');
            else if (escaped == '\\') text.Append('\\');
            else if (escaped == 'n') text.Append('\n');
            else if (escaped == 'r') text.Append('\r');
            else if (escaped == 't') text.Append('\t');
            else
            {
                why = $"\\{escaped} is no escape: \\\" \\\\ \\n \\r \\t.";
                return false;
            }
        }
        why = "a quote is not closed.";
        return false;
    }

    /// <summary>The first place at or after <paramref name="at"/> in <paramref name="line"/> that is no whitespace; its length for none.</summary>
    public static int SkipSpace(string line, int at)
    {
        while (at < line.Length && char.IsWhiteSpace(line[at])) at++;
        return at;
    }

    //- the tree: written

    /// <summary>How an outline is written: ids, how deep, and whether each name is described. <c>new Outline()</c> is every default: ids, all of it, nothing described.</summary>
    public readonly record struct Outline(bool Ids = true, int Depth = int.MaxValue, bool Describe = false)
    {
        public Outline() : this(true, int.MaxValue, false) { }
    }

    /// <summary><paramref name="node"/> and what is under it, as text, into <paramref name="into"/>.</summary>
    public static void Write(StringBuilder into, Model m, ModelNode? node, in Outline how, int level = 0)
    {
        if (node is null) return;
        into.Append(' ', 2 * level);
        AppendString(into, node.Value);
        if (how.Ids) into.Append(" #").Append(node.Id.Value);
        var meta = Nodes.MetaOf(m, node);
        // a named value: its one child an atom, on its line after a colon; not for a name the metadata says is a container
        bool named = node.First is { First: null, Next: null } && !meta.Container;
        if (named)
        {
            var atom = node.First!;
            into.Append(": ");
            AppendString(into, atom.Value);
            if (how.Ids) into.Append(" #").Append(atom.Id.Value);
        }
        if (how.Describe && meta != NodeMeta.None) Describe(into, meta);
        if (named || node.First is null)
        {
            into.Append('\n');
            return;
        }
        if (level >= how.Depth)
        {
            int count = 0;
            for (var c = node.First; c is not null; c = c.Next) count++;
            into.Append(" { … ").Append(count).Append(" }\n");
            return;
        }
        into.Append(" {\n");
        for (var c = node.First; c is not null; c = c.Next) Write(into, m, c, how, level + 1);
        into.Append(' ', 2 * level).Append("}\n");
    }

    // What a name is, after its line: // its label: its description → the commands a menu on it offers.
    static void Describe(StringBuilder into, NodeMeta meta)
    {
        into.Append("   // ").Append(meta.Label);
        if (meta.Description.Length > 0) into.Append(": ").Append(meta.Description);
        foreach (var op in meta.Row) into.Append(" → ").Append(op.Wire);
    }

    /// <summary>The children of a node (a subtree of the app's) as saved: no ids.</summary>
    public static string Save(Model m, ModelNode node)
    {
        var text = new StringBuilder();
        for (var c = node.First; c is not null; c = c.Next) Write(text, m, c, new Outline(Ids: false));
        return text.ToString();
    }

    //- the tree: read

    /// <summary>One node as read: how deep (0 under where it is read), and its string. A named value is two: its name, and its atom one deeper.</summary>
    public readonly record struct Read(int Depth, NodeString Value);

    /// <summary>
    /// <paramref name="text"/>, as Save (or an outline) writes it, read into <paramref name="into"/>, a node at a time in
    /// order, nothing made; "" when it all reads, or why not: a line that is no node (its number, and why), a brace that
    /// closes nothing, braces left open.
    /// </summary>
    public static string Parse(string text, List<Read> into)
    {
        int depth = 0, number = 0;
        foreach (var line in text.Split('\n'))
        {
            number++;
            int at = SkipSpace(line, 0);
            if (at == line.Length || line.AsSpan(at).StartsWith("//")) continue;
            if (line[at] == '}')
            {
                if (SkipSpace(line, at + 1) != line.Length) return $"line {number}: a }} stands alone on its line.";
                if (depth == 0) return $"line {number}: a }} that closes nothing.";
                depth--;
                continue;
            }
            if (!ReadString(line, ref at, out var value, out var why)) return $"line {number}: {why}";
            into.Add(new Read(depth, value));
            SkipId(line, ref at);
            at = SkipSpace(line, at);
            if (at < line.Length && line[at] == ':')
            {
                at++;
                if (!ReadString(line, ref at, out var said, out why)) return $"line {number}: after the colon, {why}";
                into.Add(new Read(depth + 1, said));
                SkipId(line, ref at);
                at = SkipSpace(line, at);
            }
            else if (at < line.Length && line[at] == '{')
            {
                at = SkipSpace(line, at + 1);
                depth++;
            }
            if (at != line.Length) return $"line {number}: '{line.Trim()}' is no node: a string, then : and its value, or {{.";
        }
        return depth == 0 ? "" : "the text ends inside a node's braces.";
    }

    // An outline's id after a string (#15): passed over.
    static void SkipId(string line, ref int at)
    {
        int after = SkipSpace(line, at);
        if (after >= line.Length || line[after] != '#') return;
        int end = after;
        while (end < line.Length && !char.IsWhiteSpace(line[end]) && line[end] is not (':' or '{' or '}')) end++;
        if (NodeId.TryParse(line.AsSpan(after, end - after), out _)) at = end;
    }

    /// <summary>
    /// <paramref name="text"/>, as Save writes it, read under <paramref name="parent"/> (after what is there): each
    /// string a node made. "" when made, or why not (<see cref="Parse"/>): then nothing is made.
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
            last = m.ModelNodeFromParent(at, r.Value);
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
    /// (#50), then each a child's string (its first of that string) or id; null for none. An empty path is null.
    /// </summary>
    public static ModelNode? NodeFromPath(Model m, string path)
    {
        ModelNode? node = null;
        bool first = true;
        foreach (var step in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var parent = first ? m.Root : node!;
            if (NodeId.TryParse(step, out var id)) node = m.ById.GetValueOrDefault(id) is { } n && (first || n.Parent == node) ? n : null;
            else
            {
                node = null;
                for (var c = parent.First; c is not null && node is null; c = c.Next)
                    if (c.Value == step) node = c;
            }
            first = false;
            if (node is null) return null;
        }
        return node;
    }
}

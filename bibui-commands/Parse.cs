using System.Buffers;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Bibui.Commands;

// All the text there is: the tree (what a subtree is saved as, what a client reads, what a test compares), a command
// as a line (what the log holds and the port sends), and an argument's string as a value. The grammar, context-free,
// LL(1):
//
//   tree      = { node } ;
//   node      = string [ id ] ( ":" string [ id ]     (* one child, which has none *)
//                           | "{" { node } "}"       (* any children *)
//                           | (* nothing *) ) ;      (* no children: an atom alone, a flag *)
//   string    = bare | quoted ;
//   bare      = bare-char { bare-char } ;            (* not starting with // *)
//   bare-char = any char but whitespace : { } " ;
//   quoted    = '"' { char-but-quote-or-backslash | escape } '"' ;
//   escape    = '\"' | '\\' | '\n' | '\r' | '\t' ;
//   id        = "#" digit { digit } ;                (* the outline's only; passed over when read *)
//   comment   = "//" to end of line ;                (* passed over *)
//   line      = string { string } ;                  (* a command line: its name, then its arguments *)
//
// Whitespace and comments may stand between any two tokens. The writer's rule: a node with exactly one child, where
// that child has no children, is written name: value; this also gives panel: selected. A node with no children is
// written as its string alone. Any other node is written with { }. A string is quoted when it would not read back
// bare: it is empty, has whitespace or a control character, has : { } " #, or starts with //. Because # is always
// quoted, a bare #digits is always an id.
//
// The writer puts a node on a line, its children indented two spaces inside its braces; the reader needs no lines,
// but says where it stopped by its line.
//
// An argument's string as a value: mirrored pairs, ThingFromString and StringFromThing, so app code pushes a number
// and its handler reads one while the line stays plain text. Each ThingFromString gives the zero value for anything
// it does not read.
public static class Parse
{
    // What char.IsWhiteSpace holds, as a set: whitespace between tokens, and where a bare string ends.
    const string Space = "\t\n\v\f\r \u0085\u00a0\u1680\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200a\u2028\u2029\u202f\u205f\u3000";
    static readonly SearchValues<char> Spaces = SearchValues.Create(Space);
    static readonly SearchValues<char> BareEnds = SearchValues.Create(Space + ":{}\"");
    static readonly SearchValues<char> QuoteOrBackslash = SearchValues.Create("\"\\");
    static readonly SearchValues<char> Escaped = SearchValues.Create("\"\\\n\r\t");
    // What makes a string quoted: whitespace, a control character (char.IsControl's), : { } " #.
    static readonly SearchValues<char> Unbare = SearchValues.Create(
        Space + ":{}\"#" + new string([.. Enumerable.Range(0, 0x20).Concat(Enumerable.Range(0x7f, 0x21)).Select(c => (char)c)]));

    //- the tree

    /// <summary>
    /// <paramref name="text"/> read under <paramref name="parent"/>, after what is there: each string a node made. Read
    /// whole first, so nothing is made unless it all reads. "" when made, or why not, by its line.
    /// </summary>
    public static string ModelNodeFromString(ModelTree tree, ModelNode parent, string text)
    {
        int at = 0;
        var why = ReadNodes(tree, null, text, ref at);
        if (why.Length == 0 && at < text.Length) why = "a } that closes nothing.";
        if (why.Length > 0) return $"line {1 + text.AsSpan(0, at).Count('\n')}: {why}";
        at = 0;
        ReadNodes(tree, parent, text, ref at);
        return "";
    }

    // The nodes at text[at..] up to its end or a } (left there), each made under parent; nothing made for a null
    // parent, which only reads. "" when they read, or why not, at stopped where.
    static string ReadNodes(ModelTree tree, ModelNode? parent, string text, ref int at)
    {
        while (true)
        {
            at = Skip(text, at);
            if (at == text.Length || text[at] == '}') return "";
            if (!ReadString(text, ref at, out var value, out var why)) return why;
            var node = parent is null ? null : tree.ModelNodeFromParent(parent, value);
            SkipId(text, ref at);
            at = Skip(text, at);
            if (at < text.Length && text[at] == ':')
            {
                at++;
                if (!ReadString(text, ref at, out var atom, out why)) return $"after the colon, {why}";
                if (node is not null) tree.ModelNodeFromParent(node, atom);
                SkipId(text, ref at);
            }
            else if (at < text.Length && text[at] == '{')
            {
                at++;
                why = ReadNodes(tree, node, text, ref at);
                if (why.Length > 0) return why;
                if (at == text.Length) return "the text ends inside a node's braces.";
                at++;
            }
        }
    }

    /// <summary><paramref name="node"/>'s children as text, by the writer's rule, each with its id (#15) when <paramref name="ids"/>.</summary>
    public static string StringFromModelNode(ModelNode node, bool ids)
    {
        var text = new StringBuilder();
        for (var c = node.First; c is not null; c = c.Next) Write(text, c, ids, 0);
        return text.ToString();
    }

    static void Write(StringBuilder into, ModelNode node, bool ids, int level)
    {
        into.Append(' ', 2 * level);
        Append(into, node.Value);
        if (ids) into.Append(" #").Append(node.Id.Value);
        bool named = node.First is { First: null, Next: null };
        if (named)
        {
            into.Append(": ");
            Append(into, node.First!.Value);
            if (ids) into.Append(" #").Append(node.First.Id.Value);
        }
        if (named || node.First is null)
        {
            into.Append('\n');
            return;
        }
        into.Append(" {\n");
        for (var c = node.First; c is not null; c = c.Next) Write(into, c, ids, level + 1);
        into.Append(' ', 2 * level).Append("}\n");
    }

    //- a command line

    /// <summary>
    /// The command <paramref name="line"/> says, one of <paramref name="ops"/> by its name (player.seek), its arguments in
    /// order, one left out "" when its type says it may be (a ? after it); null, and <paramref name="why"/> said, for a
    /// line that does not read, names no command, or has too many arguments or too few.
    /// </summary>
    public static Cmd? CmdFromString(string line, IReadOnlyList<OpInfo> ops, out string why)
    {
        int at = 0;
        if (!ReadString(line, ref at, out var name, out why))
        {
            why = $"'{line.Trim()}' is no command: a name, then its arguments, player.seek 338.";
            return null;
        }
        var args = new List<string>();
        while ((at = Skip(line, at)) < line.Length)
        {
            if (!ReadString(line, ref at, out var arg, out why))
            {
                why = $"{name}: argument {args.Count + 1}: {why}";
                return null;
            }
            args.Add(arg);
        }
        OpInfo? op = null;
        foreach (var each in ops) if (each.Wire == name) { op = each; break; }
        if (op?.FromArgs is not { } make) { why = $"{name}: no command of this app."; return null; }
        if (args.Count > op.Args.Length) { why = $"{name} takes {op.Args.Length} arguments: {string.Join(", ", op.Args.Select(a => a.Name))}."; return null; }
        for (int i = args.Count; i < op.Args.Length; i++)
        {
            var needed = op.Args[i];
            if (!needed.Type.EndsWith('?'))
            {
                var said = needed.Description.Length > 0 ? $": {needed.Description}" : ".";
                why = $"{name} needs {needed.Name}{said}";
                return null;
            }
            args.Add("");
        }
        return make(CollectionsMarshal.AsSpan(args));
    }

    /// <summary><paramref name="cmd"/> as a line: its name and its arguments (its entry's ArgsOf), what CmdFromString reads back.</summary>
    public static string StringFromCmd(Cmd cmd, IReadOnlyList<OpInfo> ops)
    {
        foreach (var op in ops)
            if (op.Type == cmd.GetType())
            {
                var line = new StringBuilder(op.Wire);
                foreach (var arg in op.ArgsOf?.Invoke(cmd) ?? [])
                {
                    line.Append(' ');
                    Append(line, arg);
                }
                return line.ToString();
            }
        return cmd.ToString();
    }

    //- a string

    // The first place at or after at that is neither whitespace nor in a comment; text's length for none.
    static int Skip(string text, int at)
    {
        while (true)
        {
            int space = text.AsSpan(at).IndexOfAnyExcept(Spaces);
            if (space < 0) return text.Length;
            at += space;
            if (!text.AsSpan(at).StartsWith("//")) return at;
            int end = text.IndexOf('\n', at);
            if (end < 0) return text.Length;
            at = end;
        }
    }

    // The string at text[at..], after whitespace and comments, at moved past it. False, with why and at where it
    // failed, when there is none there, a quote is not closed, or an escape is none of the five.
    static bool ReadString(string text, ref int at, out string s, out string why)
    {
        (s, why) = ("", "");
        at = Skip(text, at);
        if (at == text.Length || text[at] is ':' or '{' or '}')
        {
            why = "a string was expected.";
            return false;
        }
        if (text[at] != '"')
        {
            int bare = text.AsSpan(at).IndexOfAny(BareEnds);
            if (bare < 0) bare = text.Length - at;
            s = text.Substring(at, bare);
            at += bare;
            return true;
        }
        int open = at;
        var into = new StringBuilder();
        for (at++; ; at += 2)
        {
            int run = text.AsSpan(at).IndexOfAny(QuoteOrBackslash);
            if (run < 0)
            {
                (at, why) = (open, "a quote is not closed.");
                return false;
            }
            into.Append(text, at, run);
            at += run;
            if (text[at] == '"')
            {
                at++;
                s = into.ToString();
                return true;
            }
            char escape = at + 1 < text.Length ? text[at + 1] : ' ';
            char c = escape switch { '"' => '"', '\\' => '\\', 'n' => '\n', 'r' => '\r', 't' => '\t', _ => '\0' };
            if (c == '\0')
            {
                why = $"\\{escape} is no escape: \\\" \\\\ \\n \\r \\t.";
                return false;
            }
            into.Append(c);
        }
    }

    // An outline's id after a string (#15), passed over: a # and digits up to where a bare string would end.
    static void SkipId(string text, ref int at)
    {
        int hash = Skip(text, at);
        if (hash == text.Length || text[hash] != '#') return;
        var rest = text.AsSpan(hash + 1);
        int digits = rest.IndexOfAny(BareEnds);
        if (digits < 0) digits = rest.Length;
        if (digits > 0 && rest[..digits].IndexOfAnyExceptInRange('0', '9') < 0) at = hash + 1 + digits;
    }

    // s as the writer's rule writes it: bare, or quoted with the five escapes.
    static void Append(StringBuilder into, string s)
    {
        bool bare = s.Length > 0 && !s.StartsWith("//", StringComparison.Ordinal) && s.AsSpan().IndexOfAny(Unbare) < 0;
        if (bare)
        {
            into.Append(s);
            return;
        }
        into.Append('"');
        var rest = s.AsSpan();
        for (int run; (run = rest.IndexOfAny(Escaped)) >= 0; rest = rest[(run + 1)..])
        {
            into.Append(rest[..run]);
            into.Append(rest[run] switch { '"' => "\\\"", '\\' => "\\\\", '\n' => "\\n", '\r' => "\\r", _ => "\\t" });
        }
        into.Append(rest).Append('"');
    }

    //- an argument's string as a value: mirrored pairs

    public static string StringFromBool(bool b) => b ? "true" : "false";

    /// <summary>true for "true" only; anything else false.</summary>
    public static bool BoolFromString(string s) => s == "true";

    public static string StringFromLong(long n) => n.ToString(CultureInfo.InvariantCulture);

    public static long LongFromString(string s) =>
        long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : 0;

    // "R": the shortest string that reads back as the same double.
    public static string StringFromDouble(double d) => d.ToString("R", CultureInfo.InvariantCulture);

    public static double DoubleFromString(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;

    /// <summary>A u32 as a # and eight hex digits, high byte first: a colour 0xrrggbbaa is "#rrggbbaa".</summary>
    public static string StringFromU32Hex(uint u) => "#" + u.ToString("x8", CultureInfo.InvariantCulture);

    /// <summary>A u32 from a # and eight hex digits; 0 for anything else.</summary>
    public static uint U32HexFromString(string s) =>
        s.Length == 9 && s[0] == '#' && uint.TryParse(s.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var u) ? u : 0;

    /// <summary>A node's id as the outline writes it: #9.</summary>
    public static string StringFromNodeId(NodeId id) => "#" + StringFromLong(id.Value);

    /// <summary>A node's id from a # and digits; none for anything else.</summary>
    public static NodeId NodeIdFromString(string s) =>
        s.Length > 1 && s[0] == '#' && long.TryParse(s.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? new NodeId(v) : default;
}

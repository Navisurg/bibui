using System.Globalization;
using System.Text;

namespace Bibui.Commands;

// Commands as text: a command is a name with its arguments, each a string, written as one line, the name then the
// arguments with a space between: player.seek 338, node.set #18 "two words". A string is written as the text form
// writes a node's (ModelText.AppendString: bare, or quoted with escapes when it would not read back), so one rule
// covers both; the log is these lines, and a line of the log can be sent again as it is. Arguments say what; where
// (which panel) is the context, which never comes with a line: the app derives it from its tree. What a command is
// made of comes from its entry (OpInfo.FromArgs, ArgsOf: cmdgen's for an app's, the library's for its own), so nothing
// here knows a command.
public static class CmdText
{
    /// <summary>
    /// The command <paramref name="line"/> says, one of <paramref name="ops"/> by its name (player.seek), its arguments in
    /// order; null, and <paramref name="why"/> said, for a line that does not read, names no command, or has too many
    /// arguments or too few.
    /// </summary>
    public static Cmd? FromLine(string line, IReadOnlyList<OpInfo> ops, out string why)
    {
        int at = 0;
        if (!ModelText.ReadString(line, ref at, out var name, out why))
        {
            why = $"'{line.Trim()}' is no command: a name, then its arguments, player.seek 338.";
            return null;
        }
        var args = new List<string>();
        while ((at = ModelText.SkipSpace(line, at)) < line.Length)
        {
            if (!ModelText.ReadString(line, ref at, out var arg, out why))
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
        // One left out is "", when its type says it may be (a ? after it); otherwise it is needed.
        for (int i = args.Count; i < op.Args.Length; i++)
        {
            var needed = op.Args[i];
            if (needed.Type.EndsWith('?')) continue;
            var said = needed.Description.Length > 0 ? $": {needed.Description}" : ".";
            why = $"{name} needs {needed.Name}{said}";
            return null;
        }
        return make(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(args));
    }

    /// <summary><paramref name="cmd"/> as a line: its name and its arguments (its entry's ArgsOf), what FromLine reads back.</summary>
    public static string LineOf(Cmd cmd, IReadOnlyList<OpInfo> ops)
    {
        foreach (var op in ops)
            if (op.Type == cmd.GetType())
            {
                var line = new StringBuilder(op.Wire);
                foreach (var arg in op.ArgsOf?.Invoke(cmd) ?? [])
                {
                    line.Append(' ');
                    ModelText.AppendString(line, arg);
                }
                return line.ToString();
            }
        return cmd.ToString();
    }

    /// <summary>
    /// The logged commands of generations after <paramref name="since"/>, a line each: <c>gen 41: player.seek(338)</c>;
    /// one a command pushed as it ran says which, <c>gen 42 (by 41): panel.open(…)</c>: a replay sends the others, and
    /// these follow.
    /// </summary>
    public static void Log<TCtx>(StringBuilder into, Commands<TCtx> model, IReadOnlyList<OpInfo> ops, long since) where TCtx : struct
    {
        foreach (var entry in model.Log)
        {
            if (entry.Gen <= since) continue;
            into.Append("gen ").Append(entry.Gen);
            if (entry.CauseGen != 0) into.Append(" (by ").Append(entry.CauseGen).Append(')');
            into.Append(": ").AppendLine(LineOf(entry.Cmd, ops));
        }
    }

    /// <summary>The app's names, a line each: its name, its label, what it is, and the commands a menu on it offers.</summary>
    public static void Schema(StringBuilder into, Model m)
    {
        foreach (var meta in m.Meta)
        {
            into.Append(meta.Name).Append(" (").Append(meta.Label).Append("): ").Append(meta.Description);
            if (meta.Params.Length > 0) into.Append(" Its arguments: ").Append(string.Join(", ", meta.Params.Select(p => p.Name))).Append('.');
            if (meta.Row.Length > 0) into.Append(" → ").Append(string.Join(", ", meta.Row.Select(op => op.Wire)));
            into.AppendLine();
        }
    }
}

/// <summary>
/// A command's arguments: an argument as a line gives it (cmdgen's FromArgs reads them with At), and the helpers that
/// turn a number or a node's id into an argument's string and back, mirrored pairs, so app code pushes a number and
/// its handler reads one while the line stays plain text. A ...FromString gives the zero value for a string that is
/// not one.
/// </summary>
public static class CmdArgs
{
    /// <summary>Argument <paramref name="i"/>; "" when left out.</summary>
    public static string At(ReadOnlySpan<string> args, int i) => i < args.Length ? args[i] : "";

    public static string StringFromLong(long n) => n.ToString(CultureInfo.InvariantCulture);

    public static long LongFromString(string s) =>
        long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : 0;

    // "R": the shortest string that reads back as the same double.
    public static string StringFromDouble(double d) => d.ToString("R", CultureInfo.InvariantCulture);

    public static double DoubleFromString(string s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;

    public static string StringFromBool(bool b) => b ? "true" : "false";

    /// <summary>true for "true" only; anything else false.</summary>
    public static bool BoolFromString(string s) => s == "true";

    /// <summary>A u32 as eight hex digits after a #, high byte first: a colour 0xrrggbbaa is "#rrggbbaa".</summary>
    public static string StringFromU32Hex(uint u) => "#" + u.ToString("x8", CultureInfo.InvariantCulture);

    /// <summary>A u32 from # and one to eight hex digits; 0 for anything else, a string without its # too.</summary>
    public static uint U32HexFromString(string s)
    {
        bool hashed = s.Length is >= 2 and <= 9 && s[0] == '#';
        if (!hashed) return 0;
        var digits = s.AsSpan(1);
        return uint.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var u) ? u : 0;
    }

    /// <summary>A node's id as the outline writes it: #9.</summary>
    public static string StringFromNodeId(NodeId id) => id.ToString();

    /// <summary>A node's id from #9 (or 9); none for anything else.</summary>
    public static NodeId NodeIdFromString(string s) => NodeId.TryParse(s, out var id) ? id : default;
}

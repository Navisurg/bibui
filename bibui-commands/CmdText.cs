using System.Text;

namespace Bibui.Commands;

// Commands as text: a command is a name with its arguments, each a simple value (a number, a text, a bool, a node's id
// $9) or an expression, written as one call: player.seek(338), panel.open(case("x").artifacts[358], "nir"),
// node.set($18, 5, "fps"). The expression parser reads it, and the log is these lines: a line of the log can be sent
// again as it is. Arguments say what; where (which panel) is the context, which never comes with a line: the app
// derives it from its tree. What a command is made of comes from its entry (OpInfo.FromArgs, ArgsOf: cmdgen's for an
// app's, the library's for its own), so nothing here knows a command.
public static class CmdText
{
    /// <summary>
    /// The command <paramref name="line"/> says, one of <paramref name="ops"/> by its name (player.seek), its arguments in
    /// order; null, and <paramref name="why"/> said, for a line that does not parse, names no command, or whose arguments
    /// do not read.
    /// </summary>
    public static Cmd? FromLine(string line, IReadOnlyList<OpInfo> ops, out string why)
    {
        why = "";
        var parsed = ExpParser.Parse(line, out var error);
        if (parsed is null) { why = ExpParser.Describe(line, error); return null; }
        if (parsed is not Expr.Call call) { why = $"'{line}' is no command: a name and its arguments, player.seek(338)."; return null; }
        var name = NameOf(call.Callee);
        OpInfo? op = null;
        foreach (var each in ops) if (each.Wire == name) { op = each; break; }
        if (op?.FromArgs is not { } make) { why = $"{name}: no command of this app."; return null; }
        if (call.Args.Length > op.Args.Length) { why = $"{name} takes {op.Args.Length} arguments: {string.Join(", ", op.Args.Select(a => a.Name))}."; return null; }
        // One left out is the type's none; one whose type says it may not be (no ? after it) is needed.
        for (int i = call.Args.Length; i < op.Args.Length; i++)
        {
            var needed = op.Args[i];
            if (needed.Type.EndsWith('?')) continue;
            var said = needed.Description.Length > 0 ? $": {needed.Description}" : ".";
            why = $"{name} needs {needed.Name} ({needed.Type}){said}";
            return null;
        }
        var cmd = make(call.Args, ref why);
        if (why.Length > 0) why = $"{name}: {why}";
        return why.Length > 0 ? null : cmd;
    }

    /// <summary><paramref name="cmd"/> as a line: its name and its arguments (its entry's ArgsOf), what FromLine reads back.</summary>
    public static string LineOf(Cmd cmd, IReadOnlyList<OpInfo> ops)
    {
        foreach (var op in ops)
            if (op.Type == cmd.GetType())
                return Exprs.Text(new Expr.Call(new Expr.Name(op.Wire), op.ArgsOf?.Invoke(cmd) ?? []));
        return cmd.ToString();
    }

    // A callee's name: a name, or names joined by dots (player.seek parses as seek of player).
    static string NameOf(Expr callee) => callee switch
    {
        Expr.Name name => name.Id,
        Expr.Member member => $"{NameOf(member.Of)}.{member.Key}",
        _ => Exprs.Text(callee),
    };

    /// <summary>
    /// The logged commands of generations after <paramref name="since"/>, a line each: <c>gen 41: player.seek(338)</c>;
    /// one a command pushed as it ran says which, <c>gen 42 (by 41): panel.open(…)</c>: a replay sends the others, and
    /// these follow.
    /// </summary>
    public static void Log<TCtx>(StringBuilder into, Model<TCtx> model, IReadOnlyList<OpInfo> ops, long since) where TCtx : struct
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
    public static void Schema(StringBuilder into, ModelStore m)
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
/// An argument as a line gives it, read as its parameter's type (cmdgen's FromArgs calls these), and written back
/// (ArgsOf). One left out is the type's none; one of another kind says why.
/// </summary>
public static class CmdArgs
{
    /// <summary>An expression, as written; none (the name none, or left out) null.</summary>
    public static Expr? Expr(ReadOnlySpan<Expr> args, int i) => i < args.Length && args[i] is not Bibui.Commands.Expr.Name { Id: "none" } ? args[i] : null;

    /// <summary>An expression an argument must be: left out, the name none and why.</summary>
    public static Expr Required(ReadOnlySpan<Expr> args, int i, ref string why)
    {
        why = $"argument {i + 1} is needed: an expression.";
        return new Expr.Name("none");
    }

    public static long Long(ReadOnlySpan<Expr> args, int i, ref string why) => Literal(args, i, ref why, EvalKind.Int) is { IsNone: false } v ? v.AsInt : 0;

    public static double Double(ReadOnlySpan<Expr> args, int i, ref string why) =>
        Literal(args, i, ref why, EvalKind.Real, EvalKind.Int) is { IsNone: false } v ? (v.Kind == EvalKind.Int ? v.AsInt : v.AsReal) : 0;

    public static bool Bool(ReadOnlySpan<Expr> args, int i, ref string why) => Literal(args, i, ref why, EvalKind.Bool) is { IsNone: false } v && v.AsBool;

    public static string Text(ReadOnlySpan<Expr> args, int i, ref string why) => Literal(args, i, ref why, EvalKind.Text) is { IsNone: false } v ? v.AsText : "";

    public static NodeId Node(ReadOnlySpan<Expr> args, int i, ref string why)
    {
        if (i >= args.Length) return default;
        if (args[i] is Bibui.Commands.Expr.Lit { Value: var v } && v.Type == EvalTypes.Node) return v.AsNodeId;
        why = $"argument {i + 1} is a node's id: $9, not {Exprs.Text(args[i])}.";
        return default;
    }

    public static Expr Of(Expr? e) => e ?? new Expr.Name("none");
    public static Expr Of(long n) => Exprs.Lit(n);
    public static Expr Of(double x) => Exprs.Lit(x);
    public static Expr Of(bool b) => Exprs.Lit(Value.Of(b));
    public static Expr Of(string s) => Exprs.Lit(s);
    public static Expr Of(NodeId id) => Exprs.Lit(Value.Of(id));

    // Argument i as a literal of one of these kinds; none left out; another kind, why.
    static Value Literal(ReadOnlySpan<Expr> args, int i, ref string why, EvalKind kind, EvalKind or = EvalKind.None)
    {
        if (i >= args.Length) return Value.None;
        if (args[i] is Bibui.Commands.Expr.Lit { Value: var v } && (v.Kind == kind || v.Kind == or)) return v;
        var wanted = kind switch { EvalKind.Int => "an integer", EvalKind.Real => "a number", EvalKind.Bool => "true or false", _ => "a text" };
        why = $"argument {i + 1} is {wanted}, not {Exprs.Text(args[i])}.";
        return Value.None;
    }
}

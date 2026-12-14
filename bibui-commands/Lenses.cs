namespace Bibui.Commands;

// Lenses: how a value is seen. A lens is called as a function is (LensFunc), and returns its value
// unchanged with a lensed type: the type carries the lens, the type it shows, and the call as written
// (Lens). The value itself is never copied or converted; only its type says how to see it. A lens over
// a lens keeps both: crop(bitmap(seg), rect) is seg, seen through bitmap, then through crop.
//
// A lens changes the data it is over (LensFunc.Member, Index, Count: the parts its value has, for everyone who
// reads it: a map over an array's numbers, a slice), or says something about it for whoever reads its arguments. How a
// value is drawn is the app's: bibui sets up the evaluator and its lenses, and draws nothing by them.
//
// The lenses an app calls in its expressions are the lens layer's table (LensTable): every lens by name, written out
// where the app hooks its layers up. A lens's name is also its name to expressions (the EvalContext: a value to call,
// of the table's Callable type).
//
// A lens's arguments past its value are kept as written, for whoever uses them, each said by the lens
// to be evaluated once (a map's bounds) or once per part with `it` bound to it (a table's columns,
// a bar's length): Lens.Once and Lens.PerPart, read by whoever reads the lens (Lenses.Arg). The layer sees a lens only as it is called: where the call comes
// from is the app's (written in a view's expression, or built from where its arguments are kept), and a
// call built again is the same call (its type found again by what it says). How a view is being looked
// at (a board's pan and zoom, a tree's layout) is view state, by the node it is drawn for (ViewStates),
// never a fact.

/// <summary>
/// A set of lenses, a record each (cmdgen): the lens is named after the record (<c>Mesh</c>: mesh), its
/// first parameter is what it draws (an <see cref="Expr"/>), the rest its arguments in order (each an
/// <see cref="Expr"/>, <c>Expr?</c> when it may be left out, <c>Expr[]</c> for the rest; evaluated once,
/// or per part with <see cref="PerPartAttribute"/>). The arguments live in the lens's call and nowhere
/// else: a view is its call, so there is no settings store to keep in step with it. cmdgen writes, in
/// a part of <c>MeshLens</c> beside its hand-written drawers: its <see cref="LensFunc"/> (<c>Func</c>), a
/// typed call (<c>Call(of, …)</c>), and a reader per argument, from the call the value is seen through.
/// (An app may keep the arguments elsewhere, a node each, and build the call from them: the layer sees the call.)
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class LensSetAttribute : Attribute;

/// <summary>A lens's argument evaluated once per part, with `it` the part (a bar's length, a table's column).</summary>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class PerPartAttribute : Attribute;

/// <summary>When a lens's argument past its value is evaluated: once, for the value (a pick's choices), or once per part, with `it` bound to the part (a table's columns).</summary>
public enum ArgWhen : byte { Once, PerPart }

/// <summary>One argument a lens takes past its value: its name and what it is (for whoever reads the lens: a palette, an agent), when it is evaluated, whether it repeats (a table's columns: any number), and what it is when its value alone does not say (Type).</summary>
public sealed record LensParam(string Name, ArgWhen When, string Description, bool Repeats = false, EvalType? Type = null)
{
    // Type: what the argument is, when its value alone does not say (a number that is a byte's level): what an editor
    // shows it as, so its type's rules draw it (a level, on a slider), as a debugger's schema gives a field @range. The
    // lens still reads the value as it is. Null: its value's own type.
}

/// <summary>
/// One of a lens's parameters, typed: the lens, and its place in its Params. What an app reads an argument by
/// (cmdgen writes one per parameter of a [LensSet] lens: BitmapLens.W), so a reader names a parameter the compiler
/// knows, never a string.
/// </summary>
public readonly record struct LensParamOf(LensFunc Lens, int Index)
{
    public LensParam Param => Lens.Params[Index];
}

/// <summary>
/// A lens, as it is called: made once, by whoever owns it, put into the app's lens table and named for
/// expressions by its <see cref="Name"/> (a value of the table's <see cref="LensTable.Callable"/> type). Its drawing is the UI's,
/// found by the same name.
/// </summary>
public sealed class LensFunc
{
    public required string Name;
    public string Description = "";
    public LensParam[] Params = [];   // its arguments past the value, in order; a last one that repeats takes the rest

    // --- Data: how a value seen through it is stepped (its members, its parts, how many), in place of
    // the shown type's own steps; null keeps the shown type's. Set only by a lens that changes the data
    // (omitting members, a slice), so every reader of the value sees the changed data, not only a drawer. ---
    public MemberHook? Member;
    public IndexHook? Index;
    public CountHook? Count;
}

/// <summary>
/// The lens layer's tables: every lens an app has, by name, core and the app's, filled at startup, an
/// entry per lens, where the app hooks its layers up; and the lensed types made as lenses are applied.
/// Read after: whether a name is a lens, and the type of a value seen through a lens (<see cref="Lenses.Apply"/>).
/// </summary>
public sealed class LensTable
{
    public readonly Dictionary<string, LensFunc> ByName = new();   // lens name → the lens

    // Lens, type seen and call → the type of a value of that type seen through that lens so called, and the tick of
    // the evaluation that last asked (EvalContext.Ticks). Only time: made again on a miss, the same type. Keyed by
    // what the call says (Expr.Call compares by content), so a lens applied each frame (a view's, a table's cells,
    // a call built again) gives the same type each time; let go unused for KeepTicks, as the context's children
    // are (a slider's every value is not kept). Filled by the thread that evaluates (the app's owner thread), as
    // the EvalContext is read by it: not locked.
    public readonly Dictionary<(LensFunc Lens, EvalType Inner, Expr.Call Call), (EvalType Type, long UsedAt)> LensedTypes = new();
    internal long PrunedAt;   // the tick LensedTypes was last let go of its unused

    /// <summary>
    /// The type of this table's lenses as values to call (what a lens's name holds for expressions): the LensFunc in
    /// Holder; called, its value seen through it, its type found in this table's LensedTypes. Eval.Run
    /// evaluates only its first argument; the rest are the lens's, kept as written.
    /// </summary>
    public readonly EvalType Callable;

    public LensTable() => Callable = new EvalType
    {
        Name = "lens", Description = "A lens: called over a value, the value seen through it.", Kind = EvalKind.LensFunc,
        Call = (in Value callee, ReadOnlySpan<Value> args, Expr.Call call) =>
            args.Length == 1 && callee.As<LensFunc>() is { } func ? Lenses.Apply(this, func, args[0], call) : Value.None,
        Text = (in Value v) => v.As<LensFunc>()?.Name ?? "lens",
    };
}

/// <summary>
/// A lens applied: on the type of a value seen through it (<see cref="EvalType.Lens"/>). Its arguments
/// past the value, as written, split as the lens says: those evaluated once, and those evaluated per part.
/// </summary>
public sealed class Lens
{
    public required LensFunc Func;
    public required EvalType Inner;     // the type of what it shows: a lensed type itself, when lenses stack
    public required LensTable Table;    // the table its type was made in: what applies it again, to a part (Lenses.Over)
    public required Expr.Call Call;     // as written: printed, stored, and the lensed type's identity
    public Expr[] Once = [];            // the Once arguments, in the order the lens takes them
    public Expr[] PerPart = [];         // the PerPart arguments, in the order the lens takes them (a table's columns)
}

public static class Lenses
{
    /// <summary>
    /// <paramref name="v"/> seen through <paramref name="func"/>, called as <paramref name="call"/>: the
    /// value, its type the lensed type for that lens, type and call, looked up in
    /// <paramref name="table"/>'s LensedTypes and made there on a miss. None stays none.
    /// </summary>
    public static Value Apply(LensTable table, LensFunc func, in Value v, Expr.Call call)
    {
        if (v.Type is not { } inner) return v;   // nothing to see through it: the none as it came, its status kept
        long now = Eval.Current?.Ticks ?? 0;
        if (now - table.PrunedAt > EvalContext.KeepTicks)
        {
            foreach (var (key, kept) in table.LensedTypes)
                if (now - kept.UsedAt > EvalContext.KeepTicks) table.LensedTypes.Remove(key);
            table.PrunedAt = now;
        }
        ref var lensed = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(table.LensedTypes, (func, inner, call), out bool there);
        if (!there) lensed.Type = TypeOf(table, func, inner, call);
        lensed.UsedAt = now;
        return v with { Type = lensed.Type };
    }

    // The type of a value of type inner seen through func, called as call: its kind and its steps
    // resolved now, a data lens's own over what it shows'; nothing else, which is the bare type's. Its
    // arguments past the value split as the lens takes them: by place, a last that repeats taking the rest.
    static EvalType TypeOf(LensTable table, LensFunc func, EvalType inner, Expr.Call call)
    {
        var once = new List<Expr>();
        var perPart = new List<Expr>();
        for (int i = 1; i < call.Args.Length; i++)
        {
            int at = Math.Min(i - 1, func.Params.Length - 1);
            if (at < 0 || (i - 1 >= func.Params.Length && !func.Params[at].Repeats)) break;   // more than it takes: not its
            (func.Params[at].When == ArgWhen.Once ? once : perPart).Add(call.Args[i]);
        }
        var lens = new Lens { Func = func, Inner = inner, Table = table, Call = call, Once = [.. once], PerPart = [.. perPart] };
        return new EvalType
        {
            Name = func.Name, Description = func.Description, Kind = inner.Kind,
            Member = func.Member ?? inner.Member, Index = func.Index ?? OverParts(lens, inner.Index),
            Count = func.Count ?? inner.Count,
            Call = inner.Call, Read = inner.Read,
            Lens = lens,
        };
    }

    // A lensed type's index with no hook of its lens's own: what it shows, indexed. A lens over an array stays on its
    // parts (range(a, 0, 1)[270] is ranged still); over any other set (rows, a list), a part is as it is.
    static IndexHook? OverParts(Lens lens, IndexHook? inner)
    {
        if (inner is null) return null;
        if (!Arrays.IsArray(EvalTypes.Bare(lens.Inner))) return (in Value v, in Value at) => inner(v with { Type = lens.Inner }, at);
        return (in Value v, in Value at) => Over(lens, inner(v with { Type = lens.Inner }, at));
    }

    /// <summary><paramref name="part"/> seen through <paramref name="lens"/>: the lens applied again, to a part of what it showed (its type made once, in the lens's table).</summary>
    public static Value Over(Lens lens, in Value part) => Apply(lens.Table, lens.Func, part, lens.Call);

    /// <summary>The lens <paramref name="func"/> as applied to <paramref name="v"/>, wherever it is in its lens chain; null when it is not.</summary>
    public static Lens? Of(in Value v, LensFunc func)
    {
        for (var t = v.Type; t?.Lens is { } lens; t = lens.Inner)
            if (lens.Func == func) return lens;
        return null;
    }

    /// <summary>
    /// A call of <paramref name="func"/> over its arguments, as an expression writes it: what a
    /// [LensSet]'s typed call makes (MeshLens.Call(of)). Arguments left out at the end (null) are not written.
    /// </summary>
    public static Expr Call(LensFunc func, params Expr?[] args)
    {
        int n = args.Length;
        while (n > 0 && args[n - 1] is null) n--;
        var written = new Expr[n];
        for (int i = 0; i < n; i++) written[i] = args[i] ?? Exprs.Name("none");
        return new Expr.Call(new Expr.Name(func.Name), written);
    }

    /// <summary>
    /// <paramref name="lens"/>'s <paramref name="i"/>-th Once argument (a range's max, a pick's choices),
    /// evaluated now with `it` the value it is applied to (<paramref name="of"/>, under its lenses), as it
    /// was in the call's first argument: so range(it, 0, owner(it).source.frames) bounds each field by its
    /// own node's frame count, not one bound shared by every field of the type. The result is read through
    /// (a field reads as its value) and bare (the value as it is, not through its lenses). None past its
    /// arguments.
    /// </summary>
    public static Value Arg(Lens lens, int i, in Value of) => Run(lens, i, of) is var v ? v with { Type = EvalTypes.Bare(v.Type) } : v;

    /// <summary>
    /// <paramref name="v"/>'s <paramref name="func"/> lens's <paramref name="i"/>-th Once argument, evaluated as
    /// <see cref="Arg(Lens, int, in Value)"/> evaluates it: what a lens's drawer reads its arguments with (a dot's
    /// colour). None for a value not seen through the lens.
    /// </summary>
    public static Value Arg(in Value v, LensFunc func, int i) => Of(v, func) is { } lens ? Arg(lens, i, v) : Value.None;

    /// <summary>
    /// <paramref name="lens"/>'s <paramref name="i"/>-th Once argument, evaluated as <see cref="Arg"/> evaluates
    /// it, but as it is seen (its lenses kept): what a lens is given to show (rows' parts, each through its own
    /// lens). None past its arguments.
    /// </summary>
    public static Value Run(Lens lens, int i, in Value of)
    {
        if (i >= lens.Once.Length || Eval.Current is null) return Value.None;
        using var under = Eval.PushIt(of with { Type = EvalTypes.Bare(of.Type), Expr = lens.Call.Args[0] });   // it: what the lens is over
        return Eval.ValueFromAddress(Eval.Run(lens.Once[i]));
    }

    /// <summary>A call of a lens <paramref name="table"/> has, by its name (any call, without a table): what a view's lens must be.</summary>
    public static bool IsCall(LensTable? table, Expr lens) =>
        lens is Expr.Call { Callee: Expr.Name name } && (table is null || table.ByName.ContainsKey(name.Id));
}

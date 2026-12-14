using System.Runtime.CompilerServices;

namespace Bibui.Commands;

// Evaluation: one small expression language over everything an app holds, whoever holds it. The language knows nothing of any of it: an expression names things (Name),
// steps from a thing to a part of it (Member, Index), calls (Call), and compares what it finds (Not,
// Binary: a condition, never arithmetic). What a name is, and what stepping from a value means, is the value's type's,
// through its hooks (EvalType's Member, Index, Count, Call, Read), and a type comes from whoever owns the
// state: the model's types read the tree through its schema (ModelEval), a cache's read the cache, a
// database client's would ask the database. Nothing is checked at run time but state: a type with no
// hook for a step answers None, as a node gone does.
//
// A lens is a call too: `bitmap(x, w, h)` evaluates x and gives it back as the same value with a lensed
// type, which records the lens and its arguments past x as written; a lens over a lens keeps both. So
// how a value is to be seen travels with the value, and the reader decides what to do with it. Evaluating
// never shows anything: what a lens draws is the UI's, found by the lens's name (Lenses.cs).
//
// A step to a field gives its address, not its value: where the value lives, as its type's Read reads
// it; whatever needs the value (an operator, a function's hook, printing) reads through it. Stepping
// therefore reads nothing until a leaf is needed, and the result still says where it came from. An
// address names a place once and for all, so it can be kept, written as a literal ($15), and given to
// a command that writes there.
//
// A part is evaluation too: a set's part i is what of[i] evaluates to
// (Eval.At). There is no other way to a part: a reader
// counts (Eval.Count) and asks for each, and evaluates what it wants of it (a table's columns, a
// tree's parent) with `it` bound to it.
//
// Evaluating reads; it never changes state. A change is a command, which may take what an
// evaluation found (a node's handle, a field's address) as an argument.

/// <summary>
/// What to evaluate, as data: built in code, never parsed (a text form, printed by
/// <see cref="Exprs.Text"/>, is a serialization for people and clients). Built once and evaluated
/// as often as wanted.
/// </summary>
[System.Text.Json.Serialization.JsonConverter(typeof(ExprJson))]
public abstract record Expr
{
    private Expr() { }

    /// <summary>Its text (<see cref="Exprs.Text"/>), in a command's or a log's print.</summary>
    public sealed override string ToString() => Exprs.Text(this);

    /// <summary>A name: what <see cref="EvalContext"/> says it is (root, a cache, a function, a lens).</summary>
    public sealed record Name(string Id) : Expr;
    /// <summary><c>it</c>: the part being expanded, while a set is (a column of a table); none anywhere else.</summary>
    public sealed record It : Expr;
    /// <summary><c>of.key</c>: a part of a value, by its name, as its type's <see cref="EvalType.Member"/> says.</summary>
    public sealed record Member(Expr Of, string Key) : Expr;
    /// <summary><c>of[at]</c>: a part of a value, by a value (a number, a handle), as its type's <see cref="EvalType.Index"/> says.</summary>
    public sealed record Index(Expr Of, Expr At) : Expr;
    /// <summary><c>callee(args)</c>: a function's result, or a lens over its argument.</summary>
    public sealed record Call(Expr Callee, Expr[] Args) : Expr
    {
        // Equal by what it says, its arguments compared each (an array compares by reference): a call built again
        // is the same call, so what is cached by a call (a lens's type) is found again.
        public bool Equals(Call? other) => other is not null && Callee.Equals(other.Callee) && Args.AsSpan().SequenceEqual(other.Args);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(Callee);
            foreach (var arg in Args) hash.Add(arg);
            return hash.ToHashCode();
        }
    }
    /// <summary>A value as it is: a number, a text; a node literal ($15), found in the tree being evaluated by whoever owns its space (<see cref="EvalContext.AddressLiterals"/>).</summary>
    public sealed record Lit(Value Value) : Expr;
    public sealed record Not(Expr Of) : Expr;
    /// <summary>A comparison or a condition: what a column, a filter or a check asks of what it found.</summary>
    public sealed record Binary(BinaryOp Op, Expr Left, Expr Right) : Expr;
}

public enum BinaryOp : byte { Eq, NotEq, Less, LessEq, Greater, GreaterEq, And, Or }

/// <summary>
/// What a value is, at the language's level: what can be done with it. A primitive (Int, Real, Bool,
/// Text) is compared and printed; an Address is read through; Parts is stepped into, its parts got by
/// name (Member) or by place (Index), counted by Count: a list, a model node, a record, a range of
/// numbers alike, so a reader handles every collection one way; a Function is called; a LensFunc is called too, keeping its arguments past the first
/// as written (a lens: Lenses.cs); Opaque is only printed (an expression, a text buffer). A value seen
/// through a lens has the kind of what it shows. Which parts, and where they come from, is the type's
/// hooks'; whether they are named (PartName) or alike (PartType) is how it is drawn by default.
/// </summary>
/// <summary>
/// Whether a value is what was asked for, set where the value is made. Produced: it is, and a none
/// that is Produced means nothing is there (a field never written). Pending: asked for and not made
/// yet; its Holder is what is being made. The rest say why an expression found nothing, its Holder the
/// part of the expression that failed. A step from a value that is not Produced gives it as it is, so
/// an expression says why its first step failed.
/// </summary>
public enum Status : byte { Produced, Pending, UnknownName, NoMember, NoPart, NotCallable, NodeGone }

public enum EvalKind : byte { None, Int, Real, Bool, Text, Parts, Function, LensFunc, Address, Opaque }

/// <summary>
/// Where a value is, past <see cref="Value.At"/>: four numbers, each type's to encode as it likes: a model node's id
/// in [0]; a value in a space, its space and its byte offset (Spaces.cs: Eval.ValueFromSpace). Compared as its numbers,
/// without boxing.
/// </summary>
[System.Runtime.CompilerServices.InlineArray(4)]
public partial struct ValueId : IEquatable<ValueId>
{
    long _first;

    public static ValueId Of(long first) { var id = default(ValueId); id[0] = first; return id; }

    public readonly bool Equals(ValueId other) => this[0] == other[0] && this[1] == other[1] && this[2] == other[2] && this[3] == other[3];
    public override readonly bool Equals(object? o) => o is ValueId other && Equals(other);
    public override readonly int GetHashCode() => HashCode.Combine(this[0], this[1], this[2], this[3]);
}

/// <summary>
/// A result: what it is (<see cref="Type"/>), and where it is or what it holds, read only by its
/// type's hooks: a value is a location plus the type that knows how to read it, never the data itself. Read as "in <see cref="Holder"/>, at
/// <see cref="At"/>, while it is still <see cref="Id"/>": a model node is its slot (At) and its place in the
/// model space (Id: ValueId.FromModelField); a struct record, the list holding it and its index there; a class record, the object itself; a
/// layer's value, what its type encodes in Id (four numbers, its own). A number is in <see cref="At"/> (an int, a
/// bool) or <see cref="Real"/>, a text in <see cref="Holder"/>. <c>default</c> is None: nothing there (a node gone,
/// a key never written, a step its type has no hook for).
/// </summary>
public readonly record struct Value(EvalType? Type, long At, ValueId Id, double Real, object? Holder)
{
    /// <summary>A value whose Id is one number (a model node's id; 0 for none): the rest 0.</summary>
    public Value(EvalType? type, long at, long id, double real, object? holder) : this(type, at, ValueId.Of(id), real, holder) { }

    public string? Text { get; init; }   // a text's: itself
    public Status Status { get; init; }  // whether it is what was asked for (Produced), or why not; Holder: what that is about
    public Expr? Expr { get; init; }     // how it was reached ($15.shows, its parent's [i]); not part of what it is

    // equal by what it is, however it was reached
    public bool Equals(Value other) =>
        Type == other.Type && At == other.At && Id.Equals(other.Id) && Real.Equals(other.Real) && Equals(Holder, other.Holder)
        && Text == other.Text && Status == other.Status;
    public override int GetHashCode() => HashCode.Combine(Type, At, Id, Real, Holder, Text, Status);

    public static readonly Value None = default;
    public bool IsNone => Type is null;
    public EvalKind Kind => Type?.Kind ?? EvalKind.None;

    public static Value Of(long n) => new(EvalTypes.Int, n, 0, 0, null);
    public static Value Of(double x) => new(EvalTypes.Real, 0, 0, x, null);
    public static Value Of(bool b) => new(EvalTypes.Bool, b ? 1 : 0, 0, 0, null);
    public static Value Of(string s) => new(EvalTypes.Text, 0, 0, 0, null) { Text = s };
    public static Value Of(NodeId id) => new(EvalTypes.Node, 0, ValueId.FromModelField(id.Value), 0, null);
    public static Value Of(Expr? e) => new(EvalTypes.Expression, 0, 0, 0, e);
    public static Value OfObject(object? o) => new(EvalTypes.Object, 0, 0, 0, o);

    public long AsInt => Kind == EvalKind.Int || Kind == EvalKind.Bool ? At : Kind == EvalKind.Real ? (long)Real : 0;
    public double AsReal => Kind == EvalKind.Real ? Real : Kind == EvalKind.Int ? At : 0;
    public bool AsBool => Kind switch { EvalKind.Bool or EvalKind.Int => At != 0, EvalKind.None => false, EvalKind.Real => Real != 0, _ => true };
    public string AsText => Kind == EvalKind.Text ? Text ?? "" : "";
    public NodeId AsNodeId => Id[0] == SpaceKinds.Model ? new(Id[1]) : default;   // a model node's id: a node, a handle, a field (its node's); none for any other

    /// <summary>
    /// The object this value holds, if it is a <typeparamref name="T"/> (a class record, a cache's
    /// entry, an expression); null for anything else, and for None. What code that is handed a value
    /// asks for in place of casting <see cref="Holder"/>: <c>shown.As&lt;Vessels&gt;()</c>. A struct
    /// record is not held as itself (its holder is the list it is in), so it is read through its type.
    /// </summary>
    public T? As<T>() where T : class => Holder as T;
}

// The hooks a type may have: each takes the value stepped from. Delegates, not interfaces: a type is
// a row of functions, filled by whoever makes the type, any left null meaning "no such step".
public delegate Value MemberHook(in Value of, string name);
public delegate Value IndexHook(in Value of, in Value at);
public delegate long CountHook(in Value of);
/// <summary>A function's result from its arguments, evaluated; <paramref name="call"/> is the call as written, for a hook that keeps it (a lens keeps its arguments unevaluated, so they can be evaluated later against the value it shows).</summary>
public delegate Value CallHook(in Value callee, ReadOnlySpan<Value> args, Expr.Call call);
public delegate string TextHook(in Value of);

/// <summary>A parent `it` names (Eval.Under): an expression, and its value, given or evaluated the first time `it` is read.</summary>
public struct Parent
{
    public Expr? Expr;
    public Value Value;
    public bool Evaluated;
}
/// <summary>The value an address holds now: the one place an address is turned into data.</summary>
public delegate Value ReadHook(in Value at);

/// <summary>
/// A type: its name and what it is, and the steps from a value of it, as hooks.
/// Made by whoever owns the values; made once, not per value.
/// </summary>
public sealed class EvalType
{
    public required string Name;
    public string Description = "";

    // --- The language: what Eval.Run steps through, one hook per kind of Expr. Kind says how a value
    // of it compares and whether a call evaluates all its arguments (a lens: only the first); Read is
    // what Eval.Load reads an address through. A null hook is "no such step": the step gives None.
    // ---
    public EvalKind Kind;
    public MemberHook? Member;   // of.name
    public IndexHook? Index;     // of[at]: a set's part at a place (0 to Count - 1), a thing's by its place among its parts
    public CountHook? Count;     // how many parts a set has (count(x))
    public CallHook? Call;       // a function's body; a lens's wrapping of its argument
    public ReadHook? Read;       // a reference's (a handle field): the value it names now

    // --- Shape: how a thing or a set is laid out, for whatever lays it out. Parts with a PartName are
    // drawn as fields, named by it; parts alike as a table, a column per field of their PartType. It says
    // what its parts are; stepping into them is its hooks' (Member, Index, Count): the evaluator steps
    // nothing by shape. ---
    public (string Name, EvalType Type)[]? Members;   // a thing's members, in order: what of.name steps to by shape
    public EvalType? PartType;              // a set's: the type of every part, when they share one
    public string[] Fields = [];            // a thing's fields, by name, when fixed (a kind's, a record's): a table's default columns over a set of it
    public Func<long, string>? PartName;    // what its part at a place is called, when its parts are named (a node's members)
    public Expr[]? FieldColumns;            // a table's default columns over parts of this type: it.<field> per field, made the first time an app's table asks

    // --- Display: how a value is printed in a line (Exprs.ValueText) and named as a table's row. ---
    public TextHook? Text;       // how it is printed, when not by its kind
    public TextHook? Label;      // how it is named in a word, as a table's row (a node: its kind and handle); none: by its place

    // --- Editing: what a person or an agent may change by its address (node.set), and to what.
    // An editable address is drawn with the edit lens, or the pick lens when it has Choices. ---
    public bool Editable;                   // an address's: a person or an agent may set it (node.set), so it is shown with the edit lens
    public Value Choices;                   // an editable address's, when what it may be set to is a set: made once, with the type, read a window at
                                            // a part at a time (Count, Eval.At); one with no space of its own (Holder null: every node of a kind) is read in the
                                            // space its field is. None when it has none
    public string[]? ChoiceLabels;          // Choices' parts, in their order, as a person reads them (an enum table's Label column); null: drawn as they are

    // --- Lens: set only on the type of a value seen through a lens, made by Lenses.Apply: the lens,
    // what it shows, its call. Such a type has the kind of what it shows, and the language's steps
    // resolved when it is made (a data lens's own, else what it shows'); shape, display and editing
    // are the bare type's (EvalTypes.Bare). ---
    public Lens? Lens;
}

/// <summary>The types every evaluation has: the operators' values, and lenses.</summary>
public static class EvalTypes
{
    // The numbers: each a concrete type with a size (an array's elements, read from a space,
    // keep theirs: a u16 is a u16). Int and Real are the ones the language makes (a literal, an operator's result):
    // i64 and f64. Their sizes and how their bytes read are the arrays' (Arrays.cs).
    public static readonly EvalType U8 = new() { Name = "u8", Kind = EvalKind.Int };
    public static readonly EvalType I8 = new() { Name = "i8", Kind = EvalKind.Int };
    public static readonly EvalType U16 = new() { Name = "u16", Kind = EvalKind.Int };
    public static readonly EvalType I16 = new() { Name = "i16", Kind = EvalKind.Int };
    public static readonly EvalType U32 = new() { Name = "u32", Kind = EvalKind.Int };
    public static readonly EvalType I32 = new() { Name = "i32", Kind = EvalKind.Int };
    public static readonly EvalType U64 = new() { Name = "u64", Kind = EvalKind.Int };
    public static readonly EvalType I64 = new() { Name = "i64", Kind = EvalKind.Int };
    public static readonly EvalType F16 = new() { Name = "f16", Kind = EvalKind.Real };
    public static readonly EvalType F32 = new() { Name = "f32", Kind = EvalKind.Real };
    public static readonly EvalType F64 = new() { Name = "f64", Kind = EvalKind.Real };
    public static readonly EvalType Int = I64;
    public static readonly EvalType Real = F64;
    public static readonly EvalType Bool = new() { Name = "bool", Kind = EvalKind.Bool };
    public static readonly EvalType Text = new() { Name = "text", Kind = EvalKind.Text };

    /// <summary>A node, by its id (a field naming one, an address literal $15): read through, the node it names in the model being evaluated (ModelEval).</summary>
    public static readonly EvalType Node = new() { Name = "node", Kind = EvalKind.Address, Text = (in Value v) => $"${v.AsNodeId.Value}" };
    /// <summary>An expression held as a value (a panel's lens): printed as written, not evaluated.</summary>
    public static readonly EvalType Expression = new() { Name = "expr", Kind = EvalKind.Opaque, Text = (in Value v) => v.Holder is Expr e ? Exprs.Text(e) : "none" };
    /// <summary>An object held as a value (a list in a row, a text buffer): as it is.</summary>
    public static readonly EvalType Object = new() { Name = "object", Kind = EvalKind.Opaque, Text = (in Value v) => v.Holder is System.Collections.ICollection c ? $"{c.Count} items" : v.Holder?.ToString() ?? "none" };

    /// <summary>A function value: calling it runs <paramref name="call"/>.</summary>
    public static Value Function(string name, string description, CallHook call) =>
        new(new EvalType { Name = name, Description = description, Kind = EvalKind.Function, Call = call }, 0, 0, 0, null);

    /// <summary>The type a value is, under every lens over it.</summary>
    public static EvalType? Bare(EvalType? t)
    {
        while (t?.Lens is { } lens) t = lens.Inner;
        return t;
    }
}

/// <summary>
/// What an evaluation sees: its symbol table, what each name in an expression means (Symbols); how an
/// address literal finds what it names (AddressLiterals); how a number in
/// a space is read (ReadSpace); and the evaluation's own state: the parents `it` names (Parents), and the expressions of
/// the parts stepped to (Children). Filled by the layers that own the
/// state, each adding its own: the language its builtin functions, the model its root and its handles, a layer its
/// items, the lens table its lenses.
/// Nothing else is reachable: what an app lets be evaluated is what it named.
/// </summary>
public sealed class EvalContext
{
    /// <summary>The symbol table: each name an expression may use, a function that says what it names now (so a name over the model reads the tree as it is when evaluated).</summary>
    public readonly Dictionary<string, Func<Value>> Symbols = new();

    /// <summary>
    /// Address literals, by their type: how the space that owns them finds what one names in the
    /// world these names see (the model: the node in the tree being evaluated, or none).
    /// </summary>
    public readonly Dictionary<EvalType, Func<Value, Value>> AddressLiterals = new();

    /// <summary>The parents `it` names, innermost last: `it` is the top, a parent's own `it` the one under it (Eval.Under).</summary>
    public Parent[] Parents = new Parent[16];
    public int ParentCount;

    /// <summary>
    /// The expressions of parts stepped to by code (Eval.At, Eval.Member), by their parent's and the step: made once, so a
    /// steady frame makes none; let go unused for KeepTicks selects.
    /// </summary>
    internal readonly Dictionary<ChildKey, ChildExpr> Children = new();
    internal long Ticks;   // Eval.Select's count
    internal const long KeepTicks = 120;

    /// <summary>
    /// How a number in a space is read (an array's element): the app's, installed once. Given
    /// a space, a byte offset and a buffer, it fills the buffer; false when the bytes are not there (yet, or at all).
    /// </summary>
    public SpaceRead? ReadSpace;

    /// <summary>
    /// How a member is written (Eval.Write): the app's, installed once beside ReadSpace, for what it lets be written
    /// (the model's nodes' fields).
    /// </summary>
    public SpaceWrite? WriteSpace;

    /// <summary>The model this context reads, when it reads one: its types, its published tree, and its Place (ModelEval.AddSymbols).</summary>
    public ModelRoot? Model;

    // A name added twice is a mistake (two layers claiming one name, a lens named as a function): Add throws.
    public void Add(string name, Func<Value> value) => Symbols.Add(name, value);
    public void Add(string name, Value value) => Symbols.Add(name, () => value);
}

/// <summary>A part's expression's key: its parent's expression, by reference, and its step.</summary>
readonly struct ChildKey(Expr parent, long index, string? name) : IEquatable<ChildKey>
{
    readonly Expr parent = parent;
    readonly long index = index;
    readonly string? name = name;
    public bool Equals(ChildKey other) => ReferenceEquals(parent, other.parent) && index == other.index && name == other.name;
    public override bool Equals(object? o) => o is ChildKey other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(parent), index, name);
}

/// <summary>A part's expression, and when it was last used.</summary>
sealed class ChildExpr
{
    public required Expr Expr;
    public long UsedAt;
}

/// <summary>A push of a parent (Eval.Under): disposed, the parents as they were before it.</summary>
public readonly struct ParentScope(EvalContext? ctx, int count) : IDisposable
{
    public void Dispose()
    {
        if (ctx is null) return;
        for (int i = count; i < ctx.ParentCount; i++) ctx.Parents[i] = default;
        ctx.ParentCount = count;
    }
}

public static partial class Eval
{
    /// <summary>
    /// <paramref name="v"/> without the lenses it is seen through: its own type's value (an artifact type, not
    /// dot(...) over it), as it prints by its type's Text.
    /// </summary>
    public static Value ValueWithoutLenses(in Value v) => v with { Type = EvalTypes.Bare(v.Type) };

    /// <summary>
    /// The context evaluations on this thread are in: what a
    /// type's hooks, given only values, read through (its places, its model). Set by the evaluator's entry
    /// points, and by an app once a frame (Select) for what it reads outside an evaluation.
    /// </summary>
    [ThreadStatic] public static EvalContext? Current;

    /// <summary>Selects <paramref name="ctx"/> as this thread's context.</summary>
    public static void Select(EvalContext ctx)
    {
        Current = ctx;
        if (++ctx.Ticks % EvalContext.KeepTicks != 0) return;
        foreach (var (key, child) in ctx.Children)
            if (ctx.Ticks - child.UsedAt > EvalContext.KeepTicks) ctx.Children.Remove(key);
    }

    /// <summary>The language's own functions' names: what code calls them by (Exprs.Call(Eval.CountName, …)).</summary>
    public const string CountName = "count";

    /// <summary>The language's own functions, as symbols: count(set).</summary>
    public static void AddBuiltinFunctionSymbols(EvalContext ctx)
    {
        ctx.Add(CountName, EvalTypes.Function(CountName, "How many parts a set has.",
            (in Value _, ReadOnlySpan<Value> args, Expr.Call _) => args.Length == 1 ? Value.Of(Count(args[0])) : Value.None));
    }

    /// <summary>
    /// <paramref name="e"/>'s value, in the context selected (<see cref="Select"/>: what its names mean). Total:
    /// None where there is nothing, or no context is selected.
    /// </summary>
    public static Value Run(Expr e) => Current is { } ctx ? Run(e, ctx) : Value.None;

    // Run, its context passed down: the evaluator's own recursion, and the one place it is selected from.
    static Value Run(Expr e, EvalContext ctx)
    {
        Current = ctx;   // hooks are given values, not contexts: they read the selected one
        var v = Step(e, ctx);
        if (v.Status != Status.Produced && v.Holder is null) v = v with { Holder = e };   // why is the step's or its hook's; where, this
        return e is Expr.It ? v : v with { Expr = e };   // reached by e; `it`'s, by its parent's
    }

    // One step of an expression, its parts evaluated by Run.
    static Value Step(Expr e, EvalContext ctx)
    {
        switch (e)
        {
            case Expr.Lit lit:
                return lit.Value.Type is { } literal && ctx.AddressLiterals.TryGetValue(literal, out var literalOf) ? literalOf(lit.Value) : lit.Value;
            case Expr.It: return It(ctx);
            case Expr.Name name: return ctx.Symbols.TryGetValue(name.Id, out var named) ? named() : Value.None with { Status = Status.UnknownName };
            case Expr.Member m:
            {
                var of = ValueFromAddress(Run(m.Of, ctx));   // a none, as it came; else its type's hook, which says NoMember for a key it has not
                return of.IsNone ? of : MemberOf(of, m.Key);
            }
            case Expr.Index ix:
            {
                var of = Run(ix.Of, ctx);
                if (of.IsNone) return of;
                var part = IndexStep(of, ValueFromAddress(Run(ix.At, ctx)));
                return part is { IsNone: true, Status: Status.Produced } ? Value.None with { Status = Status.NoPart } : part;
            }
            case Expr.Call call:
            {
                var callee = Run(call.Callee, ctx);
                if (callee.Type?.Call is not { } body) return callee.IsNone ? callee : Value.None with { Status = Status.NotCallable };
                var args = new Args();
                // A lens evaluates only what it shows; the rest are its own, kept as written.
                int n = Math.Min(callee.Kind == EvalKind.LensFunc ? Math.Min(call.Args.Length, 1) : call.Args.Length, Args.Size);
                for (int i = 0; i < n; i++) args[i] = Run(call.Args[i], ctx);
                return body(callee, ((Span<Value>)args)[..n], call);
            }
            // A side not Produced is the answer: not known yet. && and || stop at the left when it
            // decides, so the right may be a step that only the left makes safe to take.
            case Expr.Not not:
            {
                var of = ValueFromAddress(Run(not.Of, ctx));
                return of.Status != Status.Produced ? of : Value.Of(!of.AsBool);
            }
            case Expr.Binary b:
            {
                var left = ValueFromAddress(Run(b.Left, ctx));
                if (left.Status != Status.Produced) return left;
                if (b.Op is BinaryOp.And or BinaryOp.Or && left.AsBool == (b.Op == BinaryOp.Or)) return Value.Of(left.AsBool);
                var right = ValueFromAddress(Run(b.Right, ctx));
                return right.Status != Status.Produced ? right : b.Op is BinaryOp.And or BinaryOp.Or ? Value.Of(right.AsBool) : Compare(b.Op, left, right);
            }
        }
        return Value.None;
    }

    /// <summary>The value an address holds now; any other value as it is. For a function's hook that needs the value of an argument.</summary>
    public static Value ValueFromAddress(in Value v) => v.Type is { Kind: EvalKind.Address, Read: { } read } ? read(v) with { Expr = v.Expr } : v;

    //- a value as a number of the type the caller wants: a real as itself, an int or a bool as a whole number (a real
    //  cut to an int, rounded to a float); 0 for anything else

    public static T NumberFromValue<T>(in Value v) where T : System.Numerics.INumberBase<T> =>
        ValueFromAddress(v) is var x && x.Kind == EvalKind.Real ? T.CreateTruncating(x.Real) : T.CreateTruncating(x.AsInt);

    public static long IntFromValue(in Value v) => NumberFromValue<long>(v);
    public static float FloatFromValue(in Value v) => NumberFromValue<float>(v);
    public static double DoubleFromValue(in Value v) => NumberFromValue<double>(v);

    //- an expression field, evaluated, as a number (a rate, a range's end) or as how many parts it has; 0 for none

    public static T NumberFromExpr<T>(Expr? e) where T : System.Numerics.INumberBase<T> =>
        e is null ? T.Zero : NumberFromValue<T>(Run(e));

    public static long IntFromExpr(Expr? e) => NumberFromExpr<long>(e);
    public static float FloatFromExpr(Expr? e) => NumberFromExpr<float>(e);
    public static double DoubleFromExpr(Expr? e) => NumberFromExpr<double>(e);

    /// <summary>How many parts <paramref name="e"/> evaluates to (<see cref="Count(in Value)"/>); 0 for none.</summary>
    public static long CountFromExpr(Expr? e) => e is null ? 0 : Count(Run(e));

    //- `it`: the parents

    /// <summary>
    /// <paramref name="to"/> written where <paramref name="at"/> is (a lens's value is where what it shows is: its
    /// place is kept through it); a place a field of a model node (ValueId.FromModelField), written through the selected
    /// context's WriteSpace as the node's member. What edits a value calls (a slider pulled, a choice picked,
    /// a line typed), knowing only the value it was given. False, nothing written, for a value with no such place (a
    /// number worked out), or a context that writes none.
    /// </summary>
    public static bool Write(in Value at, in Value to)
    {
        if (Current is not { WriteSpace: { } write, Model: { } model }) return false;
        var (node, key) = ModelEval.AddressOf(model.Types, at);
        return key is not null && write(Value.Of(node), key, to);
    }

    /// <summary>Evaluates under <paramref name="expr"/> until disposed: `it` is its value, evaluated when first read.</summary>
    public static ParentScope PushIt(Expr expr) => Push(new Parent { Expr = expr });

    /// <summary>Evaluates under <paramref name="value"/> until disposed: `it` is it.</summary>
    public static ParentScope PushIt(in Value value) => Push(new Parent { Expr = value.Expr, Value = value, Evaluated = true });

    /// <summary>Evaluates with no `it` until disposed: the top of an evaluation.</summary>
    public static ParentScope PushNoIt() => Push(new Parent { Evaluated = true });

    /// <summary><paramref name="expr"/>'s value with `it` <paramref name="it"/>, read through (a field as its value).</summary>
    public static Value ValueFromExprWithIt(in Value it, Expr expr)
    {
        using var scope = PushIt(it);
        return ValueFromAddress(Run(expr));
    }

    static ParentScope Push(in Parent parent)
    {
        if (Current is not { } ctx) return default;
        if (ctx.ParentCount == ctx.Parents.Length) Array.Resize(ref ctx.Parents, ctx.Parents.Length * 2);
        var scope = new ParentScope(ctx, ctx.ParentCount);
        ctx.Parents[ctx.ParentCount++] = parent;
        return scope;
    }

    // The top parent's value, evaluated once, with itself popped.
    static Value It(EvalContext ctx)
    {
        if (ctx.ParentCount == 0) return Value.None;
        int top = ctx.ParentCount - 1;
        if (!ctx.Parents[top].Evaluated)
        {
            var parent = ctx.Parents[top];
            ctx.ParentCount = top;
            parent.Value = parent.Expr is { } e ? Run(e, ctx) : Value.None;
            parent.Evaluated = true;
            ctx.Parents[top] = parent;
            ctx.ParentCount = top + 1;
        }
        return ctx.Parents[top].Value;
    }

    /// <summary>What `it` is, as an expression; none with none.</summary>
    public static Expr? ItExpr() => Current is { ParentCount: > 0 } ctx ? ctx.Parents[ctx.ParentCount - 1].Expr : null;

    /// <summary>
    /// The value of <c>of[i]</c>: its part at <paramref name="i"/>, as any evaluation of <c>of[i]</c> is. The one
    /// way a reader gets a part: a table's rows, a tree's paths; none past the last.
    /// </summary>
    public static Value At(in Value of, long i)
    {
        var part = IndexStep(of, Value.Of(i));
        return DataExpr(of) is { } parent && !part.IsNone && Current is not null ? part with { Expr = Child(parent, i, null) } : part;
    }

    /// <summary>How many parts <paramref name="of"/> has (count(x)), as its type's Count hook says: 0 for anything that has none.</summary>
    public static long Count(in Value of)
    {
        var v = ValueFromAddress(of);
        return v.Type?.Count is { } count ? count(v) : 0;
    }

    /// <summary>The value of <c>of.name</c>, as its type's Member hook gives it; NoMember for a type with none.</summary>
    public static Value Member(in Value of, string name)
    {
        var part = MemberOf(of, name);
        return DataExpr(of) is { } parent && !part.IsNone ? part with { Expr = Child(parent, -1, name) } : part;
    }

    static Value MemberOf(in Value of, string name)
    {
        var v = ValueFromAddress(of);
        return v.Type?.Member is { } member ? member(v, name) : Value.None with { Status = Status.NoMember };
    }

    // What a value's parts are parts of: its expression, past the lens calls it was reached by (columns(x, …): x).
    static Expr? DataExpr(in Value of)
    {
        var e = of.Expr;
        for (var t = of.Type; t?.Lens is { } lens && lens.Call.Equals(e); t = lens.Inner) e = lens.Call.Args[0];   // by what it says: its type's call may be another as written
        return e;
    }

    // A part's expression, of[index] or of.name: made once.
    static Expr Child(Expr parent, long index, string? name)
    {
        var ctx = Current!;
        var key = new ChildKey(parent, index, name);
        if (ctx.Children.TryGetValue(key, out var found))
        {
            found.UsedAt = ctx.Ticks;
            return found.Expr;
        }
        Expr made = name is null ? parent.At(index) : parent.Get(name);
        ctx.Children[key] = new ChildExpr { Expr = made, UsedAt = ctx.Ticks };
        return made;
    }

    // of[at], of and at evaluated: the part its type's Index hook gives (a lensed type's: its lens's,
    // else what it shows'), not yet seen through its view: Run and At each apply that once.
    internal static Value IndexStep(in Value of, in Value at)
    {
        var v = ValueFromAddress(of);
        return v.Type?.Index is { } index ? index(v, at) : Value.None;
    }

    // A comparison: equality of anything, order of numbers; none for an order of anything else.
    static Value Compare(BinaryOp op, in Value l, in Value r)
    {
        if (op is BinaryOp.Eq or BinaryOp.NotEq) return Value.Of(Same(l, r) == (op == BinaryOp.Eq));
        bool numbers = l.Kind is EvalKind.Int or EvalKind.Real && r.Kind is EvalKind.Int or EvalKind.Real;
        if (!numbers) return Value.None;
        int order = l.Kind == EvalKind.Real || r.Kind == EvalKind.Real ? l.AsReal.CompareTo(r.AsReal) : l.AsInt.CompareTo(r.AsInt);
        return Value.Of(op switch
        {
            BinaryOp.Less => order < 0, BinaryOp.LessEq => order <= 0,
            BinaryOp.Greater => order > 0, _ => order >= 0,
        });
    }

    // The same value: numbers by number; anything else by its type and where it is (a node by its
    // slot and id, whichever tree it was read from), so a lens over a value is the value.
    static bool Same(in Value a, in Value b)
    {
        var l = ValueFromAddress(a);
        var r = ValueFromAddress(b);
        if (l.Kind is EvalKind.Int or EvalKind.Real or EvalKind.Bool && r.Kind is EvalKind.Int or EvalKind.Real or EvalKind.Bool)
            return l.Kind == EvalKind.Real || r.Kind == EvalKind.Real ? l.AsReal == r.AsReal : l.AsInt == r.AsInt;
        if (l.Kind == EvalKind.Text && r.Kind == EvalKind.Text) return l.AsText == r.AsText;
        if (EvalTypes.Bare(l.Type) != EvalTypes.Bare(r.Type)) return false;
        if (l.IsNone) return true;
        return l.At == r.At && l.Id.Equals(r.Id) && (l.Kind == EvalKind.Parts ? true : Equals(l.Holder, r.Holder));
    }

    // A call's arguments, evaluated, on the stack.
    [InlineArray(Size)]
    struct Args
    {
        public const int Size = 8;
        Value _0;
    }
}

/// <summary>Building expressions in code, and printing them and their values.</summary>
public static class Exprs
{
    public static Expr Name(string id) => new Expr.Name(id);
    public static readonly Expr It = new Expr.It();

    /// <summary>
    /// <paramref name="e"/> with every it in it replaced by <paramref name="with"/>: a type view's expression over a
    /// value (bitmap(heat(range(it, 0, 1), Viridis), ...)) made an expression of its own, over what a view shows.
    /// </summary>
    public static Expr WithIt(Expr e, Expr with) => e switch
    {
        Expr.It => with,
        Expr.Member m => m with { Of = WithIt(m.Of, with) },
        Expr.Index i => i with { Of = WithIt(i.Of, with), At = WithIt(i.At, with) },
        Expr.Call c => c with { Callee = WithIt(c.Callee, with), Args = [.. c.Args.Select(a => WithIt(a, with))] },
        Expr.Not n => n with { Of = WithIt(n.Of, with) },
        Expr.Binary b => b with { Left = WithIt(b.Left, with), Right = WithIt(b.Right, with) },
        _ => e,
    };
    public static Expr Lit(long n) => new Expr.Lit(Value.Of(n));
    public static Expr Lit(double x) => new Expr.Lit(Value.Of(x));
    public static Expr Lit(string s) => new Expr.Lit(Value.Of(s));
    public static Expr Lit(in Value v) => new Expr.Lit(v);
    public static Expr Call(string name, params Expr[] args) => new Expr.Call(new Expr.Name(name), args);

    public static Expr Get(this Expr of, string name) => new Expr.Member(of, name);
    public static Expr At(this Expr of, long index) => new Expr.Index(of, Lit(index));
    public static Expr At(this Expr of, Expr at) => new Expr.Index(of, at);
    public static Expr Op(this Expr l, BinaryOp op, Expr r) => new Expr.Binary(op, l, r);

    /// <summary>
    /// Its text: <c>root.graph.mode[0].source.name</c>, <c>count(x) &gt; 2</c>; what
    /// <see cref="ExpParser.Parse"/> reads back as the same expression (docs/proposals/expression-grammar.md),
    /// parenthesised only where the order of operations needs it.
    /// </summary>
    public static string Text(Expr e) => e switch
    {
        Expr.Name n => n.Id,
        Expr.It => "it",
        Expr.Member m => $"{Operand(m.Of, ExprLevel.Postfix)}.{m.Key}",
        Expr.Index ix => $"{Operand(ix.Of, ExprLevel.Postfix)}[{Text(ix.At)}]",
        Expr.Call c => $"{Operand(c.Callee, ExprLevel.Postfix)}({string.Join(", ", c.Args.Select(Text))})",
        Expr.Lit l => LitText(l.Value),
        Expr.Not n => $"!{Operand(n.Of, ExprLevel.Unary)}",
        // A chain leans left (a && b && c is (a && b) && c), so a right side as loose as its operator
        // keeps its parentheses; one comparison never takes another bare (a < b < c does not parse).
        Expr.Binary b => $"{Operand(b.Left, Level(b) == ExprLevel.Compare ? Level(b) + 1 : Level(b))} {OpText(b.Op)} {Operand(b.Right, Level(b) + 1)}",
        _ => "?",
    };

    // How tightly each form holds together (ExprLevel), as the parser reads it: an operand looser than
    // its place needs its parentheses.
    static int Level(Expr e) => e switch
    {
        Expr.Binary b => ExprSymbols.Table[(int)b.Op].Level,
        Expr.Not => ExprLevel.Unary,
        _ => ExprLevel.Postfix,
    };
    static string Operand(Expr e, int least) => Level(e) < least ? $"({Text(e)})" : Text(e);

    // A literal as the parser reads it back: an int as it is, a real always with a point or an exponent
    // (2.0, not 2, which is an int), every digit kept; a text quoted, escaped; an address as $id.
    static string LitText(in Value v)
    {
        switch (v.Kind)
        {
            case EvalKind.Int: return v.At.ToString(System.Globalization.CultureInfo.InvariantCulture);
            case EvalKind.Bool: return v.At != 0 ? "true" : "false";
            case EvalKind.Real:
            {
                if (!double.IsFinite(v.Real)) return "none";   // no text for NaN or infinity: it does not parse
                var r = v.Real.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                return r.AsSpan().IndexOfAny('.', 'E') >= 0 ? r : r + ".0";
            }
            case EvalKind.Text:
            {
                var sb = new System.Text.StringBuilder("\"");
                foreach (char c in v.AsText)
                    sb.Append(c switch { '"' => "\\\"", '\\' => "\\\\", '\n' => "\\n", '\t' => "\\t", _ => c.ToString() });
                return sb.Append('"').ToString();
            }
            default: return ValueText(v);   // an address: its type's text, $15
        }
    }

    static string OpText(BinaryOp op) => ExprSymbols.Table[(int)op].Text;

    /// <summary>A value as text: a number, a quoted text, a thing as its type prints it, a set's parts; a lens is named around it.</summary>
    public static string ValueText(in Value v)
    {
        if (v.Type?.Lens is { } lens) return $"{lens.Func.Name}({ValueText(v with { Type = lens.Inner })})";
        if (v.Type is { Kind: EvalKind.Address, Read: { } read }) return ValueText(read(v));
        if (v.Type?.Text is { } text) return text(v);
        switch (v.Kind)
        {
            case EvalKind.None: return NoneText(v);
            case EvalKind.Int: return v.At.ToString();
            case EvalKind.Real: return v.Real.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            case EvalKind.Bool: return v.At != 0 ? "true" : "false";
            case EvalKind.Text: return $"\"{v.AsText}\"";
            case EvalKind.Parts when v.Type!.Count is not null:
            {
                long n = Eval.Count(v);
                var parts = new string[Math.Min(n, 16)];
                for (int i = 0; i < parts.Length; i++) parts[i] = ValueText(Eval.IndexStep(v, Value.Of((long)i)));   // as they are: printing applies no views
                return $"[{string.Join(", ", parts)}{(n > parts.Length ? ", …" : "")}]";
            }
            default: return v.Type!.Name;
        }
    }

    // A none, and why: what was asked for and not made yet, or the part of the expression that found nothing.
    static string NoneText(in Value v) => v.Status switch
    {
        Status.Produced => "none",
        Status.Pending => $"pending: {v.Holder} not produced yet",
        _ => $"none: {(v.Holder is Expr where ? Text(where) : "it")} {Failed[(int)v.Status]}",
    };
    static readonly string[] Failed = ["", "", "is no name", "is no member", "is no part", "is not a function", "is gone"];   // by Status
}

namespace Bibui.Commands;

// The model's nouns, beside the commands' verbs (OpInfo): each kind of node, by its index (what a tree
// node's Kind holds, and its table's place in ModelStore.Tables), what it is called, its row's shape (its
// fields, each its own EvalType), the kinds that sit under it, its row commands, and how its table is made.
// What code that holds only an id reads a node through: the evaluator, node.set, the port, an agent
// (model.schema). Code that knows the kind (a command) uses its typed table and never needs it.
//
// The typing of a node's values is its row's: a record with real fields, checked by the compiler. So a
// kind does not type values; it says where a node's row is kept and what may sit under it. A kind is an
// index rather than a name, because the tree is built by code, not parsed from text; the name is kept for
// the edges (the port, expressions). cmdgen writes an app's kinds ([NodeSet]); the library adds the root's
// place.

/// <summary>
/// A node set: a static class (or a record) whose nested records are the model's kinds of node, as
/// a command set's are its commands. Each record is a kind (<c>Panel</c> is <c>panel</c>); its
/// parameters are the keys it holds (<c>long Submits</c> is <c>submits</c>, an Int), a parameter
/// whose type is another kind of the set is a child node of that kind, and [Description] says what
/// each is. A kind with fields is a row kind: its record is its row, kept in its table by the node's id.
/// cmdgen writes from them the set's schema, kind names and tables (<c>&lt;Set&gt;Kinds</c>,
/// <c>&lt;Set&gt;Tables</c>), so a key is spelt in one place, the declaration.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class NodeSetAttribute : Attribute;

/// <summary>A child kind that may repeat under its parent: a list (<c>[Many] Panel Panel</c>).</summary>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class ManyAttribute : Attribute;

/// <summary>
/// Where a kind sits: under <paramref name="parent"/>, one, or many (<see cref="Many"/>), as a parameter
/// <c>[Many] Case Case</c> of the parent would say, said on the kind instead, so a kind whose record is its
/// data (a <c>record struct</c>: its fields are a table's row) holds only its fields. cmdgen adds it to the
/// parent's children.
/// </summary>
[AttributeUsage(AttributeTargets.Struct | AttributeTargets.Class, AllowMultiple = true)]
public sealed class InAttribute(Type parent) : Attribute
{
    public Type Parent { get; } = parent;
    public bool Many { get; init; }
}

/// <summary>
/// A kind's row: what a node of the kind shows and offers wherever it is shown, in order. A key (<c>nameof(Note)</c>) is a field, its value; a command
/// (<c>typeof(Cmd.Panel_Close)</c>) is one the row can take, made from a context holding the node,
/// its ancestors and its children, and there while that context fills it. Neither says what it
/// looks like: that is the app's, which builds its UI from the row; an agent reads the same row.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct)]
public sealed class RowAttribute(params object[] entries) : Attribute
{
    public object[] Entries { get; } = entries;
}

/// <summary>
/// A field a person or an agent may change directly, by its address, not through a command of its
/// own: set by a generic node.set (<c>ModelEval.Set</c>, checked against its type), or, a text
/// buffer, typed into in place. Only such a field is offered for editing.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class EditableAttribute : Attribute;

/// <summary>One entry of a kind's row: a field, by its key (Op null), or a command, by its entry in its set's table (Name its wire name).</summary>
public readonly record struct RowEntry(string Name, OpInfo? Op);

/// <summary>
/// One entry of a node's row as it is now (<see cref="Schemas.RowOf"/>): a field, by its key and its type
/// (whether it is editable), or a command its context can make. What the app maps to what it shows, and
/// the outline writes; no widget.
/// </summary>
public readonly record struct RowItem(string? Field, EvalType? Type, OpInfo? Command);

/// <summary>
/// The kind indices the library gives: none (a free slot), the root. An app's kinds
/// follow, from <see cref="FirstApp"/> (cmdgen numbers them; an app's <c>Root</c> record is the root).
/// </summary>
public static class Kinds
{
    public const ushort None = 0;
    public const ushort Root = 1;
    public const ushort FirstApp = 2;
}

/// <summary>A kind that sits under another: its index, and whether many may (a list) or one.</summary>
public readonly record struct ChildKind(ushort Kind, bool Many);

/// <summary>
/// One kind of node, the same for every tree: its index, its name, its row's shape (null: no fields), the
/// kinds under it, its row commands (<see cref="RowAttribute"/>), and how its table is made. Its rows in a
/// tree are <c>t.Tables[Index]</c>.
/// </summary>
public sealed class KindInfo
{
    public required ushort Index;                 // its tree nodes' Kind, and its table's place in ModelStore.Tables
    public required string Name;                  // case: the port's, an expression's, a file's name for it
    public string Label = "";                     // Case: a person's
    public string Description = "";
    public EvalType? Shape;                       // its row's shape: its fields, each its own type (cmdgen's {Record}Eval.Type); null: none
    public ChildKind[] Children = [];             // the kinds that sit under it
    public RowEntry[]? Row;                       // what a node of it shows and offers
    public string? Icon;
    public Func<ModelClock, object>? NewTable;    // a row kind's: its table (a Table<T, TId>), on a model's clock

    // A row kind's rows, for code that holds only a node's id (cmdgen's, per kind; the library's for its view
    // rules). The per-kind code lives in this table, written once per kind, so generic code (the evaluator,
    // node.set, the port) indexes it by kind and never switches over the app's kinds.
    public RowRead? ReadRow;                      // a leaf of the node's row, along a path in it (the model space's fields)
    public RowWrite? WriteRow;                    // node.set: a field by key; false for a key or a value it refuses
    public Action<ModelStore, NodeId>? AddRow;    // a node of the kind made: its row, the declared defaults (Nodes.New)
    public Action<ModelStore, NodeId>? RemoveRow; // a node released: its row (Nodes.Release)
    public RowDiffSince? DiffRow;                 // the change output: its fields that differ between a generation and now
}

/// <summary>What a step within a row is: a member of its shape, by its index in its Members; an element of a list, by its index; a list's count.</summary>
public enum StepKind : byte { Member, Element, Count }

/// <summary>One step within a row.</summary>
public readonly record struct Step(StepKind Kind, long At);

/// <summary>A leaf of node's row at path.</summary>
public delegate Value RowRead(ModelStore t, NodeId node, ReadOnlySpan<Step> path);

/// <summary>Node's row with its field key set to value; false for a key or a value the field refuses.</summary>
public delegate bool RowWrite(ModelStore t, NodeId node, string key, Value value);

/// <summary>Node's row's fields that differ between generation since (as it saw it) and now, into.</summary>
public delegate void RowDiffSince(ModelStore t, NodeId node, long since, List<(string Field, Value Before, Value After)> into);

/// <summary>
/// A table whose rows are the values of an enum named <paramref name="enumName"/>: cmdgen writes the enum
/// from the table's first column (a name per row: "card" is Body.Card), in its order, and <c>BodyNames</c>
/// (each value's name, and its label: the table's column named Label when it has one, else the name). The
/// table is indexed by the enum (Bodies[(int)body]), so it has a row for every value by construction and
/// the two cannot drift apart. A
/// field of the enum is kept as its value, may hold only its names (its type's <see cref="EvalType.Choices"/>),
/// and is picked from them, each shown by its label.
/// </summary>
[AttributeUsage(AttributeTargets.Field)]
public sealed class EnumTableAttribute(string enumName) : Attribute
{
    public string EnumName { get; } = enumName;
}

/// <summary>An app's kinds, by index (a node's Kind), and by name (the port's, an expression's). Made by <see cref="Schemas.Make"/>.</summary>
public sealed class Schema
{
    public KindInfo?[] Kinds = [];                               // by index; null for an index no kind has (none)
    public readonly Dictionary<string, ushort> ByName = new();
}

public static class Schemas
{
    /// <summary>
    /// A schema of an app's kinds. An app without a root kind gets a bare one. Two kinds at one index, or one
    /// name twice, is a mistake: it throws.
    /// </summary>
    public static Schema Make(params KindInfo[] kinds)
    {
        var s = new Schema();
        var root = Array.Find(kinds, k => k.Index == Kinds.Root) ?? new KindInfo { Index = Kinds.Root, Name = Nodes.RootKey, Label = "Root" };
        Add(s, root);
        foreach (var k in kinds) if (k != root) Add(s, k);
        return s;
    }

    static void Add(Schema s, KindInfo kind)
    {
        if (kind.Index >= s.Kinds.Length) Array.Resize(ref s.Kinds, kind.Index + 1);
        if (s.Kinds[kind.Index] is not null) throw new InvalidOperationException($"Two kinds at index {kind.Index}: {s.Kinds[kind.Index]!.Name} and {kind.Name}.");
        s.Kinds[kind.Index] = kind;
        s.ByName.Add(kind.Name, kind.Index);
    }

    /// <summary>The kind at <paramref name="kind"/>, or null when the schema has none there.</summary>
    public static KindInfo? Of(Schema s, ushort kind) => kind < s.Kinds.Length ? s.Kinds[kind] : null;

    /// <summary>
    /// The row of a node of <paramref name="kind"/>, added to <paramref name="into"/>: its kind's [Row], each
    /// field as declared, each command <paramref name="offered"/> (the model's Offers: the context where it is
    /// drawn holds what it reads; null: every one). A row's commands take no arguments (<see cref="OpInfo.Cmd"/>):
    /// what they need is the context's. Allocates nothing.
    /// </summary>
    public static void RowOf(KindInfo kind, Func<OpInfo, bool>? offered, List<RowItem> into)
    {
        foreach (var entry in kind.Row ?? [])
        {
            if (entry.Op is { } op)
            {
                if (op.Cmd is not null && (offered is null || offered(op))) into.Add(new(null, null, op));
                continue;
            }
            foreach (var (key, type) in kind.Shape?.Members ?? [])
                if (key == entry.Name) into.Add(new(key, type, null));
        }
    }

    /// <summary>The kind called <paramref name="name"/>, or null.</summary>
    public static KindInfo? Named(Schema s, string name) => s.ByName.TryGetValue(name, out var at) ? s.Kinds[at] : null;

    /// <summary>
    /// <paramref name="t"/>'s tables, one per row kind, at its index: made the first time a tree is asked for
    /// them (a tree made without them, a test's), and shared by its generations from then on.
    /// </summary>
    public static object?[] TablesOf(Schema s, ModelStore t)
    {
        if (t.Schema == s) return t.Tables;
        var all = new object?[Math.Max(s.Kinds.Length, t.Tables.Length)];
        t.Tables.CopyTo(all, 0);
        foreach (var k in s.Kinds)
            if (k?.NewTable is { } make && all[k.Index] is null) all[k.Index] = make(t.Clock);
        (t.Tables, t.Schema) = (all, s);
        // The nodes made before (a test's plain tree): each its kind's row, as making it would have added.
        for (int slot = Nodes.Root; slot != 0; slot = Nodes.NextInTree(t, slot))
            Of(s, Nodes.At(t, slot).Kind)?.AddRow?.Invoke(t, Nodes.IdOf(t, slot));
        return all;
    }
}

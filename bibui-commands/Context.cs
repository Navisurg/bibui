using System.Text.Json;

namespace Bibui.Commands;

// The context: the environment a command runs in, which panel, which case, which node; its arguments are
// what to do. A field holds any type: a node of the model, or a key of a layer's (a case's). It is the
// app's own type, cmdgen's Context, a field per thing some command depends on
// ([Context.DependsOn<PanelId>(Role.From)] on a command), and View. The model keeps a stack of them
// (Model.ContextScope: the code inside a scope is in it) and queues each command with a copy of the top;
// the apply is given it. The library never reads a field of one: it stores, copies and hands back, and
// asks the app's functions (ContextOps) for the rest.

/// <summary>
/// The roles a node can play in a command, a fixed vocabulary: the field a command depends on is its
/// kind's in that role (<c>[Context.DependsOn&lt;PanelId&gt;(Role.From)]</c> is the context's PanelFrom), so
/// two commands with a panel and a second one share one field each, however many commands there are.
/// </summary>
public enum Role : byte
{
    /// <summary>The node the code is about: the context's field named as its kind (Panel).</summary>
    This,
    /// <summary>Where something comes from, of two of a kind (PanelFrom).</summary>
    From,
    /// <summary>Where something goes, of two of a kind (PanelTo).</summary>
    To,
}

/// <summary>Whether <paramref name="ctx"/> lacks the field named <paramref name="field"/> (its wire name): nothing set there.</summary>
public delegate bool LacksContext<TCtx>(in TCtx ctx, string field) where TCtx : struct;

/// <summary>
/// Sets <paramref name="ctx"/>'s field named <paramref name="field"/> (its wire name) to <paramref name="value"/>, when
/// it is a value of the field's type (a text for a string, a number for a number, an enum's name or number): false,
/// and ctx as it was, else, and for a node (nothing asks for one) or a type it does not know.
/// </summary>
public delegate bool FillContext<TCtx>(ref TCtx ctx, string field, in Value value) where TCtx : struct;

/// <summary>
/// The fields <paramref name="op"/> declares, read from a request into <paramref name="ctx"/> by their names,
/// beside the command's arguments: a node as its handle (<c>"panel": "#7"</c>), any other value as its JSON
/// (<c>"case": {"Id": "case-123"}</c>); one left out stays as it was. Null, or why one does not read: not
/// a handle, not a node of its kind in <paramref name="tree"/>, or a value its JSON does not read.
/// </summary>
public delegate string? ReadContext<TCtx>(OpInfo op, JsonElement request, ModelStore tree, ref TCtx ctx) where TCtx : struct;

/// <summary>The fields <paramref name="op"/> declares, written beside its arguments: only those, and only the ones set.</summary>
public delegate void WriteContext<TCtx>(Utf8JsonWriter json, OpInfo op, in TCtx ctx) where TCtx : struct;

/// <summary>
/// An app's functions over its context, cmdgen's (<c>Context.Ops</c>): what library code that never names a
/// field needs (the model's <see cref="Model{TCtx}.Offers"/>, the test port, the log).
/// </summary>
public sealed class ContextOps<TCtx> where TCtx : struct
{
    public required LacksContext<TCtx> Lacks;
    public required ReadContext<TCtx> Read;
    public required WriteContext<TCtx> Write;
    public required FillContext<TCtx> Fill;

    /// <summary>The first field <paramref name="op"/> declares that <paramref name="ctx"/> lacks (<see cref="OpInfo.Context"/>, <see cref="Lacks"/>), or null when it holds them all.</summary>
    public ArgInfo? Missing(in TCtx ctx, OpInfo op)
    {
        foreach (var field in op.Context)
            if (Lacks(ctx, field.Name)) return field;
        return null;
    }
}

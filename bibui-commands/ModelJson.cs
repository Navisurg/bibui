// The model, read by a client, as JSON where text does not do: model.log answers the commands logged after a
// generation, each as a client sends it; model.schema answers what each name is, and which commands a menu on it
// offers. The tree itself is text (ModelText): model.get answers an outline.

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Bibui.Commands;

public static class ModelJson
{
    /// <summary>
    /// The logged commands of generations after <paramref name="since"/>, oldest first: each one's command, the context it
    /// ran in (the fields its entry in <paramref name="ops"/> declares, beside its arguments, as a client sends them), and
    /// what pushed it.
    /// </summary>
    public static void Log<TCtx>(Utf8JsonWriter json, Model<TCtx> model, JsonTypeInfo<Cmd> commands, IReadOnlyList<OpInfo> ops, long since) where TCtx : struct
    {
        json.WriteStartObject();
        json.WriteNumber("gen", model.Gen);
        json.WriteStartArray("entries");
        foreach (var entry in model.Log)
        {
            if (entry.Gen <= since) continue;
            json.WriteStartObject();
            json.WriteNumber("gen", entry.Gen);
            if (entry.CauseGen != 0) json.WriteNumber("cause", entry.CauseGen);
            json.WritePropertyName("cmd");
            Cmd(json, entry.Cmd, entry.Ctx, commands, ops, model.Context);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteEndObject();
    }

    /// <summary>
    /// A command as a client sends it: its JSON (the app's or the library's: one JSON for both), and beside
    /// its arguments the fields of <paramref name="ctx"/> its entry in <paramref name="ops"/> declares.
    /// </summary>
    public static void Cmd<TCtx>(Utf8JsonWriter json, Cmd cmd, in TCtx ctx, JsonTypeInfo<Cmd> commands, IReadOnlyList<OpInfo> ops, ContextOps<TCtx>? context) where TCtx : struct
    {
        OpInfo? op = null;
        foreach (var o in ops) if (o.Type == cmd.GetType()) { op = o; break; }
        if (op is null || op.Context.Length == 0 || context is null)
        {
            JsonSerializer.Serialize(json, cmd, commands);
            return;
        }
        // Its arguments as its JSON writes them, then its context beside them, in the one object.
        using var written = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(cmd, commands));
        json.WriteStartObject();
        foreach (var property in written.RootElement.EnumerateObject()) property.WriteTo(json);
        context.Write(json, op, ctx);
        json.WriteEndObject();
    }

    /// <summary>The app's names: each its label, description, value type, whether it is editable, and the commands a menu on it offers.</summary>
    public static void Schema(Utf8JsonWriter json, ModelStore m)
    {
        json.WriteStartArray();
        foreach (var meta in m.Meta)
        {
            json.WriteStartObject();
            json.WriteString("name", meta.Name);
            json.WriteString("label", meta.Label);
            json.WriteString("description", meta.Description);
            if (meta.ValueType is { } type) json.WriteString("value", type.Name);
            if (meta.Editable) json.WriteBoolean("editable", true);
            if (meta.Row.Length > 0)
            {
                json.WriteStartArray("row");
                foreach (var op in meta.Row)
                {
                    json.WriteStartObject();
                    json.WriteString("command", op.Wire);
                    json.WriteString("text", op.Short ?? op.Label);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
            }
            json.WriteEndObject();
        }
        json.WriteEndArray();
    }
}

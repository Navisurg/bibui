// cmdgen: the code a command set implies, written before the app compiles (Bibui.Commands'
// build step, buildTransitive/Bibui.Commands.targets).
//
//     cmdgen <output.cs> <source.cs | @list>...
//
// A command set is a `partial record` marked [CommandSet], with its commands as records
// nested in it. For each set it writes:
//
//   - its wire names, as [JsonDerivedType] lines on a partial of the set, for
//     System.Text.Json's generator to read like hand-written ones: Counter_Set is "counter.set";
//   - a push method per command, reached through `model.Cmds` on a Model of that set, and
//     `push.Cmds` on the Pushes an apply is given: model.Cmds.CounterSet(42) pushes
//     new Cmd.Counter_Set(42);
//   - its table, <Set>Ops: each command's wire name, label ([Label]), description
//     ([Description], on the record and on its arguments), contracts ([ReadsOnly]), type and
//     arguments, looked up by command, wire name, type or label.
//
// And the app's context: the environment a command runs in (which panel, which case), apart from its
// arguments (what to do). A command declares what it reads, [Context.DependsOn(N.Panel, Role.From)] (a
// node of a name, a constant of the app's) or [Context.DependsOn<CaseKey>] (a value of a type), and the Context is a field per name
// or type and role some command declares (Panel, PanelFrom), and View: one struct, the model's stack's
// (Model<Context>). Beside it, its functions (Context.Ops): what a command lacks, and its declared fields on
// the wire. In the table, each command's declared fields (OpInfo.Context), and for one without arguments,
// the command itself (OpInfo.Cmd): what a menu's button pushes, in the context where it is drawn.
//
// It warns of a command no `case` or pattern names, which nothing would handle (CMDGEN4),
// and of one without a [Description], which a palette or a client can only show by name
// (CMDGEN5). Arguments need no description: their names usually say enough.
//
// Syntax only: the attributes are read from the source, as written, and copied into the
// table, so nothing is reflected at run time. The file is only rewritten when it changes,
// so an unchanged command set does not make the app recompile.

using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

if (args.Length < 2)
{
    Console.Error.WriteLine("usage: cmdgen <output.cs> <source.cs | @list>...");
    return 2;
}
var output = args[0];
var sources = args.Skip(1).SelectMany(a => a.StartsWith('@') ? File.ReadAllLines(a[1..]) : [a])
    .Where(p => p.Length > 0 && Path.GetFullPath(p) != Path.GetFullPath(output));

//- the sets, by their attribute; then a set's commands, the records nested in any of its
// partials (the attribute need only be on one)
var roots = sources.Select(p => CSharpSyntaxTree.ParseText(File.ReadAllText(p), path: p).GetCompilationUnitRoot()).ToList();
var sets = new List<(string Name, string? Namespace, List<RecordDeclarationSyntax> Commands)>();
foreach (var type in roots.SelectMany(r => r.DescendantNodes().OfType<RecordDeclarationSyntax>()))
    if (type.Parent is not TypeDeclarationSyntax && Attribute(type.AttributeLists, "CommandSet") is not null
        && !sets.Any(s => s.Name == type.Identifier.Text && s.Namespace == NamespaceOf(type)))
        sets.Add((type.Identifier.Text, NamespaceOf(type), []));
foreach (var record in roots.SelectMany(r => r.DescendantNodes().OfType<RecordDeclarationSyntax>()))
{
    if (record.Parent is TypeDeclarationSyntax) continue;
    int set = sets.FindIndex(s => s.Name == record.Identifier.Text && s.Namespace == NamespaceOf(record));
    if (set >= 0) sets[set].Commands.AddRange(record.Members.OfType<RecordDeclarationSyntax>());
}

//- the app's names: the constants of its classes (N.Panel = "panel"), what [Context.DependsOn(N.Panel)] names a
// node by; a name by its constant's identifier
var nodeNames = new Dictionary<string, string>();   // a constant's identifier (Panel) → its name ("panel")
foreach (var type in roots.SelectMany(r => r.DescendantNodes().OfType<TypeDeclarationSyntax>()))
    foreach (var field in type.Members.OfType<FieldDeclarationSyntax>())
        if (field.Modifiers.Any(m => m.Text == "const") && field.Declaration.Variables is [{ Initializer.Value: LiteralExpressionSyntax { Token.Value: string name } } v])
            nodeNames.TryAdd(v.Identifier.Text, name);

// The plain enums: any enum declared here (ArtifactType). A context field of one is filled from its name or number.
foreach (var e in roots.SelectMany(r => r.DescendantNodes().OfType<EnumDeclarationSyntax>()))
{
    var outer = e.Ancestors().OfType<TypeDeclarationSyntax>().Reverse().Select(t => t.Identifier.Text + ".");
    Enums.Plain[e.Identifier.Text] = $"global::{(NamespaceOf(e) is { } pns ? pns + "." : "")}{string.Concat(outer)}{e.Identifier.Text}";
}

//- the commands nothing handles: a command whose type no `case` or pattern names anywhere is
// dropped when pushed, and only the app's log would say so. A warning, not an error: one may be
// pushed before its handler is written.
var handled = new HashSet<string>();
foreach (var root in roots)
    foreach (var node in root.DescendantNodes())
    {
        SyntaxNode? label = node switch
        {
            CaseSwitchLabelSyntax c => c.Value,          // case Cmd.Panel_Spawn:
            PatternSyntax p => p,                        // case Cmd.Panel_Focus(var id):, x is Cmd.Focus_Left
            _ => null,
        };
        if (label is null) continue;
        foreach (var name in label.DescendantNodesAndSelf())
            if (name is QualifiedNameSyntax or MemberAccessExpressionSyntax) handled.Add(name.ToString().Replace(" ", ""));
    }
foreach (var (set, _, commands) in sets)
    foreach (var c in commands)
    {
        if (!handled.Contains($"{set}.{c.Identifier.Text}"))
            Console.Error.WriteLine($"{Where(c)}: warning CMDGEN4: Nothing handles {set}.{c.Identifier.Text}: no case names it, so it is dropped when pushed.");
        if (Attribute(c.AttributeLists, "Description") is null)
            Console.Error.WriteLine($"{Where(c)}: warning CMDGEN5: {set}.{c.Identifier.Text} has no [Description]: a palette or a client sees only its name.");
    }

bool failed = false;
void Fail(SyntaxNode at, string message)
{
    Console.Error.WriteLine($"{Where(at)}: error CMDGEN30: {message}");
    failed = true;
}

//- the context: what each command reads from it. [Context.DependsOn(N.Panel, Role.From)]: a node of a name (a
// constant of the app's), in a role (This when none is said), its field named by the constant and the
// role (PanelFrom), on the wire panel_from, its handle "#7" checked to name a node of that name.
// [Context.DependsOn<T>(Role)]: a value of any type, its field named by the type, its name with Id or Key cut from
// its end (NodeId: Node; CaseKey: Case), a NodeId its handle, any other type its own JSON. Or a field the app
// declares itself, in its own part of Context (public string CaseId { get; init; }), named:
// [Context.DependsOn(nameof(Context.CaseId))]; its type is the declaration's, on the wire case_id.
// The Context is every field some command declares, each once, in the order first declared.
var declaredFields = new Dictionary<string, string>();   // the app's own fields of Context: name → type
foreach (var record in roots.SelectMany(r => r.DescendantNodes().OfType<RecordDeclarationSyntax>()))
    if (record.Identifier.Text == "Context" && record.Modifiers.Any(m => m.Text == "partial"))
        foreach (var property in record.Members.OfType<PropertyDeclarationSyntax>())
            declaredFields[property.Identifier.Text] = property.Type.ToString();
var contextFields = new List<(string Field, string Wire, string Type, string? Kind, bool Node)>();
var dependsOn = new Dictionary<RecordDeclarationSyntax, List<(string Field, string Wire, string Type, string? Kind, bool Node)>>();
foreach (var (set, _, commands) in sets)
    foreach (var c in commands)
    {
        var fields = new List<(string Field, string Wire, string Type, string? Kind, bool Node)>();
        void Declare((string Field, string Wire, string Type, string? Kind, bool Node) f, AttributeSyntax a)
        {
            if (fields.Any(x => x.Field == f.Field)) { Fail(a, $"{set}.{c.Identifier.Text} depends on {f.Field} twice."); return; }
            fields.Add(f);
            if (contextFields.FindIndex(x => x.Field == f.Field) is var at and >= 0)
            {
                if (contextFields[at].Type != f.Type || contextFields[at].Kind != f.Kind)
                    Fail(a, $"{f.Field} is a {contextFields[at].Kind ?? contextFields[at].Type} to one command and a {f.Kind ?? f.Type} to {set}.{c.Identifier.Text}.");
            }
            else contextFields.Add(f);
        }
        foreach (var a in c.AttributeLists.SelectMany(l => l.Attributes).Where(a => IsNamed(a, "DependsOn")))
        {
            var attrArgs = a.ArgumentList?.Arguments ?? default;
            var roleText = (a.Name is GenericNameSyntax ? attrArgs.FirstOrDefault() : attrArgs.Skip(1).FirstOrDefault())?.Expression.ToString();
            var role = roleText is { } r ? r[(r.LastIndexOf('.') + 1)..] : "This";
            if (role is not ("This" or "From" or "To")) { Fail(a, $"{set}.{c.Identifier.Text}: {role} is no Role: This, From or To."); continue; }
            var suffix = role == "This" ? "" : role;
            var type = a.Name.DescendantNodesAndSelf().OfType<GenericNameSyntax>().FirstOrDefault()?.TypeArgumentList.Arguments.FirstOrDefault()?.ToString();
            if (type is null)
            {
                var said = attrArgs.FirstOrDefault()?.Expression;
                // a node of a name: N.Panel, a constant of the app's
                if (said is MemberAccessExpressionSyntax { Name.Identifier.Text: var constant } && nodeNames.TryGetValue(constant, out var nodeName))
                {
                    var nodeField = constant + suffix;
                    Declare((nodeField, Snake(nodeField), "global::Bibui.Commands.NodeId", Quote(nodeName), true), a);
                    continue;
                }
                // a field of the app's own, named: nameof(Context.CaseId), or "CaseId"
                var name = said switch
                {
                    InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.Text: "nameof" } } call => LastName(call.ArgumentList.Arguments[0].Expression.ToString()),
                    LiteralExpressionSyntax literal => literal.Token.ValueText,
                    _ => null,
                };
                if (name is null) { Fail(a, $"{set}.{c.Identifier.Text}: DependsOn says what it reads by a node's name ([Context.DependsOn(N.Panel)]), a type argument ([Context.DependsOn<NodeId>]) or a field of Context ([Context.DependsOn(nameof(Context.CaseId))])."); continue; }
                if (!declaredFields.TryGetValue(name, out var declared)) { Fail(a, $"{set}.{c.Identifier.Text}: {name} is no field of Context: declare it in the app's part of Context (public string {name} {{ get; init; }})."); continue; }
                Declare((name, Snake(name), declared, null, declared == "NodeId"), a);
                continue;
            }
            bool node = type == "NodeId";
            // The type's own name: without its namespace, its type arguments, ? or [], capitalised (string: String).
            var named = LastName(type.Split('<', '[', '?')[0]);
            named = char.ToUpperInvariant(named[0]) + named[1..];
            var stem = named.EndsWith("Key") && named.Length > 3 ? named[..^3] : named.EndsWith("Id") && named.Length > 2 ? named[..^2] : named;
            var field = stem + suffix;
            Declare((field, Snake(field), node ? "global::Bibui.Commands.NodeId" : type, null, node), a);
        }
        dependsOn[c] = fields;
    }

if (failed) return 1;

//- the file
var code = new StringBuilder();
code.AppendLine("""
    // <auto-generated/> by cmdgen (Bibui.Commands), from the [CommandSet]s. Do not edit.
    #nullable enable
    using System.Text.Json.Serialization;
    using Bibui.Commands;
    """);
// The context's type, as the generated code names it: in the first set's namespace.
string ctxType = sets.Count == 0 ? "" : $"global::{(sets[0].Namespace is { } cns ? cns + "." : "")}Context";
foreach (var (set, ns, commands) in sets)
{
    string model = $"global::Bibui.Commands.Model<{ctxType}>", pushes = $"global::Bibui.Commands.Pushes<{ctxType}>";
    code.AppendLine();
    if (ns is not null) code.AppendLine($"namespace {ns}\n{{");

    // The wire names, on a partial of the set: System.Text.Json makes each command's metadata from
    // there. The set is a library Cmd: the model, its log and the wire take the app's and the library's
    // alike (Bibui.Commands.CmdJson names both).
    foreach (var c in commands)
        code.AppendLine($"[JsonDerivedType(typeof({set}.{c.Identifier.Text}), \"{WireName(c.Identifier.Text)}\")]");
    code.AppendLine($"public abstract partial record {set} : global::Bibui.Commands.Cmd;");
    code.AppendLine();

    // The push methods, one per command, on a struct a model of this set hands out as `Cmds`.
    code.AppendLine($$"""
        /// <summary>
        /// The commands of <see cref="{{set}}"/>, as methods that push them onto a model:
        /// <c>model.Cmds.CounterSet(42)</c>. A push only queues the command: it runs when the
        /// model runs its commands.
        /// </summary>
        public readonly struct {{set}}Queue({{pushes}} push)
        {
        """);
    foreach (var c in commands)
    {
        var name = c.Identifier.Text;
        var parameters = c.ParameterList?.Parameters ?? default;
        var declared = string.Join(", ", parameters.Select(p => $"{p.Type} {Argument(p)}{(p.Default is null ? "" : " " + p.Default)}"));
        var passed = string.Join(", ", parameters.Select(Argument));
        code.AppendLine($"    /// <summary>Queues <c>{WireName(name)}</c>.</summary>");
        code.AppendLine($"    public void {MethodName(name)}({declared}) => push.Push(new {set}.{name}({passed}));");
    }
    code.AppendLine($$"""
        }

        public static class {{set}}QueueExtensions
        {
            extension({{model}} model)
            {
                /// <summary>This model's commands, as methods that push them.</summary>
                public {{set}}Queue Cmds => new(new {{pushes}}(model));
            }

            extension({{pushes}} push)
            {
                /// <summary>The commands, as methods that push them where these pushes go: an apply's follow-ups.</summary>
                public {{set}}Queue Cmds => new(push);
            }
        }

        /// <summary>
        /// The commands of <see cref="{{set}}"/> as a table: each one's wire name, label,
        /// description, contracts and arguments, as their attributes say. Looked up by
        /// command, wire name, type or label; nothing is reflected.
        /// </summary>
        public static class {{set}}Ops
        {
            public static readonly OpInfo[] All =
            [
        """);
    foreach (var c in commands)
    {
        var name = c.Identifier.Text;
        var label = Text(Attribute(c.AttributeLists, "Label")) ?? Quote(Label(name));
        var description = Text(Attribute(c.AttributeLists, "Description")) ?? "\"\"";
        var flags = string.Join(" | ", new[] { ("ReadsOnly", "OpFlags.ReadOnly") }
            .Where(f => Attribute(c.AttributeLists, f.Item1) is not null).Select(f => f.Item2).DefaultIfEmpty("OpFlags.None"));
        var argInfos = string.Join(", ", (c.ParameterList?.Parameters ?? default).Select(p =>
            $"new(\"{p.Identifier.Text}\", \"{p.Type}\", {Text(Attribute(p.AttributeLists, "Description")) ?? "\"\""})"));
        var shortText = Text(Attribute(c.AttributeLists, "Short"));
        var icon = Text(Attribute(c.AttributeLists, "Icon"));
        // What it reads from the context, by its fields' wire names; and the command itself when it takes no
        // arguments: what a row pushes.
        var reads = dependsOn[c].Select(f => $"new(\"{f.Wire}\", \"{f.Type}\", \"\", {f.Kind ?? "null"})");
        var builders = new List<string>();
        if (dependsOn[c].Count > 0) builders.Add($"Context = [{string.Join(", ", reads)}]");
        if ((c.ParameterList?.Parameters.Count ?? 0) == 0) builders.Add($"Cmd = new {set}.{name}()");
        var init = builders.Count == 0 ? "" : $" {{ {string.Join(", ", builders)} }}";
        code.AppendLine($"        new(\"{WireName(name)}\", {label}, {description}, OpKind.Command, {flags}, typeof({set}.{name}), [{argInfos}]{(shortText is null ? "" : $", Short: {shortText}")}{(icon is null ? "" : $", Icon: {icon}")}){init},");
    }
    code.AppendLine($$"""
            ];

            /// <summary>The command's entry: a type switch, no lookup.</summary>
            public static OpInfo Of({{set}} cmd) => cmd switch
            {
        """);
    for (int i = 0; i < commands.Count; i++)
        code.AppendLine($"        {set}.{commands[i].Identifier.Text} => All[{i}],");
    code.AppendLine($$"""
                _ => throw new System.ArgumentException($"Not a command cmdgen saw: {cmd}"),
            };

            /// <summary>The entry with this wire name (<c>panel.close</c>), or null.</summary>
            public static OpInfo? ByWire(string wire) => wire switch
            {
        """);
    for (int i = 0; i < commands.Count; i++)
        code.AppendLine($"        \"{WireName(commands[i].Identifier.Text)}\" => All[{i}],");
    code.AppendLine($$"""
                _ => null,
            };

            /// <summary>The entry of the command type <paramref name="type"/>, or null.</summary>
            public static OpInfo? ByType(System.Type type)
            {
                foreach (var op in All) if (op.Type == type) return op;
                return null;
            }

            /// <summary>The entry with this label, or null.</summary>
            public static OpInfo? ByLabel(string label)
            {
                foreach (var op in All) if (op.Label == label) return op;
                return null;
            }
        """);
    code.AppendLine("}");
    if (ns is not null) code.AppendLine("}");
}


// The context: one struct for the app, beside its first set. Its fields are what the commands declare
// they read, and View; DependsOn is nested in it, so a command says [Context.DependsOn(N.Panel)]. Its
// functions are switches over the fields by their wire names: the library knows a field only by name.
const string Ti = "global::System.Text.Json.Serialization.Metadata.JsonTypeInfo";
if (sets.Count > 0)
{
    code.AppendLine();
    if (sets[0].Namespace is { } ctxNs) code.AppendLine($"namespace {ctxNs}\n{{");
    code.AppendLine("""
        /// <summary>
        /// The environment a command runs in: what a command reads, of each type and role (its
        /// [Context.DependsOn]: a node, a case's key), and the view. Code says where it is in a scope of the model
        /// (<c>model.ContextScope(model.GetCtx() with { Panel = p })</c>) and a command is queued with the top;
        /// its apply is given it. A field nobody set is none.
        /// </summary>
        public readonly partial record struct Context
        {
            /// <summary>The node the view being drawn is for: whose view state its lens keeps. Set by the app before it draws a lens; no command reads it.</summary>
            public global::Bibui.Commands.NodeId View { get; init; }
        """);
    foreach (var f in contextFields)
        if (!declaredFields.ContainsKey(f.Field))   // the app's own are declared in its part
            code.AppendLine($"    public {f.Type} {f.Field} {{ get; init; }}");
    code.AppendLine("""

            /// <summary>What a command reads from the context: a <typeparamref name="T"/> in <paramref name="role"/>, its field named by the type (NodeId: Node; CaseKey: Case, CaseFrom).</summary>
            [global::System.AttributeUsage(global::System.AttributeTargets.Class, AllowMultiple = true)]
            public sealed class DependsOnAttribute<T>(global::Bibui.Commands.Role role = global::Bibui.Commands.Role.This) : global::System.Attribute
            {
                public global::Bibui.Commands.Role Role { get; } = role;
            }

            /// <summary>
            /// What a command reads from the context: a node of a name, in <paramref name="role"/> (N.Panel: Panel; N.Panel,
            /// Role.From: PanelFrom), checked to have that name where it comes in; or a field the app declares in its own
            /// part of Context, by name (nameof(Context.CaseId)). On the wire, panel_from, case_id.
            /// </summary>
            [global::System.AttributeUsage(global::System.AttributeTargets.Class, AllowMultiple = true)]
            public sealed class DependsOnAttribute(string field, global::Bibui.Commands.Role role = global::Bibui.Commands.Role.This) : global::System.Attribute
            {
                public string Field { get; } = field;
                public global::Bibui.Commands.Role Role { get; } = role;
            }

            /// <summary>Its functions, for library code that knows a field only by its wire name: the model's, a test port's.</summary>
            public static readonly global::Bibui.Commands.ContextOps<Context> Ops = new() { Lacks = LacksOf, Read = ReadFrom, Write = WriteTo, Fill = FillOf };

            static bool LacksOf(in Context c, string field) => field switch
            {
        """);
    foreach (var f in contextFields)
        code.AppendLine(f.Node ? $"        \"{f.Wire}\" => c.{f.Field}.IsNone,"
                               : $"        \"{f.Wire}\" => global::System.Collections.Generic.EqualityComparer<{f.Type}>.Default.Equals(c.{f.Field}, default!),");
    code.AppendLine("""
                _ => false,
            };

            static string? ReadFrom(global::Bibui.Commands.OpInfo op, global::System.Text.Json.JsonElement request, global::Bibui.Commands.ModelStore tree, ref Context c)
            {
                foreach (var f in op.Context)
                {
                    if (!request.TryGetProperty(f.Name, out var v)) continue;   // left out: none
                    switch (f.Name)
                    {
        """);
    foreach (var f in contextFields)
    {
        code.AppendLine($"                case \"{f.Wire}\":");
        if (f.Node)
        {
            var value = f.Kind is null ? "global::Bibui.Commands.Nodes.Holds(tree, id) ? id : default"
                : $"global::Bibui.Commands.Nodes.FromId(tree, id)?.Name == {f.Kind} ? id : default";
            var what = f.Kind is null ? "no node" : $"no {f.Kind.Trim('"').Replace('_', ' ')}";
            code.AppendLine($"                {{");
            code.AppendLine($"                    if (!NodeIn(v, out var id)) return $\"{f.Wire}: a node is named by its id, a string like \\\"#4\\\".\";");
            code.AppendLine($"                    c = c with {{ {f.Field} = {value} }};");
            code.AppendLine($"                    if (c.{f.Field}.IsNone) return $\"{f.Wire}: {{id}} names {what}.\";");
            code.AppendLine($"                    break;");
            code.AppendLine($"                }}");
        }
        else
        {
            code.AppendLine($"                    try {{ c = c with {{ {f.Field} = global::System.Text.Json.JsonSerializer.Deserialize(v, ({Ti}<{f.Type}>)ContextFieldsJson.Default.GetTypeInfo(typeof({f.Type}))!)! }}; }}");
            code.AppendLine($"                    catch (global::System.Text.Json.JsonException e) {{ return $\"{f.Wire}: {{e.Message}}\"; }}");
            code.AppendLine($"                    break;");
        }
    }
    code.AppendLine("""
                        default: break;
                    }
                }
                return null;
            }

            static void WriteTo(global::System.Text.Json.Utf8JsonWriter json, global::Bibui.Commands.OpInfo op, in Context c)
            {
                foreach (var f in op.Context)
                    switch (f.Name)
                    {
        """);
    foreach (var f in contextFields)
        code.AppendLine(f.Node
            ? $"                case \"{f.Wire}\": if (!c.{f.Field}.IsNone) json.WriteString(\"{f.Wire}\", c.{f.Field}.ToString()); break;"
            : $"                case \"{f.Wire}\": if (!global::System.Collections.Generic.EqualityComparer<{f.Type}>.Default.Equals(c.{f.Field}, default!)) {{ json.WritePropertyName(\"{f.Wire}\"); global::System.Text.Json.JsonSerializer.Serialize(json, c.{f.Field}, ({Ti}<{f.Type}>)ContextFieldsJson.Default.GetTypeInfo(typeof({f.Type}))!); }} break;");
    code.AppendLine("""
                        default: break;
                    }
            }

            // A node's handle on the wire: "#7".
            static bool NodeIn(global::System.Text.Json.JsonElement v, out global::Bibui.Commands.NodeId id)
            {
                id = default;
                return v.ValueKind == global::System.Text.Json.JsonValueKind.String && global::Bibui.Commands.NodeId.TryParse(v.GetString(), out id);
            }
        }
        """);
    // Fill: a value field set from a value of its type, read as a person or an agent gives one (a query); a node, or a
    // type cmdgen does not know (a layer's key), has no case: never filled here.
    code.AppendLine("""
        public readonly partial record struct Context
        {
            static bool FillOf(ref Context c, string field, in global::Bibui.Commands.Value v)
            {
                switch (field)
                {
        """);
    const string Ek = "global::Bibui.Commands.EvalKind";
    foreach (var f in contextFields)
    {
        if (f.Node) continue;
        var t = f.Type.TrimEnd('?');
        string? enumFull = Enums.Plain.TryGetValue(LastName(t), out var pf) ? pf : null;
        string? set = t switch
        {
            "string" => $"if (v.Kind != {Ek}.Text) return false; c = c with {{ {f.Field} = v.AsText }}; return true;",
            "int" or "long" or "short" or "byte" or "uint" or "ulong" or "ushort" or "sbyte"
                => $"if (v.Kind != {Ek}.Int) return false; c = c with {{ {f.Field} = ({t})v.AsInt }}; return true;",
            "double" or "float"
                => $"if (v.Kind is not ({Ek}.Real or {Ek}.Int)) return false; c = c with {{ {f.Field} = ({t})(v.Kind == {Ek}.Int ? v.AsInt : v.AsReal) }}; return true;",
            "bool" => $"if (v.Kind != {Ek}.Bool) return false; c = c with {{ {f.Field} = v.AsBool }}; return true;",
            _ when enumFull is not null
                => $"{{ if (v.Kind == {Ek}.Int) {{ c = c with {{ {f.Field} = ({enumFull})v.AsInt }}; return true; }} if (v.Kind == {Ek}.Text && global::System.Enum.TryParse<{enumFull}>(v.AsText, out var named)) {{ c = c with {{ {f.Field} = named }}; return true; }} return false; }}",
            _ => null,
        };
        if (set is not null) code.AppendLine($"                case \"{f.Wire}\": {set}");
    }
    code.AppendLine("""
                    default: return false;
                }
            }
        }
        """);
    // Any field that is no node is its own JSON: its types' metadata, generated at compile time, so a
    // context is read and written with nothing reflected.
    var valueTypes = contextFields.Where(f => !f.Node).Select(f => f.Type).Distinct().ToList();
    if (valueTypes.Count > 0)
    {
        code.AppendLine("[global::System.Text.Json.Serialization.JsonSourceGenerationOptions(IncludeFields = true)]");
        foreach (var t in valueTypes) code.AppendLine($"[global::System.Text.Json.Serialization.JsonSerializable(typeof({t}))]");
        code.AppendLine("internal sealed partial class ContextFieldsJson : global::System.Text.Json.Serialization.JsonSerializerContext;");
    }
    if (sets[0].Namespace is not null) code.AppendLine("}");
}


var text = code.ToString();
if (!File.Exists(output) || File.ReadAllText(output) != text)
{
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
    File.WriteAllText(output, text);
}
return 0;

// A type's name without its qualifier and nullability: Tests.Queue.Job? is Job.
static string LastName(string type) => type.TrimEnd('?') is var t ? t[(t.LastIndexOf('.') + 1)..] : type;

static string? NamespaceOf(SyntaxNode node) =>
    node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString();

// The attribute [<name>] or [<name>Attribute] among these lists, by its simple or qualified name, or null.
static AttributeSyntax? Attribute(SyntaxList<AttributeListSyntax> lists, string name) =>
    lists.SelectMany(l => l.Attributes).FirstOrDefault(a => IsNamed(a, name));

static bool IsNamed(AttributeSyntax a, string name) =>
    (a.Name.ToString() is var full && full.IndexOf('<') is var lt and >= 0 ? full[..lt] : full) is var n
    && (n == name || n == name + "Attribute" || n.EndsWith("." + name) || n.EndsWith("." + name + "Attribute"));

// An attribute's first argument as written (a string literal, a constant), to copy into the table; or null.
static string? Text(AttributeSyntax? attribute) => attribute?.ArgumentList?.Arguments.FirstOrDefault()?.Expression.ToString();

static string Where(SyntaxNode node)
{
    var line = node.GetLocation().GetLineSpan();
    return $"{line.Path}({line.StartLinePosition.Line + 1})";
}

// Counter_IncrementBy is "counter.increment_by": a part per underscore, each in snake case.
static string WireName(string type) => string.Join('.', type.Split('_').Select(Snake));

static string Snake(string part)
{
    var s = new StringBuilder();
    for (int i = 0; i < part.Length; i++)
    {
        if (char.IsUpper(part[i]) && i > 0) s.Append('_');
        s.Append(char.ToLowerInvariant(part[i]));
    }
    return s.ToString();
}

// Counter_IncrementBy is CounterIncrementBy.
static string MethodName(string type) => type.Replace("_", "");

// A label when there is no [Label]: Counter_IncrementBy is "Counter increment by"; PlayerTime "Player time".
static string Label(string type)
{
    var words = WireName(type).Replace('.', ' ').Replace('_', ' ');
    return char.ToUpperInvariant(words[0]) + words[1..];
}

static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

// A positional parameter as a method's argument: Value is value, and a keyword is escaped.
static string Argument(ParameterSyntax p)
{
    var name = p.Identifier.Text;
    name = char.ToLowerInvariant(name[0]) + name[1..];
    return SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
}

// The enums declared here, by name: their full names, what a context field of one is filled with.
static class Enums
{
    public static readonly Dictionary<string, string> Plain = new();
}

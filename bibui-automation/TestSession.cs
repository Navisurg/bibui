// A TestPort with what an app does with it every frame, over bibui's public API, and the app's model
// read by a client: its tree as text (Bibui.Commands' ModelText), its log as command lines and its names as text (CmdText).

using System.Buffers;
using System.Text;
using System.Text.Json;
using Bibui.Commands;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;

namespace Bibui.Automation;

/// <summary>
/// A <see cref="TestPort"/> with what an app does with it every frame, done for it: a
/// client's events into the frame's events, screenshots read from the frame and written,
/// the app's commands read with its JSON, the agent's cursor folded from the events and
/// drawn on request. Left to the app is what only it knows: where its commands go and when it
/// has settled. What a client reads of the app is its model, not its runtime.
///
/// A command comes as a line, its name and its arguments (<c>panel.open(cases.keys)</c>), read by its
/// entry in the app's table (CmdText); never with a context: it runs in the one the app sets from its
/// tree (Commands.SetContext).
///
/// <code>
/// using var test = TestSession.Open(runtime,
///     new TestPortOptions { Name = "counter", Ops = AppCmdOps.All }, screenshots: app.ReadPixels, commands: ui);
/// while (app.WaitForFrame())
/// {
///     while (test.TryPull(app.Events, out var cmd)) ui.Push(cmd);   // begin
///     ...                                                           // the build
///     test.DrawAgent();                                              // optional, last in the build
///     runtime.EndBuild();
///     app.Draw();
///     test.End(settled: !ui.HasPending);                            // end: between Draw and Present
///     app.Present();
/// }
/// </code>
/// </summary>
public sealed class TestSession<TCtx> : IDisposable where TCtx : struct
{
    /// <summary>The port the session drives.</summary>
    public readonly TestPort Port;

    /// <summary>
    /// The agent driving the app, folded from the events it sends; drawn by <see cref="DrawAgent"/>.
    /// <see cref="TryPull"/> sets it connected while a client is: an app that wants it shown
    /// otherwise sets <c>Agent.Connected</c> after pulling.
    /// </summary>
    public AgentCursor Agent;

    private readonly BibuiRuntime _runtime;
    private readonly Func<RasterPixels, bool>? _screenshots;   // reads the frame drawn (app.ReadPixels); none, and they are refused
    private readonly bool _waitForAnimations;      // answers wait until nothing on screen is still moving
    private bool _agentSettled = true;             // this frame's: false while the cursor is still showing a step
    private string? _shotPath;                     // a screenshot asked for this frame: read in End
    private RectF? _shotRegion;
    private byte[] _shot = [];                     // what it is read into, pinned; kept while the frame's size holds
    private RasterPixels _shotPixels;
    private readonly Commands<TCtx>? _commands;    // model.get and model.log read it; a command's answer says the generation it made
    private readonly ArrayBufferWriter<byte> _answer = new(4096);   // a model.* answer is written here, then handed to the port
    private readonly Utf8JsonWriter _answerJson;
    private long _cmdFrom = -1;                    // the model's generation when the command or events in hand were pulled; -1 with none
    private readonly IReadOnlyList<OpInfo> _ops;    // the app's commands and the library's: what a line is read by
    private readonly StringBuilder _outline = new(4096);           // model.get's, model.log's and model.schema's text, written here
    private readonly Func<string>? _text;          // model.text answers it: the app drawn as text, through its lenses

    internal TestSession(BibuiRuntime runtime, TestPort port,
        Func<RasterPixels, bool>? screenshots, AgentCursor? agent, bool waitForAnimations, Commands<TCtx>? commands,
        IReadOnlyList<OpInfo> ops, Func<string>? text)
    {
        (_runtime, Port, _screenshots, _waitForAnimations, _commands) = (runtime, port, screenshots, waitForAnimations, commands);
        (_ops, _text) = (ops, text);
        _answerJson = new Utf8JsonWriter(_answer);
        Agent = agent ?? AgentCursor.Start("Agent", UiColor.Hex("#3B82F6"));
    }

    public void Dispose() => Port.Dispose();

    /// <summary>
    /// The top of the frame: the client's request, if one is published. Events go into
    /// <paramref name="events"/> and fold into <see cref="Agent"/>, a screenshot waits for <see cref="End"/>;
    /// true with one of the app's own commands, read from its line, to push where its commands go. A line that
    /// does not read is refused with the reason.
    /// </summary>
    public bool TryPull(List<WindowEvent> events, out Cmd cmd)
    {
        Agent.Connected = Port.HasClient;
        while (Port.TryPullCmd(out var request))
            switch (request.Kind)
            {
                case TestCmdKind.Events:
                    events.AddRange(request.Events);
                    _cmdFrom = _commands?.Model.Gen ?? -1;   // a click or a key may run a command: its answer says what changed
                    Agent = AgentCursor.FromWindowEvents(Agent, request.Events);
                    break;

                case TestCmdKind.Screenshot:
                    // Read from this frame once it is drawn, in End.
                    if (_screenshots is null) Port.RefuseCmd("This app takes no screenshots.");
                    else (_shotPath, _shotRegion) = (request.Path, request.Region);
                    break;

                case TestCmdKind.App:
                    if (request.Line.TrimStart(" \t"u8) is [(byte)'{', ..])
                    {
                        if (_commands is null || !AnswerModel(_commands, request.Line)) Port.RefuseCmd("Not a request: a command is a line, its name and its arguments, panel.open(cases.keys).");
                        break;
                    }
                    var line = Encoding.UTF8.GetString(request.Line);
                    if (CmdText.FromLine(line, _ops, out var why) is not { } read) { Port.RefuseCmd(why); break; }
                    cmd = read;
                    _cmdFrom = _commands?.Model.Gen ?? -1;
                    return true;
            }
        cmd = default!;
        return false;
    }

    // model.get, model.log, model.schema and model.text, answered here rather than handed to the app as commands:
    // they read the model and change nothing; each answers text. False for any other request.
    private bool AnswerModel(Commands<TCtx> commands, ReadOnlySpan<byte> request)
    {
        var reader = new Utf8JsonReader(request);
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        string? verb = root.TryGetProperty("$cmd", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        if (verb is not ("model.get" or "model.log" or "model.schema" or "model.text")) return false;

        _answer.ResetWrittenCount();
        _answerJson.Reset(_answer);
        string? error = null;
        if (verb == "model.get")
        {
            // The tree as text, from a path (a subtree's name, a node's id, then children's names or ids; none: every
            // subtree under the root),
            // as deep as asked, each name described if asked.
            string path = root.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()! : "";
            int depth = root.TryGetProperty("depth", out var d) && d.TryGetInt32(out var n) ? n : int.MaxValue;
            bool describe = root.TryGetProperty("describe", out var e) && e.ValueKind == JsonValueKind.True;
            var how = new ModelText.Outline(Depth: depth, Describe: describe);
            _outline.Clear();
            if (path.Length == 0)
                for (var subtree = commands.Model.Root.First; subtree is not null; subtree = subtree.Next) ModelText.Write(_outline, commands.Model, subtree, how);
            else if (ModelText.NodeFromPath(commands.Model, path) is { } node) ModelText.Write(_outline, commands.Model, node, how);
            else
            {
                var names = new StringBuilder();
                for (var subtree = commands.Model.Root.First; subtree is not null; subtree = subtree.Next)
                    names.Append(names.Length > 0 ? ", " : "").Append(subtree.Value is Expr.Name { Id: var name } ? name : "");
                error = $"No node at '{path}': a path is a subtree under the root ({names}) or a node's id (#50), then children's names or ids.";
            }
            if (error is null)
            {
                _answerJson.WriteStartObject();
                _answerJson.WriteNumber("gen", commands.Model.Gen);
                _answerJson.WriteString("text", _outline.ToString());
                _answerJson.WriteEndObject();
            }
        }
        else if (verb == "model.log")
        {
            // A line per command, as it was sent and can be sent again: gen 41: player.seek(338).
            long since = root.TryGetProperty("since", out var g) && g.TryGetInt64(out var n) ? n : 0;
            _outline.Clear();
            CmdText.Log(_outline, commands, _ops, since);
            _answerJson.WriteStartObject();
            _answerJson.WriteNumber("gen", commands.Model.Gen);
            _answerJson.WriteString("text", _outline.ToString());
            _answerJson.WriteEndObject();
        }
        else if (verb == "model.text")
        {
            if (_text is null) error = "This app draws no text.";
            else
            {
                _answerJson.WriteStartObject();
                _answerJson.WriteString("text", _text());
                _answerJson.WriteEndObject();
            }
        }
        else
        {
            _outline.Clear();
            CmdText.Schema(_outline, commands.Model);
            _answerJson.WriteStartObject();
            _answerJson.WriteString("text", _outline.ToString());
            _answerJson.WriteEndObject();
        }
        _answerJson.Flush();
        if (error is not null) Port.RefuseCmd(error);
        else Port.ResultCmd(_answer.WrittenSpan);
        return true;
    }

    /// <summary>
    /// The agent's cursor, under the parent in scope: call it last in the build, at the
    /// root, so it is drawn over everything. With <paramref name="pace"/>, the answer waits
    /// until the cursor has shown each step, so a person watching can follow; without, it
    /// is drawn but holds nothing. <paramref name="size"/> scales the pointer.
    /// </summary>
    public void DrawAgent(float size = 1f, bool pace = true)
    {
        bool shown = AgentCursorUi.Build(_runtime, Agent, size);
        if (pace) _agentSettled = shown;
    }

    /// <summary>
    /// The end of the frame, between <c>app.Draw</c> and <c>app.Present</c>: a screenshot
    /// asked for is read from the frame drawn and written. The request is answered once
    /// <paramref name="settled"/> (nothing the app has pending) and the agent's cursor has
    /// shown it, and, if the session waits for them, the animations have ended.
    /// </summary>
    public void End(bool settled)
    {
        if (_shotPath is { } path)
        {
            var (w, h) = (_runtime.Window.Width, _runtime.Window.Height);
            if (_shotPixels.Width != w || _shotPixels.Height != h)
            {
                _shot = GC.AllocateArray<byte>(Math.Max(1, w * h * 4), pinned: true);
                _shotPixels = new RasterPixels(System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(_shot, 0), w, h, w * 4);
            }
            try
            {
                if (_screenshots!(_shotPixels)) File.WriteAllBytes(path, FramePixels.Png(_shot, w, h, _runtime.ScaleFactor, _shotRegion));
                else Port.RefuseCmd("The window changed size as the screenshot was taken: ask again.");
            }
            catch (IOException e) { Port.RefuseCmd($"The screenshot was not written: {e.Message}"); }
            catch (UnauthorizedAccessException e) { Port.RefuseCmd($"The screenshot was not written: {e.Message}"); }
            _shotPath = null;
        }

        bool still = !_waitForAnimations || !_runtime.IsAnimating;
        bool answering = settled && _agentSettled && still;
        if (answering && _cmdFrom >= 0 && _commands is not null)
        {
            // What the command (or the input) did: the generation it was pulled at and the one the model is at now
            // (equal: nothing changed; what did, a client reads, model.get since from), what the commands
            // answered (an eval's value), joined in the order they ran, and why any did nothing (error); then the
            // outputs and refusals are this answer's, and go.
            _answer.ResetWrittenCount();
            _answerJson.Reset(_answer);
            _answerJson.WriteStartObject();
            _answerJson.WriteNumber("from", _cmdFrom);
            _answerJson.WriteNumber("gen", _commands.Model.Gen);
            if (_commands.Outputs.Count > 0) _answerJson.WriteString("output", string.Concat(_commands.Outputs));
            if (_commands.Refusals.Count > 0) _answerJson.WriteString("error", string.Join("; ", _commands.Refusals));   // why a command did nothing
            _answerJson.WriteEndObject();
            _answerJson.Flush();
            Port.ResultCmd(_answer.WrittenSpan);
            _commands.Outputs.Clear();
            _commands.Refusals.Clear();
            _cmdFrom = -1;
        }
        Port.AnswerCmds(answering);
        _agentSettled = true;
    }
}

/// <summary>Opens a <see cref="TestSession{TCtx}"/>: its context's type is the model's.</summary>
public static class TestSession
{
    /// <summary>
    /// Opens a port with <paramref name="options"/>, whose <c>Ops</c> is the app's commands' table: a
    /// command line is read by it, and <c>test.ops</c> lists it.
    /// <paramref name="screenshots"/> reads the frame the window drew (<c>app.ReadPixels</c>), so a
    /// screenshot is what the window shows, textures too; without it they are refused. <paramref name="agent"/> names and colours the agent's cursor. With
    /// <paramref name="waitForAnimations"/>, an answer also waits until nothing on screen
    /// is moving (<c>runtime.IsAnimating</c>), so a screenshot taken next is of the
    /// layout settled, not of it mid-glide: for scripts that compare screenshots. With
    /// <paramref name="model"/>, a client reads its tree with <c>model.get</c> (an outline, as text), its log with
    /// <c>model.log</c> (a command line each) and its names with <c>model.schema</c>, and each of the app's commands, and each frame of input,
    /// answers the generation it was pulled at and the one it left (<c>{"from":40,"gen":42}</c>). With
    /// <paramref name="text"/>, <c>model.text</c> answers the app drawn as text (the app's drawing as text).
    /// </summary>
    public static TestSession<TCtx> Open<TCtx>(BibuiRuntime runtime, TestPortOptions options,
        Func<RasterPixels, bool>? screenshots = null, AgentCursor? agent = null, bool waitForAnimations = false,
        Commands<TCtx>? commands = null, Func<string>? text = null) where TCtx : struct
    {
        ArgumentNullException.ThrowIfNull(options);
        return new(runtime, TestPort.Open(runtime, options), screenshots, agent, waitForAnimations, commands,
            [.. options.Ops ?? [], .. BuiltinCmd.Ops], text);
    }
}

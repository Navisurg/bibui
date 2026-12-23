using System.ComponentModel;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using Bibui.Core;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Models;

namespace Bibui.Agent;

/// <summary>
/// The commands an agent drives a running app with, every argument a string. All of them
/// [ReadsOnly] as the model sees them: none changes the model, so none is logged; what a click
/// sets off is logged as the commands it pushes.
/// </summary>
[CommandSet]
public abstract partial record AgentCmd
{
    [ReadsOnly, Description("The model's tree as text: every subtree under the root, a node a line, each with its id (#16); a named value on one line with its atom.")]
    public sealed record Model_Get : AgentCmd;

    [ReadsOnly, Description("Every command the model listens to: its line, its name and its arguments in order ([one] may be left out), and what it does.")]
    public sealed record Model_Ops : AgentCmd;

    [ReadsOnly, Description("Clicks a node of the UI at its centre, once it holds still and is scrolled into view: a move, a press and a release, a frame each.")]
    public sealed record Ui_Click(
        [Description("The node's UI id, as ui.tree writes it.")] string Id,
        [Description("left, right or middle; left when left out.")] string Button = "") : AgentCmd;

    [ReadsOnly, Description("Clicks at x y, in logical pixels from the window's top-left: for what has no UI id. A move, a press and a release, a frame each.")]
    public sealed record Ui_ClickAt(
        string X,
        string Y,
        [Description("left, right or middle; left when left out.")] string Button = "") : AgentCmd;

    [ReadsOnly, Description("Drags from a node's centre to x y (three arguments), or from x y to x y (four): a press, moves a few pixels apart, a release, a frame each.")]
    public sealed record Ui_Drag(
        [Description("The node's UI id, or x to drag from.")] string IdOrX,
        [Description("x to drag to, or y to drag from.")] string XOrY,
        [Description("y to drag to, or x to drag to.")] string YOrToX,
        [Description("y to drag to, when dragging from a point.")] string ToY = "") : AgentCmd;

    [ReadsOnly, Description("Types text into what has the keyboard, a character a frame.")]
    public sealed record Ui_Type(string Text) : AgentCmd;

    [ReadsOnly, Description("Presses and releases a key (Enter, Tab, Left, A, ...), a frame each.")]
    public sealed record Ui_Key(
        string Key,
        [Description("Held while it is pressed: ctrl, shift, alt, super, joined by +.")] string Modifiers = "",
        [Description("How many times; once when left out.")] string Repeat = "") : AgentCmd;

    [ReadsOnly, Description("Wheel steps over a node, where it is: a negative one shows what is below.")]
    public sealed record Ui_Scroll(string Id, string Steps) : AgentCmd;

    [ReadsOnly, Description("Moves the pointer onto a node's centre, once it holds still and is in view, without a press.")]
    public sealed record Ui_Hover(string Id) : AgentCmd;

    [ReadsOnly, Description("Moves the pointer to x y, in logical pixels from the window's top-left.")]
    public sealed record Ui_Move(string X, string Y) : AgentCmd;

    [ReadsOnly, Description("The UI tree the last frame laid out, as an outline: a node a line, its kind, #id, [x,y wxh], claims and text.")]
    public sealed record Ui_Tree(
        [Description("The node to start at; the root when left out.")] string Id = "",
        [Description("How many levels under it; all when left out.")] string Depth = "") : AgentCmd;
}

/// <summary>The apply for <see cref="AgentCmd"/>: what a model listens to them with.</summary>
public static class Agent
{
    /// <summary>
    /// The apply for <see cref="AgentCmd"/>, over <paramref name="runtime"/>'s last frame: a ui.* finds its node in
    /// the tree that frame laid out, by its UI id, and puts its window events into <paramref name="events"/>, the
    /// list the window fills and the next <c>runtime.BeginBuild</c> takes (<c>app.Window.Events</c>, the same list
    /// every frame). One gesture at a time, a step a frame: each run puts one event in and calls Again, and the run
    /// after the last step ends it, after the commands that step set off, so a line's answer says what it did. A
    /// second gesture waits for the first. <paramref name="cursor"/>, when given, is the agent's pointer, moved by
    /// every event it puts in, for the app to draw (<c>AgentCursorUi.Build</c>).
    /// <code>model.Listen(AgentCmdOps.All, Agent.ApplyFor&lt;Context&gt;(runtime, app.Window.Events));</code>
    /// </summary>
    public static Apply<TCtx> ApplyFor<TCtx>(BibuiRuntime runtime, List<WindowEvent> events, StrongBox<AgentCursor>? cursor = null)
        where TCtx : struct
    {
        // The gesture in flight: the command, its steps (made once it knows where), the next step, and while it
        // waits for its node to hold still and come into view, where the node was and how long it has waited.
        Cmd? inFlight = null;
        var steps = new List<WindowEvent>(64);
        bool made = false;
        int at = 0, waited = 0, scrolled = 0;
        var last = new Vector4(float.NaN);

        return (Model<TCtx> model, Cmd cmd, in TCtx ctx, Pushes<TCtx> push) =>
        {
            //- the reads, answered at once
            switch (cmd)
            {
                case AgentCmd.Model_Get:
                    push.Output(Parse.StringFromModelNode(model.Tree.Root, ids: true));
                    return;

                case AgentCmd.Model_Ops:
                {
                    var text = new StringBuilder();
                    foreach (var (wire, listener) in model.Listening)
                    {
                        text.Append(wire);
                        foreach (var arg in listener.Op.Args)
                            text.Append(arg.Type.EndsWith('?') ? $" [{arg.Name}]" : $" {arg.Name}");
                        text.Append('\n');
                        if (listener.Op.Description.Length > 0) text.Append("  ").Append(listener.Op.Description).Append('\n');
                    }
                    push.Output(text.ToString());
                    return;
                }

                case AgentCmd.Ui_Tree tree:
                {
                    var root = runtime.Root;
                    var from = tree.Id.Length == 0 ? root : NodeFromId(root, tree.Id);
                    int depth = int.MaxValue;
                    if (from is null) push.Refuse($"No node '{tree.Id}' in the tree.");
                    else if (tree.Depth.Length > 0 && !int.TryParse(tree.Depth, NumberStyles.None, CultureInfo.InvariantCulture, out depth)) push.Refuse("ui.tree's Depth is a number of levels.");
                    else
                    {
                        var text = new StringBuilder();
                        Outline(text, from, 0, depth);
                        push.Output(text.ToString());
                    }
                    return;
                }
            }

            //- the gestures: one at a time
            if (inFlight is not null && !ReferenceEquals(cmd, inFlight))
            {
                push.Again();
                return;
            }
            if (inFlight is null) (inFlight, made, at, waited, scrolled, last) = (cmd, false, 0, 0, 0, new Vector4(float.NaN));

            if (!made)
            {
                // Where: a node's centre once two frames in a row laid it out in one place (nothing is easing it), and
                // a node hidden by a box that clips it scrolled into view first, a wheel step a frame.
                string id = cmd switch
                {
                    AgentCmd.Ui_Click click => click.Id,
                    AgentCmd.Ui_Hover hover => hover.Id,
                    AgentCmd.Ui_Scroll scroll => scroll.Id,
                    AgentCmd.Ui_Drag drag when drag.ToY.Length == 0 => drag.IdOrX,
                    _ => "",
                };
                float x = 0, y = 0;
                if (id.Length > 0)
                {
                    var node = NodeFromId(runtime.Root, id);
                    if (node is null)
                    {
                        inFlight = null;
                        push.Refuse($"No node '{id}' in the tree.");
                        return;
                    }
                    var rect = new Vector4(node.Rect.X, node.Rect.Y, node.Extent.X, node.Extent.Y);
                    if (rect != last)
                    {
                        last = rect;
                        if (++waited > 300)
                        {
                            inFlight = null;
                            push.Refuse($"'{id}' did not hold still.");
                            return;
                        }
                        push.Again();
                        return;
                    }
                    (x, y) = (rect.X + rect.Z / 2, rect.Y + rect.W / 2);

                    // The innermost ancestor clipping it with its centre outside; then what scrolls: it, or the
                    // node's nearest ancestor that does. A wheel step moves a view 32 logical pixels.
                    UiNode? hiding = null;
                    for (var up = node.Parent; hiding is null && up is not null; up = up.Parent)
                        if (up is Box { } clip && (clip.Claims & InteractionKinds.Clip) != 0
                            && !(x >= clip.Rect.X && x < clip.Rect.X + clip.Extent.X && y >= clip.Rect.Y && y < clip.Rect.Y + clip.Extent.Y))
                            hiding = clip;
                    if (hiding is not null && cmd is not AgentCmd.Ui_Scroll)
                    {
                        const InteractionKinds Scrolls = InteractionKinds.ViewScrollX | InteractionKinds.ViewScrollY;
                        Box? scroller = hiding is Box { } h && (h.Claims & Scrolls) != 0 ? h : null;
                        for (var up = node.Parent; scroller is null && up is not null; up = up.Parent)
                            if (up is Box { } b && (b.Claims & Scrolls) != 0) scroller = b;
                        if (scroller is null || ++scrolled > 20)
                        {
                            inFlight = null;
                            push.Refuse(scroller is null ? $"'{id}' is out of view, and nothing scrolls it." : $"'{id}' did not come into view.");
                            return;
                        }
                        float hx = hiding.Rect.X + hiding.Extent.X / 2, hy = hiding.Rect.Y + hiding.Extent.Y / 2;
                        float dy = (scroller.Claims & InteractionKinds.ViewScrollY) != 0 ? (hy - y) / 32f : 0f;
                        float dx = (scroller.Claims & InteractionKinds.ViewScrollX) != 0 ? (x - hx) / 32f : 0f;
                        var wheel = WindowEvent.Wheel(scroller.Rect.X + scroller.Extent.X / 2, scroller.Rect.Y + scroller.Extent.Y / 2, dx, dy);
                        events.Add(wheel);
                        if (cursor is not null) cursor.Value = AgentCursor.FromWindowEvents(cursor.Value, new ReadOnlySpan<WindowEvent>(in wheel));
                        last = new Vector4(float.NaN);
                        push.Again();
                        return;
                    }
                }

                // What: the steps, a frame each.
                steps.Clear();
                string why = "";
                switch (cmd)
                {
                    case AgentCmd.Ui_Click click:
                    {
                        var button = click.Button switch { "" or "left" => MouseButton.Left, "right" => MouseButton.Right, "middle" => MouseButton.Middle, _ => MouseButton.Unknown };
                        if (button == MouseButton.Unknown) { why = "ui.click's Button is left, right or middle."; break; }
                        steps.Add(WindowEvent.Mouse(WindowEventKind.MouseMove, x, y, MouseButton.Unknown));
                        steps.Add(WindowEvent.Mouse(WindowEventKind.MouseDown, x, y, button));
                        steps.Add(WindowEvent.Mouse(WindowEventKind.MouseUp, x, y, button));
                        break;
                    }
                    case AgentCmd.Ui_ClickAt clickAt:
                    {
                        var button = clickAt.Button switch { "" or "left" => MouseButton.Left, "right" => MouseButton.Right, "middle" => MouseButton.Middle, _ => MouseButton.Unknown };
                        bool read = float.TryParse(clickAt.X, NumberStyles.Float, CultureInfo.InvariantCulture, out var cx)
                                    & float.TryParse(clickAt.Y, NumberStyles.Float, CultureInfo.InvariantCulture, out var cy);
                        if (!read) { why = "ui.click_at takes x and y, in logical pixels."; break; }
                        if (button == MouseButton.Unknown) { why = "ui.click_at's Button is left, right or middle."; break; }
                        steps.Add(WindowEvent.Mouse(WindowEventKind.MouseMove, cx, cy, MouseButton.Unknown));
                        steps.Add(WindowEvent.Mouse(WindowEventKind.MouseDown, cx, cy, button));
                        steps.Add(WindowEvent.Mouse(WindowEventKind.MouseUp, cx, cy, button));
                        break;
                    }
                    case AgentCmd.Ui_Hover:
                        steps.Add(WindowEvent.Mouse(WindowEventKind.MouseMove, x, y, MouseButton.Unknown));
                        break;
                    case AgentCmd.Ui_Scroll scroll:
                        if (!float.TryParse(scroll.Steps, NumberStyles.Float, CultureInfo.InvariantCulture, out var wheelSteps)) { why = "ui.scroll's Steps is a number."; break; }
                        steps.Add(WindowEvent.Wheel(x, y, 0, wheelSteps));
                        break;
                    case AgentCmd.Ui_Move move:
                        if (!float.TryParse(move.X, NumberStyles.Float, CultureInfo.InvariantCulture, out var mx)
                            || !float.TryParse(move.Y, NumberStyles.Float, CultureInfo.InvariantCulture, out var my)) { why = "ui.move takes x and y, in logical pixels."; break; }
                        steps.Add(WindowEvent.Mouse(WindowEventKind.MouseMove, mx, my, MouseButton.Unknown));
                        break;
                    case AgentCmd.Ui_Drag drag:
                    {
                        // From the node found above, or from a point; to a point.
                        bool fromPoint = drag.ToY.Length > 0;
                        float fx = x, fy = y, tx, ty;
                        bool read = fromPoint
                            ? float.TryParse(drag.IdOrX, NumberStyles.Float, CultureInfo.InvariantCulture, out fx)
                              & float.TryParse(drag.XOrY, NumberStyles.Float, CultureInfo.InvariantCulture, out fy)
                              & float.TryParse(drag.YOrToX, NumberStyles.Float, CultureInfo.InvariantCulture, out tx)
                              & float.TryParse(drag.ToY, NumberStyles.Float, CultureInfo.InvariantCulture, out ty)
                            : float.TryParse(drag.XOrY, NumberStyles.Float, CultureInfo.InvariantCulture, out tx)
                              & float.TryParse(drag.YOrToX, NumberStyles.Float, CultureInfo.InvariantCulture, out ty);
                        if (!read) { why = "ui.drag takes an id and x y to drag to, or x y to drag from and x y to drag to."; break; }
                        steps.Add(WindowEvent.Mouse(WindowEventKind.MouseMove, fx, fy, MouseButton.Unknown));
                        steps.Add(WindowEvent.Mouse(WindowEventKind.MouseDown, fx, fy, MouseButton.Left));
                        int n = Math.Clamp((int)(MathF.Sqrt((tx - fx) * (tx - fx) + (ty - fy) * (ty - fy)) / 12f), 1, 40);
                        for (int i = 1; i <= n; i++)
                            steps.Add(WindowEvent.Mouse(WindowEventKind.MouseMove, fx + (tx - fx) * i / n, fy + (ty - fy) * i / n, MouseButton.Left));
                        steps.Add(WindowEvent.Mouse(WindowEventKind.MouseUp, tx, ty, MouseButton.Left));
                        break;
                    }
                    case AgentCmd.Ui_Type type:
                        foreach (var rune in type.Text.EnumerateRunes()) steps.Add(WindowEvent.Text(rune));
                        break;
                    case AgentCmd.Ui_Key key:
                    {
                        // A Key by its one name as the enum spells it, in any case: letters and digits starting with a
                        // letter, so never a number and never Enum.TryParse's "A,B".
                        var name = key.Key;
                        var pressed = Key.Unknown;
                        bool named = name.Length > 0 && char.IsAsciiLetter(name[0]) && !name.AsSpan().ContainsAnyExcept(KeyNameChars)
                            && Enum.TryParse(name, ignoreCase: true, out pressed) && pressed != Key.Unknown && Enum.IsDefined(pressed);
                        if (!named) { why = "ui.key takes a bibui Key name, such as Enter, A or Left."; break; }
                        var held = KeyModifiers.None;
                        foreach (var m in key.Modifiers.Split('+', StringSplitOptions.RemoveEmptyEntries))
                        {
                            var bit = m switch { "ctrl" => KeyModifiers.Ctrl, "shift" => KeyModifiers.Shift, "alt" => KeyModifiers.Alt, "super" => KeyModifiers.Super, _ => KeyModifiers.None };
                            if (bit == KeyModifiers.None) why = "ui.key's Modifiers are ctrl, shift, alt and super, joined by +.";
                            held |= bit;
                        }
                        int times = 1;
                        if (key.Repeat.Length > 0 && (!int.TryParse(key.Repeat, NumberStyles.None, CultureInfo.InvariantCulture, out times) || times < 1)) why = "ui.key's Repeat is a number above 0.";
                        if (why.Length > 0) break;
                        for (int i = 0; i < times; i++)
                        {
                            steps.Add(WindowEvent.KeyPress(pressed, held));
                            steps.Add(WindowEvent.KeyRelease(pressed, held));
                        }
                        break;
                    }
                }
                if (why.Length > 0)
                {
                    inFlight = null;
                    push.Refuse(why);
                    return;
                }
                made = true;
            }

            //- a step this frame, or, the frame after the last, done
            if (at < steps.Count)
            {
                var step = steps[at++];
                events.Add(step);
                if (cursor is not null) cursor.Value = AgentCursor.FromWindowEvents(cursor.Value, new ReadOnlySpan<WindowEvent>(in step));
                push.Again();
                return;
            }
            inFlight = null;
        };
    }

    private static readonly System.Buffers.SearchValues<char> KeyNameChars =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789");

    // The node with this UI id, in tree order, or null; #id as the outline writes it is the same.
    private static UiNode? NodeFromId(UiNode node, string id)
    {
        if (node.Id == id || (id.StartsWith('#') && node.Id == id[1..])) return node;
        for (var child = node.FirstChild; child is not null; child = child.Next == child ? null : child.Next)
            if (NodeFromId(child, id) is { } found) return found;
        return null;
    }

    // A node a line, indented two spaces a level: its kind, #id, [x,y wxh], each claim by its name (one per bit,
    // never a composite: what a client reads is what the code declares), and a text's content, quoted.
    private static void Outline(StringBuilder into, UiNode node, int level, int depth)
    {
        into.Append(' ', 2 * level).Append(node switch { Box => "box", Bibui.Core.Text => "text", _ => "node" });
        if (node.Id is { } id) into.Append(" #").Append(id);
        into.Append(CultureInfo.InvariantCulture, $" [{node.Rect.X:0.#},{node.Rect.Y:0.#} {node.Extent.X:0.#}x{node.Extent.Y:0.#}]");
        if (node is Box { Claims: not InteractionKinds.None } box)
            for (int bit = 1; bit != 0 && bit <= (int)box.Claims; bit <<= 1)
                if (((int)box.Claims & bit) != 0) into.Append(' ').Append(((InteractionKinds)bit).ToString());
        if (node is Bibui.Core.Text text)
            into.Append(" \"").Append(text.Content.ToString().Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n")).Append('"');
        into.Append('\n');
        if (level >= depth) return;
        for (var child = node.FirstChild; child is not null; child = child.Next == child ? null : child.Next)
            Outline(into, child, level + 1, depth);
    }
}

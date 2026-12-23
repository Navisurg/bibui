# Bibui.Agent

The commands an agent drives a running bibui app with, as a command set (`AgentCmd`) the
app's model listens to beside its own. Every argument is a string, so each is a line a client
sends over the app's socket (`Bibui.Socket`, `bibui-cli`).

```csharp
using Bibui.Agent;
using Bibui.Socket;

var model = new Model<Context>(wake: runtime.RequestFrame);
model.Listen(AgentCmdOps.All, Agent.ApplyFor<Context>(runtime, app.Window.Events));
model.Listen(AppCmdOps.All, App.Apply);
using var socket = AppSocket.Open("my-app", runtime.RequestFrame);
while (app.WaitForFrame())
{
    while (socket.TryPull(out var line)) model.PushCmdString(line, socket.Answer);
    model.Run();
    // ... the frame
}
```

| Line | What it does |
|---|---|
| `model.get` | the model's tree as text, each node with its id |
| `model.ops` | every command the model listens to: its line and what it does |
| `ui.tree [Id] [Depth]` | the UI tree the last frame laid out, as an outline |
| `ui.click Id [Button]` | a click at a node's centre, once it holds still and is scrolled into view |
| `ui.hover Id`, `ui.move X Y` | the pointer moved, no press |
| `ui.drag IdOrX XOrY YOrToX [ToY]` | from a node to x y, or from x y to x y |
| `ui.scroll Id Steps` | wheel steps over a node |
| `ui.type Text`, `ui.key Key [Modifiers] [Repeat]` | into what has the keyboard |

A `ui.*` puts window events into the list the window fills and the next `BeginBuild` takes
(`app.Window.Events`), a step a frame (`push.Again()`), and its line is answered the frame after
the last, once the commands it set off have run. Screenshots are the app's own command: an app
that wants them declares one and reads its pixels between `Draw` and `Present`.

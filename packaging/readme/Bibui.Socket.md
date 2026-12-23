# Bibui.Socket

A running app's Unix socket, only the user can reach, at
`$XDG_RUNTIME_DIR/bibui/<name>-<pid>.sock`: a client sends lines, one thread reads them and
wakes the app's loop, and the loop pulls each line and answers it with text lines followed by
one empty line. It knows nothing of bibui: what a line means is the app's.

```csharp
using Bibui.Socket;

using var socket = AppSocket.Open("counter", runtime.RequestFrame);
while (app.WaitForFrame())
{
    while (socket.TryPull(out var line)) model.PushCmdString(line, socket.Answer);
    model.Run();
    // ... the frame
}
```

One line is out at a time, so answers come in the order lines were sent. One client at a time:
the next waits until the one connected leaves. `bibui-cli` (`tools/bibui-cli`) is a client.

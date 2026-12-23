# Bibui.Socket

A running app's Unix socket, only the user can reach, at
`$XDG_RUNTIME_DIR/bibui/<name>-<pid>.sock`: a client sends lines, one thread reads them and
wakes the app's loop, and the loop pulls each line and answers it with text lines followed by
one empty line. It knows nothing of bibui: what a line means is the app's. It is given two
functions when it opens: where a line goes, and where its answers come from. Its two marks in a
frame are `Pull` at the top and `Answer` after the lines have run.

```csharp
using Bibui.Socket;

using var socket = AppSocket.Open("counter", runtime.RequestFrame, model.PushCmdString, model.TryTakeAnswer);
while (app.WaitForFrame())
{
    socket.Pull();
    model.Run();
    socket.Answer();
    // ... the frame
}
```

One line is out at a time, so answers come in the order lines were sent. One client at a time:
the next waits until the one connected leaves. `bibui-cli` (`tools/bibui-cli`) is a client.

using System.Net.Sockets;
using System.Text;

namespace Bibui.Socket;

/// <summary>
/// A running app's socket: a Unix domain socket only the user can reach, at
/// <c>$XDG_RUNTIME_DIR/bibui/&lt;name&gt;-&lt;pid&gt;.sock</c>. A client sends lines; one thread reads them, one
/// at a time, and wakes the app's loop; the loop pulls each (<see cref="Pull"/>) and answers it
/// with text lines followed by one empty line. What a line means is the app's: the socket is given two functions
/// when it opens, never the thing that reads the lines. Its two marks in a frame: <see cref="Pull"/> at the top,
/// which hands every line to the push function, and <see cref="Answer"/> after the lines have run, which answers
/// with what the take function hands out.
/// <code>
/// using var socket = AppSocket.Open("counter", runtime.RequestFrame, model.PushCmdString, model.TryTakeAnswer);
/// while (app.WaitForFrame())
/// {
///     socket.Pull();
///     model.Run();
///     socket.Answer();
///     ...
/// }
/// </code>
/// <para>
/// One line is out at a time, and the state word says whose it is: <see cref="Free"/>, the reader
/// thread's, which writes <see cref="_line"/> and then the word; <see cref="Published"/>, which the
/// loop may pull; <see cref="Pulled"/>, the loop's until it answers, when the word goes back to Free.
/// So answers go out in the order lines came, and a line answered late holds the next one back.
/// One client at a time: the next waits until the one connected leaves.
/// </para>
/// </summary>
/// <summary>Hands out a text while it has one: what <see cref="AppSocket.Answer"/> takes answers from.</summary>
public delegate bool TryTake(out string text);

public sealed class AppSocket : IDisposable
{
    const int Free = 0, Published = 1, Pulled = 2;

    /// <summary>The socket file clients connect to.</summary>
    public readonly string Path;

    private readonly System.Net.Sockets.Socket _listener;
    private readonly Action _wake;                  // asks the loop for a frame: a line is there, or a client came or went
    private readonly Action<string> _push;          // the loop's: given each line pulled (model.PushCmdString)
    private readonly TryTake _take;                 // the loop's: hands out the answers to the lines pushed (model.TryTakeAnswer)
    private readonly Thread _thread;
    private volatile bool _stopping;
    private int _state;                             // Free, Published or Pulled: written last by whoever hands the line over
    private string _line = "";                      // the reader thread's while Free; the loop's from Published
    private readonly ManualResetEventSlim _free = new(initialState: true);   // set while Free: the reader thread waits on it
    private System.Net.Sockets.Socket? _client;     // the reader thread's: set when it accepts, cleared once the client is gone and no line is out

    /// <summary>
    /// A client is connected. Read by the loop at any time; it changes when a client comes and when it
    /// goes, and the loop is woken then.
    /// </summary>
    public bool HasClient => Volatile.Read(ref _client) is not null;

    private AppSocket(string path, System.Net.Sockets.Socket listener, Action wake, Action<string> push, TryTake take)
    {
        (Path, _listener, _wake, _push, _take) = (path, listener, wake, push, take);
        _thread = new Thread(ReadThread) { IsBackground = true, Name = "app socket" };
    }

    /// <summary>
    /// Opens the socket for an app named <paramref name="name"/> (letters, digits, <c>.</c>, <c>_</c> and
    /// <c>-</c>; anything else becomes <c>_</c>) in <paramref name="folder"/>, by default
    /// <see cref="DefaultFolder"/>, made 0700; and the thread that reads it, which calls
    /// <paramref name="wake"/> when there is a line to pull. <paramref name="push"/> is given each line at
    /// <see cref="Pull"/>, and <paramref name="take"/> hands out the answers at <see cref="Answer"/>; both are called
    /// on the loop's thread only. Given once, so no frame makes garbage.
    /// </summary>
    public static AppSocket Open(string name, Action wake, Action<string> push, TryTake take, string? folder = null)
    {
        folder ??= DefaultFolder();
        var userOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else
        {
            Directory.CreateDirectory(folder, userOnly);
            File.SetUnixFileMode(folder, userOnly);
        }

        var chars = name.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
            if (!(char.IsAsciiLetterOrDigit(chars[i]) || chars[i] is '.' or '_' or '-')) chars[i] = '_';
        var fileName = chars.Length == 0 ? "app" : new string(chars);
        var path = System.IO.Path.Combine(folder, $"{fileName}-{Environment.ProcessId}.sock");
        File.Delete(path);    // one left by an earlier process with this id

        var listener = new System.Net.Sockets.Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        listener.Listen(4);

        var socket = new AppSocket(path, listener, wake, push, take);
        socket._thread.Start();
        return socket;
    }

    /// <summary>The folder sockets are made in: <c>$XDG_RUNTIME_DIR/bibui</c>, or the temp folder's <c>bibui</c> without one.</summary>
    public static string DefaultFolder()
    {
        var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        return System.IO.Path.Combine(string.IsNullOrEmpty(runtimeDir) ? System.IO.Path.GetTempPath() : runtimeDir, "bibui");
    }

    /// <summary>
    /// The line a client sent, once: false when there is none, or when the one pulled is not yet
    /// answered. The loop's. With nothing there, it costs one read of the state word.
    /// </summary>
    private bool TryPull(out string line)
    {
        line = "";
        if (Volatile.Read(ref _state) != Published) return false;
        line = _line;
        Volatile.Write(ref _state, Pulled);
        return true;
    }

    /// <summary>
    /// Answers the line pulled with <paramref name="text"/>: its lines, then one empty line, so it holds
    /// no empty line itself. The loop's; written before it returns, and a client that does not read
    /// within a second is dropped. Nothing is pulled: nothing is answered.
    /// </summary>
    private void AnswerWith(string text)
    {
        if (Volatile.Read(ref _state) != Pulled) return;
        var client = Volatile.Read(ref _client);
        if (client is not null)
        {
            var lines = text.TrimEnd('\n');
            var bytes = Encoding.UTF8.GetBytes(lines.Length == 0 ? "\n" : lines + "\n\n");
            try
            {
                for (int sent = 0; sent < bytes.Length;) sent += client.Send(bytes, sent, bytes.Length - sent, SocketFlags.None);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                // Gone, or not reading: dropped. The reader thread's next read fails, and it closes it.
                try { client.Shutdown(SocketShutdown.Both); } catch (SocketException) { } catch (ObjectDisposedException) { }
            }
        }
        Volatile.Write(ref _state, Free);
        _free.Set();
    }

    /// <summary>The top of the frame: every line a client sent and not yet pulled, each given to the push function. The loop's.</summary>
    public void Pull()
    {
        while (TryPull(out var line)) _push(line);
    }

    /// <summary>After the lines have run: each answer the take function hands out, sent to the client. The loop's.</summary>
    public void Answer()
    {
        while (_take(out var text)) AnswerWith(text);
    }

    /// <summary>Closes the socket, ends its thread and deletes the socket file.</summary>
    public void Dispose()
    {
        if (_stopping) return;
        _stopping = true;
        _listener.Dispose();                                   // ends the thread's Accept
        try { Volatile.Read(ref _client)?.Shutdown(SocketShutdown.Both); } catch (SocketException) { } catch (ObjectDisposedException) { }
        _free.Set();                                           // ends a wait for the loop's answer
        _thread.Join(TimeSpan.FromSeconds(2));
        File.Delete(Path);
    }

    // The reader thread: accepts a client, hands its lines over one at a time, and when it goes,
    // waits for the line out to be answered before taking the next client, so no answer reaches
    // a client that did not ask.
    private void ReadThread()
    {
        while (!_stopping)
        {
            System.Net.Sockets.Socket client;
            try { client = _listener.Accept(); }
            catch (SocketException) { return; }
            catch (ObjectDisposedException) { return; }
            client.SendTimeout = 1000;
            Volatile.Write(ref _client, client);
            _wake();

            try
            {
                using var reader = new StreamReader(new NetworkStream(client, ownsSocket: false), Encoding.UTF8);
                while (!_stopping && reader.ReadLine() is { } line)
                {
                    if (line.Length == 0) continue;            // an empty line asks nothing
                    _free.Wait();
                    if (_stopping) break;
                    _free.Reset();
                    _line = line;
                    Volatile.Write(ref _state, Published);
                    _wake();
                }
            }
            catch (IOException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }

            _free.Wait();
            Volatile.Write(ref _client, null);
            client.Dispose();
            _wake();
        }
    }
}

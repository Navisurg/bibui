using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Bibui.Socket;

namespace Bibui.Cli;

/// <summary>bibui-cli: each call finds the app's socket, sends its lines one at a time, and prints each answer.</summary>
public static class Cli
{
    public const string Usage = """
        bibui-cli: command lines to a running bibui app.

        usage: bibui-cli [--app <name> | --socket <path>] '<line>[; <line>...]'
               bibui-cli list

        A line is a command's name and its arguments, each a string, quoted when it holds a space,
        a ;, a :, {, }, # or " ('node.set "#18" 5'). Lines are split on ; outside quotes and sent one
        at a time; each answer is printed. An answer starts with the generation the line left the
        model at (gen 41), then what it output; a refused line prints why on stderr, and the rest
        are not sent: the exit code is 1.

        model.ops lists the commands the app listens to; model.get prints its model, ui.tree its UI.

          list    the running apps' sockets: name, process, path

        With no --app or --socket, the only app running.
        """;

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        string? app = null, socketPath = null;
        var words = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--app": app = i + 1 < args.Length ? args[++i] : ""; break;
                case "--socket": socketPath = i + 1 < args.Length ? args[++i] : ""; break;
                case "-h" or "--help": output.Write(Usage); return 0;
                default: words.Add(args[i]); break;
            }
        }
        if (words.Count == 0) { error.Write(Usage); return 2; }

        //- the running apps: <name>-<pid>.sock in the sockets' folder, whose process is still there
        var running = new List<(string Name, int Pid, string Path)>();
        var folder = AppSocket.DefaultFolder();
        if (Directory.Exists(folder))
            foreach (var path in Directory.EnumerateFiles(folder, "*.sock").OrderBy(File.GetLastWriteTimeUtc))
            {
                var stem = Path.GetFileNameWithoutExtension(path);
                int dash = stem.LastIndexOf('-');
                if (dash > 0 && int.TryParse(stem.AsSpan(dash + 1), out var pid) && Alive(pid)) running.Add((stem[..dash], pid, path));
            }
        if (words is ["list"])
        {
            foreach (var (name, pid, path) in running) output.WriteLine($"{name}\t{pid}\t{path}");
            return 0;
        }

        if (socketPath is null)
        {
            var named = app is null ? running : running.FindAll(s => s.Name == app);
            if (named.Count == 0)
            {
                error.WriteLine(app is null ? "No app with a socket is running."
                    : $"No app named '{app}' is running" + (running.Count > 0 ? $"; running: {string.Join(", ", running.Select(s => s.Name))}." : "."));
                return 1;
            }
            if (app is null && named.Count > 1)
            {
                error.WriteLine($"Several apps are running ({string.Join(", ", named.Select(s => $"{s.Name} {s.Pid}"))}): name one with --app.");
                return 1;
            }
            socketPath = named[^1].Path;
        }

        //- the lines: split on ; outside quotes, a \ in quotes escaping what follows
        var text = string.Join(' ', words);
        var lines = new List<string>();
        int start = 0;
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            if (quoted && text[i] == '\\') i++;
            else if (text[i] == '"') quoted = !quoted;
            else if (text[i] == ';' && !quoted)
            {
                lines.Add(text[start..i]);
                start = i + 1;
            }
        }
        lines.Add(text[start..]);

        //- each line out, its answer back: lines up to an empty one
        try
        {
            using var socket = new System.Net.Sockets.Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(socketPath));
            socket.ReceiveTimeout = 60_000;    // an app that stops answering: fail, not hang
            using var reader = new StreamReader(new NetworkStream(socket), Encoding.UTF8);
            foreach (var each in lines)
            {
                var line = each.Trim();
                if (line.Length == 0) continue;
                socket.Send(Encoding.UTF8.GetBytes(line + "\n"));
                var answer = new List<string>();
                string? got;
                while ((got = reader.ReadLine()) is { Length: > 0 }) answer.Add(got);
                if (got is null)
                {
                    error.WriteLine("The app closed the connection.");
                    return 1;
                }
                if (answer is [var first, ..] && first.StartsWith("refused: ", StringComparison.Ordinal))
                {
                    foreach (var why in answer) error.WriteLine(why);
                    return 1;
                }
                foreach (var said in answer) output.WriteLine(said);
            }
            return 0;
        }
        catch (Exception e) when (e is SocketException or IOException)
        {
            error.WriteLine($"The app's socket: {e.Message}");
            return 1;
        }
    }

    private static bool Alive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }
}

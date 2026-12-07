// khronos-scanner: C# bindings for the EGL and GL functions bibui calls.
//
//   dotnet run --project tools/khronos-scanner -- fetch      # fetch the pinned registries into the cache, verified
//   dotnet run --project tools/khronos-scanner -- generate   # fetch, then write the files Scanner.Bindings names
//   dotnet run --project tools/khronos-scanner -- check      # fetch, regenerate in memory, exit 1 on any diff
//
// The Khronos registry XML is not in the repository. registry/SOURCE pins each
// file: the repository, the path, the commit and the sha256 of its bytes. The
// files are fetched from GitHub into registry/.cache/ (git-ignored), and a file
// whose sha256 is not the pinned one fails the run. Only the functions and
// enums on Scanner.Bindings' lists are generated, and the output is checked in:
// building bibui needs neither this tool, nor the XML, nor a network.

using System.Net.Http;
using Bibui.KhronosScanner;

string command = args.Length > 0 ? args[0] : "generate";
if (command is not ("fetch" or "generate" or "check"))
{
    Console.Error.WriteLine("usage: khronos-scanner [fetch|generate|check]");
    return 2;
}
string repo = FindRepoRoot();
string registryDir = Path.Combine(repo, "tools", "khronos-scanner", "registry");
string cacheDir = Path.Combine(registryDir, ".cache");
var pins = Scanner.Pins(File.ReadAllText(Path.Combine(registryDir, "SOURCE")));

// ── Fetch what the cache lacks, verified ─────────────────────────────────────
Directory.CreateDirectory(cacheDir);
using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) })
{
    foreach (var pin in pins.Values)
    {
        string path = Path.Combine(cacheDir, pin.File);
        if (File.Exists(path) && Scanner.Mismatch(pin, File.ReadAllBytes(path)).Length == 0) continue;
        byte[] bytes;
        try
        {
            // Synchronous: a tool's one request per file, no Task (rule C1).
            using var response = http.Send(new HttpRequestMessage(HttpMethod.Get, pin.Url));
            response.EnsureSuccessStatusCode();
            using var body = new MemoryStream();
            response.Content.ReadAsStream().CopyTo(body);
            bytes = body.ToArray();
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
        {
            Console.Error.WriteLine($"FAILED: could not fetch {pin.File} from {pin.Url}: {e.Message}");
            Console.Error.WriteLine("khronos-scanner needs the network to fetch the pinned registries once; they are then cached in registry/.cache/.");
            return 1;
        }
        string wrong = Scanner.Mismatch(pin, bytes);
        if (wrong.Length > 0) { Console.Error.WriteLine($"FAILED: {wrong}"); return 1; }
        File.WriteAllBytes(path, bytes);
        Console.WriteLine($"fetched {pin.File} ({bytes.Length} bytes, sha256 verified)");
    }
}
if (command == "fetch") return 0;

// ── Generate, or check ───────────────────────────────────────────────────────
var files = Scanner.GenerateAll(pins, cacheDir);
if (command == "generate")
{
    foreach (var (path, text) in files)
    {
        var full = Path.Combine(repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
        Console.WriteLine($"wrote {path} ({text.Count(c => c == '\n')} lines)");
    }
    return 0;
}
int diffs = 0;
foreach (var (path, text) in files)
{
    var full = Path.Combine(repo, path);
    if (!File.Exists(full)) { Console.WriteLine($"missing: {path}"); diffs++; }
    else if (File.ReadAllText(full) != text) { Console.WriteLine($"differs: {path}"); diffs++; }
}
Console.WriteLine(diffs == 0 ? "ok: generated bindings are up to date" : $"FAILED: {diffs} file(s) differ; run `generate`");
return diffs == 0 ? 0 : 1;

static string FindRepoRoot()
{
    for (var d = new DirectoryInfo(Directory.GetCurrentDirectory()); d is not null; d = d.Parent)
        if (File.Exists(Path.Combine(d.FullName, "Directory.Build.props"))) return d.FullName;
    throw new InvalidOperationException("run from inside the bibui repository");
}

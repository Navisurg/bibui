// khronos-scanner: C# bindings for the EGL and GL functions bibui calls.
//
//   dotnet run --project tools/khronos-scanner -- generate   # write the files Scanner.Bindings names
//   dotnet run --project tools/khronos-scanner -- check      # regenerate in memory, exit 1 on any diff
//
// Inputs are the Khronos registry XML under tools/khronos-scanner/registry,
// copied with the commit each came from (registry/SOURCE). Only the functions
// and enums on Scanner.Bindings' lists are generated. The output is checked in.

using Bibui.KhronosScanner;

string command = args.Length > 0 ? args[0] : "generate";
string repo = FindRepoRoot();
var files = Scanner.GenerateAll(Path.Combine(repo, "tools", "khronos-scanner", "registry"));

switch (command)
{
    case "generate":
        foreach (var (path, text) in files)
        {
            var full = Path.Combine(repo, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
            Console.WriteLine($"wrote {path} ({text.Count(c => c == '\n')} lines)");
        }
        return 0;
    case "check":
    {
        int diffs = 0;
        foreach (var (path, text) in files)
        {
            var full = Path.Combine(repo, path);
            if (!File.Exists(full)) { Console.WriteLine($"missing: {path}"); diffs++; }
            else if (File.ReadAllText(full) != text) { Console.WriteLine($"differs: {path}"); diffs++; }
        }
        Console.WriteLine(diffs == 0 ? "ok: generated bindings are up to date" : $"FAILED: {diffs} file(s) differ; run `generate`");
        return diffs == 0 ? 0 : 1;
    }
    default:
        Console.Error.WriteLine("usage: khronos-scanner [generate|check]");
        return 2;
}

static string FindRepoRoot()
{
    for (var d = new DirectoryInfo(Directory.GetCurrentDirectory()); d is not null; d = d.Parent)
        if (File.Exists(Path.Combine(d.FullName, "Directory.Build.props"))) return d.FullName;
    throw new InvalidOperationException("run from inside the bibui repository");
}

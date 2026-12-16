using System.Globalization;
using System.Text;
using System.Text.Unicode;

namespace Bibui.Core;

/// <summary>
/// A <c>text/uri-list</c> (RFC 2483), as a drop or a paste of files carries it
/// in <c>PasteData</c>, made local paths. Here, beside the paste, so an app and
/// any platform can use it; reading the files is the app's.
/// </summary>
public static class UriList
{
    /// <summary>
    /// The local paths <paramref name="list"/> names, in its order: its
    /// <c>file:</c> URIs on this host (none, <c>localhost</c>, or
    /// <paramref name="host"/>, this machine's name by default), percent-decoded
    /// as UTF-8. Comments, other schemes, other hosts and names that are not
    /// UTF-8 are left out. A URI holds no white space, so a list whose line
    /// breaks became spaces reads the same.
    /// </summary>
    public static List<string> PathsFromText(ReadOnlySpan<char> list, string? host = null)
    {
        host ??= Environment.MachineName;
        var paths = new List<string>();
        foreach (var line in list.EnumerateLines())
        {
            var rest = line.Trim();
            if (rest.StartsWith("#")) continue;
            while (!rest.IsEmpty)
            {
                int end = rest.IndexOfAny(' ', '\t');
                var uri = end < 0 ? rest : rest[..end];
                rest = end < 0 ? default : rest[end..].TrimStart();

                if (!uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) continue;
                uri = uri[5..];
                if (uri.StartsWith("//"))
                {
                    int slash = uri[2..].IndexOf('/');
                    var name = slash < 0 ? uri[2..] : uri[2..(2 + slash)];
                    if (slash < 0 || name.Length > 0
                        && !name.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                        && !name.Equals(host, StringComparison.OrdinalIgnoreCase)) continue;
                    uri = uri[(2 + slash)..];
                }
                int query = uri.IndexOfAny('?', '#');
                if (query >= 0) uri = uri[..query];
                if (uri.IsEmpty || uri[0] != '/') continue;

                var bytes = new byte[Encoding.UTF8.GetMaxByteCount(uri.Length)];
                int n = 0;
                while (!uri.IsEmpty)
                {
                    int pct = uri.IndexOf('%');
                    var run = pct < 0 ? uri : uri[..pct];
                    n += Encoding.UTF8.GetBytes(run, bytes.AsSpan(n));
                    uri = uri[run.Length..];
                    if (uri.IsEmpty) break;
                    // A % not followed by two hex digits stands for itself.
                    bool hex = uri.Length >= 3 && byte.TryParse(uri.Slice(1, 2),
                        NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out bytes[n]);
                    if (!hex) bytes[n] = (byte)'%';
                    n++;
                    uri = uri[(hex ? 3 : 1)..];
                }
                var path = bytes.AsSpan(0, n);
                if (Utf8.IsValid(path) && !path.Contains((byte)0))
                    paths.Add(Encoding.UTF8.GetString(path));
            }
        }
        return paths;
    }
}

using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace Bibui.KhronosScanner;

/// <summary>How a binding reaches its functions.</summary>
public enum Route
{
    /// <summary>Exported by a library bibui loads by name: a <c>DllImport</c> per function.</summary>
    Exports,

    /// <summary>
    /// Asked of a loader the context gives (<c>eglGetProcAddress</c>,
    /// <c>glfwGetProcAddress</c>): a struct of <c>delegate* unmanaged</c>
    /// fields and a function that fills them.
    /// </summary>
    Loader,
}

/// <summary>
/// One generated file: the functions and enums bibui binds from one registry,
/// and where they go. Only what is listed is generated.
/// </summary>
/// <param name="Registry">The registry XML, a file in <c>tools/khronos-scanner/registry</c>.</param>
/// <param name="Output">The generated file, relative to the repository.</param>
/// <param name="Library">For <see cref="Route.Exports"/>, the library's file name; empty for a loader.</param>
/// <param name="EnumType">The C# type the enums are written as: what most of their uses take.</param>
public sealed record Binding(
    string Registry, string Output, string Namespace, string Type, string Visibility, Route Route,
    string Library, string EnumType, IReadOnlyList<string> Commands, IReadOnlyList<string> Enums);

/// <summary>
/// Khronos registry XML in, C# bindings out, for the functions on a list.
///
/// <para>A command's C types are read from its <c>&lt;proto&gt;</c> and
/// <c>&lt;param&gt;</c> elements and mapped to blittable C# types
/// (<see cref="CSharpType"/>): handles and pointer-sized integers are
/// <c>nint</c>, pointers stay pointers. A type the map does not know fails the
/// run, so nothing is guessed. An enum's value is its first definition for
/// the API, or for none.</para>
///
/// <para>Pure: XML in, file contents out, deterministic. Writing them is the
/// caller's, so a check can regenerate in memory and diff.</para>
/// </summary>
public static class Scanner
{
    /// <summary>What bibui binds. Add a function here, then run <c>generate</c>.</summary>
    public static readonly IReadOnlyList<Binding> Bindings =
    [
        // The Wayland platform's EGL: a display on the compositor's connection
        // (or none, surfaceless, for a test), a desktop GL context, a window
        // surface, swapped each frame. Every function is core EGL 1.5, so
        // libEGL exports it.
        new("egl.xml", "bibui-platform-wayland/Egl/Egl.g.cs", "Bibui.Platform.Wayland", "Egl", "internal", Route.Exports,
            "libEGL.so.1", "int",
            [
                "eglGetError", "eglQueryString", "eglGetPlatformDisplay", "eglInitialize", "eglTerminate",
                "eglBindAPI", "eglChooseConfig", "eglCreateContext", "eglCreatePlatformWindowSurface",
                "eglMakeCurrent", "eglGetCurrentContext", "eglSwapInterval", "eglSwapBuffers",
                "eglDestroySurface", "eglDestroyContext", "eglReleaseThread", "eglGetProcAddress",
            ],
            [
                "EGL_FALSE", "EGL_TRUE", "EGL_NONE", "EGL_SUCCESS",
                "EGL_NO_DISPLAY", "EGL_NO_CONTEXT", "EGL_NO_SURFACE",
                "EGL_VERSION", "EGL_EXTENSIONS", "EGL_CLIENT_APIS",
                "EGL_PLATFORM_WAYLAND_KHR", "EGL_PLATFORM_SURFACELESS_MESA", "EGL_OPENGL_API",
                "EGL_SURFACE_TYPE", "EGL_WINDOW_BIT", "EGL_RENDERABLE_TYPE", "EGL_OPENGL_BIT",
                "EGL_RED_SIZE", "EGL_GREEN_SIZE", "EGL_BLUE_SIZE", "EGL_ALPHA_SIZE",
                "EGL_CONTEXT_MAJOR_VERSION", "EGL_CONTEXT_MINOR_VERSION",
                "EGL_CONTEXT_OPENGL_PROFILE_MASK", "EGL_CONTEXT_OPENGL_CORE_PROFILE_BIT",
            ]),

        // bibui-gl: what GlTextures and GlCpuFramebuffer call. GL 3.0 core,
        // and BGRA uploads, which desktop GL takes.
        new("gl.xml", "bibui-gl/Generated/GlFunctions.g.cs", "Bibui.Gl", "GlFunctions", "public", Route.Loader,
            "", "uint",
            [
                "glGenTextures", "glDeleteTextures", "glBindTexture", "glTexParameteri", "glTexImage2D",
                "glTexSubImage2D", "glPixelStorei", "glGenFramebuffers", "glDeleteFramebuffers",
                "glBindFramebuffer", "glFramebufferTexture2D", "glBlitFramebuffer",
            ],
            [
                "GL_TEXTURE_2D", "GL_TEXTURE_MIN_FILTER", "GL_TEXTURE_MAG_FILTER", "GL_TEXTURE_WRAP_S",
                "GL_TEXTURE_WRAP_T", "GL_LINEAR", "GL_NEAREST", "GL_CLAMP_TO_EDGE",
                "GL_R8", "GL_RG8", "GL_RGBA8", "GL_RED", "GL_RG", "GL_RGBA", "GL_BGRA", "GL_UNSIGNED_BYTE",
                "GL_UNPACK_ALIGNMENT", "GL_UNPACK_ROW_LENGTH",
                "GL_FRAMEBUFFER", "GL_READ_FRAMEBUFFER", "GL_DRAW_FRAMEBUFFER", "GL_COLOR_ATTACHMENT0",
                "GL_COLOR_BUFFER_BIT",
            ]),
    ];

    // ── Model ────────────────────────────────────────────────────────────────

    /// <summary>A parameter, or a command's return when <see cref="Name"/> is empty: its C type as the registry spells it.</summary>
    public sealed record Param(string CType, string Name);

    public sealed record Command(string Name, Param Return, IReadOnlyList<Param> Params);

    /// <summary>The commands and enums of a registry, by name.</summary>
    public sealed record Registry(IReadOnlyDictionary<string, Command> Commands, IReadOnlyDictionary<string, string> Enums);

    public static Registry Parse(XDocument doc, string api)
    {
        var root = doc.Root ?? throw new InvalidDataException("empty registry");
        var commands = new Dictionary<string, Command>();
        foreach (var c in root.Elements("commands").Elements("command"))
        {
            var proto = c.Element("proto") ?? throw new InvalidDataException("<command> without <proto>");
            var ret = ParamOf(proto);
            commands[ret.Name] = new Command(ret.Name, ret with { Name = "" }, c.Elements("param").Select(ParamOf).ToList());
        }
        // An enum may be defined once per API (gl and gles2): take the one for
        // this API, else the one for none.
        var enums = new Dictionary<string, string>();
        foreach (var e in root.Elements("enums").Elements("enum"))
        {
            string name = Attr(e, "name"), forApi = e.Attribute("api")?.Value ?? "";
            if (forApi.Length > 0 && forApi != api) continue;
            if (forApi.Length > 0 || !enums.ContainsKey(name)) enums[name] = Attr(e, "value");
        }
        return new Registry(commands, enums);

        // <param>const <ptype>GLuint</ptype> *<name>textures</name></param>:
        // the C type is every text but the name's.
        static Param ParamOf(XElement p)
        {
            var name = p.Element("name") ?? throw new InvalidDataException($"<{p.Name}> without <name>");
            var type = string.Concat(p.Nodes().Where(n => n != name).Select(n => n is XElement x ? x.Value : n.ToString()));
            return new Param(type.Trim(), name.Value);
        }
    }

    private static string Attr(XElement e, string name) =>
        e.Attribute(name)?.Value ?? throw new InvalidDataException($"<{e.Name}> has no {name}");

    // ── Types ────────────────────────────────────────────────────────────────

    // Every C type a listed command uses, by its base name. Handles, pointer-sized
    // integers and function pointers are nint.
    private static readonly Dictionary<string, string> Types = new()
    {
        ["void"] = "void", ["char"] = "byte", ["GLchar"] = "byte", ["GLubyte"] = "byte", ["GLboolean"] = "byte",
        ["GLenum"] = "uint", ["GLbitfield"] = "uint", ["GLuint"] = "uint", ["GLint"] = "int", ["GLsizei"] = "int",
        ["GLfloat"] = "float", ["GLintptr"] = "nint", ["GLsizeiptr"] = "nint",
        ["EGLBoolean"] = "uint", ["EGLenum"] = "uint", ["EGLint"] = "int", ["EGLAttrib"] = "nint",
        ["EGLDisplay"] = "nint", ["EGLConfig"] = "nint", ["EGLSurface"] = "nint", ["EGLContext"] = "nint",
        ["EGLClientBuffer"] = "nint", ["EGLNativeDisplayType"] = "nint", ["EGLNativeWindowType"] = "nint",
        ["EGLNativePixmapType"] = "nint", ["__eglMustCastToProperFunctionPointerType"] = "nint",
    };

    /// <summary>The blittable C# type of a C type: <c>const GLuint *</c> is <c>uint*</c>.</summary>
    public static string CSharpType(string cType)
    {
        int pointers = cType.Count(ch => ch == '*');
        var words = cType.Replace("*", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w != "const").ToList();
        if (words.Count != 1) throw new InvalidDataException($"unexpected C type '{cType}'");
        if (!Types.TryGetValue(words[0], out var type))
            throw new InvalidDataException($"no C# type for '{words[0]}' (in '{cType}'): add it to Scanner.Types");
        return type + new string('*', pointers);
    }

    // C# keywords a registry parameter may be named.
    private static readonly HashSet<string> Keywords = ["params", "string", "object", "ref", "out", "in", "base", "event", "fixed", "type"];

    private static string Identifier(string name) => Keywords.Contains(name) ? "@" + name : name;

    // ── Enums ────────────────────────────────────────────────────────────────

    /// <summary>
    /// An enum's C# type and value: a number as the registry writes it, as the
    /// binding's <paramref name="enumType"/> (cast when it does not fit), and a
    /// handle cast (<c>EGL_CAST(EGLContext,0)</c>) as that handle's type.
    /// </summary>
    public static (string Type, string Value) EnumValue(string value, string enumType)
    {
        if (value.StartsWith("EGL_CAST(", StringComparison.Ordinal))
        {
            var inner = value["EGL_CAST(".Length..^1].Split(',');
            return (CSharpType(inner[0].Trim()), inner[1].Trim());
        }
        bool hex = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        long n = hex ? long.Parse(value[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture) : long.Parse(value, CultureInfo.InvariantCulture);
        bool fits = enumType == "int" ? n is >= int.MinValue and <= int.MaxValue : n is >= 0 and <= uint.MaxValue;
        return (enumType, fits ? value : $"unchecked(({enumType}){value})");
    }

    // ── Generation ───────────────────────────────────────────────────────────

    /// <summary>The file a binding generates, from its registry and the commit that registry came from.</summary>
    public static string Generate(Binding b, Registry registry, string commit)
    {
        var s = new StringBuilder();
        s.Append("// <auto-generated/>\n");
        s.Append($"// Generated by tools/khronos-scanner from {b.Registry}, Khronos commit {commit}.\n");
        s.Append("// Only what tools/khronos-scanner/Scanner.cs lists. Do not edit: change the list and run `generate`.\n\n");
        if (b.Route == Route.Exports) s.Append("using System.Runtime.InteropServices;\n\n");
        s.Append($"namespace {b.Namespace};\n\n");
        s.Append(b.Route == Route.Exports
            ? $"{b.Visibility} static unsafe partial class {b.Type}\n{{\n"
            : $"{b.Visibility} unsafe partial struct {b.Type}\n{{\n");
        if (b.Route == Route.Exports) s.Append($"    public const string Library = \"{b.Library}\";\n\n");

        foreach (var name in b.Enums)
        {
            if (!registry.Enums.TryGetValue(name, out var value)) throw new InvalidDataException($"{b.Registry} has no enum {name}");
            var (type, v) = EnumValue(value, b.EnumType);
            s.Append($"    public const {type} {name} = {v};\n");
        }
        s.Append('\n');

        foreach (var name in b.Commands)
        {
            if (!registry.Commands.TryGetValue(name, out var c)) throw new InvalidDataException($"{b.Registry} has no command {name}");
            s.Append($"    /// <summary><c>{CDeclaration(c)}</c></summary>\n");
            string ret = CSharpType(c.Return.CType);
            if (b.Route == Route.Exports)
            {
                var ps = string.Join(", ", c.Params.Select(p => $"{CSharpType(p.CType)} {Identifier(p.Name)}"));
                s.Append($"    [DllImport(Library, ExactSpelling = true)] public static extern {ret} {name}({ps});\n");
            }
            else s.Append($"    internal {FunctionPointer(c)} {name};\n");
        }

        if (b.Route == Route.Loader)
        {
            s.Append("\n    /// <summary>\n");
            s.Append("    /// Fills every function above from <paramref name=\"getProcAddress\"/>, a native\n");
            s.Append("    /// <c>void* (const char* name)</c>: the name of the first it did not find, or \"\" when it found them all.\n");
            s.Append("    /// </summary>\n");
            s.Append($"    internal static string Load(ref {b.Type} f, delegate* unmanaged<byte*, nint> getProcAddress)\n    {{\n");
            foreach (var name in b.Commands)
            {
                var c = registry.Commands[name];
                s.Append($"        if ((f.{name} = ({FunctionPointer(c)})Address(getProcAddress, \"{name}\\0\"u8)) == null) return \"{name}\";\n");
            }
            s.Append("        return \"\";\n    }\n\n");
            s.Append("    private static nint Address(delegate* unmanaged<byte*, nint> getProcAddress, ReadOnlySpan<byte> name)\n    {\n");
            s.Append("        fixed (byte* p = name) return getProcAddress(p);\n    }\n");
        }
        s.Append("}\n");
        return s.ToString();
    }

    private static string FunctionPointer(Command c) =>
        $"delegate* unmanaged<{string.Concat(c.Params.Select(p => CSharpType(p.CType) + ", "))}{CSharpType(c.Return.CType)}>";

    private static string CDeclaration(Command c) =>
        $"{c.Return.CType} {c.Name}({string.Join(", ", c.Params.Select(p => $"{p.CType} {p.Name}".Replace("* ", "*")))})";

    // ── The registries: pinned, fetched, verified ────────────────────────────

    /// <summary>
    /// One registry file as <c>registry/SOURCE</c> pins it: its name here, the
    /// GitHub repository and path it comes from, the commit, and the sha256 of
    /// its bytes at that commit.
    /// </summary>
    public sealed record Pin(string File, string Repository, string Path, string Commit, string Sha256)
    {
        /// <summary>The file's bytes at the pinned commit, from GitHub.</summary>
        public string Url => $"https://raw.githubusercontent.com/{Repository["https://github.com/".Length..]}/{Commit}/{Path}";
    }

    /// <summary>
    /// The pins of <c>registry/SOURCE</c>: a line per file, its words the file,
    /// the repository's URL, the path in it, the commit and <c>sha256:</c> and
    /// the hash. Other lines are comments.
    /// </summary>
    public static Dictionary<string, Pin> Pins(string sourceText)
    {
        var pins = new Dictionary<string, Pin>();
        foreach (var line in sourceText.Split('\n'))
        {
            var w = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (w.Length == 5 && w[0].EndsWith(".xml", StringComparison.Ordinal)
                && w[1].StartsWith("https://github.com/", StringComparison.Ordinal) && w[4].StartsWith("sha256:", StringComparison.Ordinal))
                pins[w[0]] = new Pin(w[0], w[1], w[2], w[3], w[4]["sha256:".Length..]);
        }
        return pins;
    }

    /// <summary>The lowercase hex sha256 of <paramref name="bytes"/>.</summary>
    public static string Sha256(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));

    /// <summary>
    /// "" when <paramref name="bytes"/> are the pinned file; else what is wrong,
    /// for the run to fail on.
    /// </summary>
    public static string Mismatch(Pin pin, ReadOnlySpan<byte> bytes)
    {
        string got = Sha256(bytes);
        return got == pin.Sha256 ? "" : $"{pin.File}: sha256 {got}, but registry/SOURCE pins {pin.Sha256} ({pin.Repository} {pin.Path} at {pin.Commit})";
    }

    /// <summary>
    /// Every binding's file, by its path relative to the repository, from the
    /// pinned registries in <paramref name="cacheDir"/>. Throws, saying which,
    /// when a file is missing or is not the pinned bytes.
    /// </summary>
    public static Dictionary<string, string> GenerateAll(IReadOnlyDictionary<string, Pin> pins, string cacheDir)
    {
        var registries = new Dictionary<string, Registry>();
        var files = new Dictionary<string, string>();
        foreach (var b in Bindings)
        {
            if (!pins.TryGetValue(b.Registry, out var pin)) throw new InvalidDataException($"registry/SOURCE pins no {b.Registry}");
            if (!registries.TryGetValue(b.Registry, out var registry))
            {
                string path = System.IO.Path.Combine(cacheDir, b.Registry);
                if (!File.Exists(path)) throw new InvalidDataException($"{b.Registry} is not in {cacheDir}: run `fetch`");
                byte[] bytes = File.ReadAllBytes(path);
                string wrong = Mismatch(pin, bytes);
                if (wrong.Length > 0) throw new InvalidDataException(wrong);
                string api = b.Registry == "gl.xml" ? "gl" : "egl";
                using var stream = new MemoryStream(bytes);
                registries[b.Registry] = registry = Parse(XDocument.Load(stream), api);
            }
            files[b.Output] = Generate(b, registry, pin.Commit);
        }
        return files;
    }
}

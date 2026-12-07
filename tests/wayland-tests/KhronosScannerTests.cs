using System.Xml.Linq;
using Khronos = Bibui.KhronosScanner;

namespace Bibui.WaylandTests;

/// <summary>khronos-scanner: its C type map, its enums, a command from synthetic XML, and that the checked-in EGL and GL bindings are what it makes today.</summary>
internal static class KhronosScannerTests
{
    private const string Synthetic = """
        <registry>
          <enums><enum value="0x0DE1" name="GL_TEXTURE_2D"/><enum value="0xFFFFFFFF" name="GL_ALL"/>
                 <enum value="0x8000" name="GL_TWICE" api="gles2"/><enum value="0x1" name="GL_TWICE"/>
                 <enum value="EGL_CAST(EGLContext,0)" name="EGL_NO_CONTEXT"/></enums>
          <commands>
            <command><proto>void <name>glDeleteTextures</name></proto>
              <param><ptype>GLsizei</ptype> <name>n</name></param>
              <param>const <ptype>GLuint</ptype> *<name>textures</name></param></command>
            <command><proto>const <ptype>GLubyte</ptype> *<name>glGetString</name></proto>
              <param><ptype>GLenum</ptype> <name>name</name></param></command>
          </commands>
        </registry>
        """;

    public static void Register(Harness t)
    {
        t.Run("khronos-scanner: C types map to blittable C# types", () =>
        {
            Assert.Eq("uint*", Khronos.Scanner.CSharpType("const GLuint *"), "pointer to const");
            Assert.Eq("void*", Khronos.Scanner.CSharpType("const void *"), "void pointer");
            Assert.Eq("nint", Khronos.Scanner.CSharpType("EGLDisplay"), "a handle");
            Assert.Eq("byte*", Khronos.Scanner.CSharpType("const char *"), "a string");
            Assert.Throws<InvalidDataException>(() => Khronos.Scanner.CSharpType("GLhalf"));
        });

        t.Run("khronos-scanner: enums keep their spelling, casts become their handle type", () =>
        {
            Assert.Eq(("uint", "0x0DE1"), Khronos.Scanner.EnumValue("0x0DE1", "uint"), "a GL enum");
            Assert.Eq(("int", "unchecked((int)0xFFFFFFFF)"), Khronos.Scanner.EnumValue("0xFFFFFFFF", "int"), "too large for int");
            Assert.Eq(("nint", "0"), Khronos.Scanner.EnumValue("EGL_CAST(EGLContext,0)", "int"), "a handle cast");
        });

        t.Run("khronos-scanner: a command's prototype, and an enum defined per API", () =>
        {
            var r = Khronos.Scanner.Parse(XDocument.Parse(Synthetic), "gl");
            var del = r.Commands["glDeleteTextures"];
            Assert.Eq("void", del.Return.CType, "return");
            Assert.Eq("const GLuint *", del.Params[1].CType, "the type around the ptype");
            Assert.Eq("textures", del.Params[1].Name, "the name");
            Assert.Eq("const GLubyte *", r.Commands["glGetString"].Return.CType, "a pointer return");
            Assert.Eq("0x1", r.Enums["GL_TWICE"], "gles2's definition is not gl's");
            var b = new Khronos.Binding("x.xml", "x.g.cs", "N", "T", "internal", Khronos.Route.Loader, "", "uint",
                ["glDeleteTextures"], ["GL_TEXTURE_2D"]);
            var text = Khronos.Scanner.Generate(b, r, "abc");
            Assert.Contains(text, "Khronos commit abc");
            Assert.Contains(text, "internal delegate* unmanaged<int, uint*, void> glDeleteTextures;");
            Assert.Contains(text, "public const uint GL_TEXTURE_2D = 0x0DE1;");
            Assert.Contains(text, "if ((f.glDeleteTextures = (delegate* unmanaged<int, uint*, void>)Address(getProcAddress, \"glDeleteTextures\\0\"u8)) == null) return \"glDeleteTextures\";");
        });

        t.Run("khronos-scanner: SOURCE pins each registry by repository, path, commit and sha256", () =>
        {
            var pins = Khronos.Scanner.Pins(File.ReadAllText(Path.Combine(RepoRoot(), "tools", "khronos-scanner", "registry", "SOURCE")));
            Assert.Eq(2, pins.Count, "egl.xml and gl.xml");
            var gl = pins["gl.xml"];
            Assert.Eq("https://raw.githubusercontent.com/KhronosGroup/OpenGL-Registry/6af574a14089ccfee87efe230ebcdd8742859813/xml/gl.xml", gl.Url, "fetched at its commit");
            Assert.Eq(64, gl.Sha256.Length, "a sha256");
            Assert.Eq("", Khronos.Scanner.Mismatch(gl with { Sha256 = Khronos.Scanner.Sha256("abc"u8) }, "abc"u8), "the pinned bytes pass");
            Assert.Contains(Khronos.Scanner.Mismatch(gl, "abc"u8), "registry/SOURCE pins");
        });

        t.Run("khronos-scanner: the checked-in EGL and GL bindings are what the pinned registries and the lists make", () =>
        {
            // The registries are not in the repository; this runs where
            // `khronos-scanner fetch` has cached them (CI's bindings check does).
            string repo = RepoRoot(), registry = Path.Combine(repo, "tools", "khronos-scanner", "registry");
            string cache = Path.Combine(registry, ".cache");
            if (!File.Exists(Path.Combine(cache, "gl.xml")) || !File.Exists(Path.Combine(cache, "egl.xml")))
                throw new SkipException("the registries are not fetched (khronos-scanner fetch)");
            foreach (var (path, text) in Khronos.Scanner.GenerateAll(Khronos.Scanner.Pins(File.ReadAllText(Path.Combine(registry, "SOURCE"))), cache))
                Assert.True(File.ReadAllText(Path.Combine(repo, path)) == text, $"{path} is out of date: run `dotnet run --project tools/khronos-scanner -- generate`");
        });
    }

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "Directory.Build.props"))) return d.FullName;
        throw new SkipException("not run from inside the repository");
    }
}

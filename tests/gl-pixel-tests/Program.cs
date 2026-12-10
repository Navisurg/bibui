// The managed renderer is named here on purpose: it is what the GL renderer's pictures are compared with, obsolete (#164) but kept until it is removed.
#pragma warning disable CS0618
using System.Globalization;
using Bibui.Core;
using Bibui.Core.Draw;
using Bibui.Core.Imaging;
using Bibui.Core.Runtime;
using Bibui.Core.Runtime.Platform;
using Bibui.Core.Theming;
using Bibui.Gl;
using Bibui.Raster.Managed.Backend;
using BibuiBench;
using ComponentGallery;

namespace GlPixelTests;

/// <summary>
/// One scene: what is built, on a window of what size, in which theme. A
/// gallery page carries its state and the dropdown it opens; a hard case
/// carries its build. Made once, at the start.
/// </summary>
internal struct Scene
{
    public string Name;
    public int Width, Height;              // logical px
    public string Theme;
    public GalleryState? Gallery;          // a gallery page's state; null for a hard case
    public string? DropDown;               // the dropdown the gallery page opens, if any
    public Action<BibuiRuntime>? Build;    // a hard case's frame; null for a gallery page
}

/// <summary>
/// Local pixel tests of the GL renderer (#164). Every scene is built three
/// frames on a runtime of its own, then its last frame's draw list is drawn
/// twice: by the GL renderer into a framebuffer storing sRGB values as
/// written, on the Wayland platform's surfaceless EGL context on llvmpipe
/// (GlHarness, as the renderer's tests draw), and by the managed renderer into
/// CPU memory (FramePixels, as bibui-testing's screenshots draw). Each scene
/// writes the two pictures, a side-by-side of them and their difference, and a
/// line of the table. Nothing is judged here: a person, or Claude, looks at the
/// pictures.
///
/// <para>With <c>--checks</c>, it runs the layer and blur tests instead
/// (GlLayerTests.cs), each checked against what it should show, and exits
/// non-zero if one fails.</para>
/// </summary>
internal static class Program
{
    private const int Gap = 8;          // px of grey between the side-by-side's panels
    private const int Amplify = 8;      // the difference picture's gain

    private static int Main(string[] args)
    {
        // ── The command line ─────────────────────────────────────────────────
        if (args.Length > 0 && args[0] == "--checks") return Checks(args.Length > 1 ? args[1] : null);
        string? only = null, outDir = null;
        float scale = 1f;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--scene" when i + 1 < args.Length: only = args[++i]; break;
                case "--scale" when i + 1 < args.Length:
                    string v = args[++i];
                    if (v is not ("1" or "1.5" or "2")) return Usage($"--scale is 1, 1.5 or 2, not {v}");
                    scale = float.Parse(v, CultureInfo.InvariantCulture);
                    break;
                default:
                    if (args[i].StartsWith('-') || outDir is not null) return Usage($"unknown argument {args[i]}");
                    outDir = args[i];
                    break;
            }
        }
        outDir ??= Path.Combine("/tmp", "gl-pixel-tests", "scale-" + scale.ToString(CultureInfo.InvariantCulture));

        var scenes = Scenes();
        if (only is not null)
        {
            Scene? found = null;
            foreach (var s in scenes) if (s.Name == only) found = s;
            if (found is null)
            {
                Console.Error.WriteLine($"no scene {only}; the scenes are:");
                foreach (var s in scenes) Console.Error.WriteLine("  " + s.Name);
                return 2;
            }
            scenes = [found.Value];
        }

        // ── The two renderers ────────────────────────────────────────────────
        using var harness = GlHarness.Open(64, 64);
        if (harness is null)
        {
            Console.Error.WriteLine("no EGL with OpenGL ES 3.0 here: the GL renderer needs Mesa (README.md)");
            return 1;
        }
        using var gl = new GlRenderer(harness.Target);
        using var managed = new ManagedRenderer();
        // The texture page makes its textures on the first renderer it is
        // given and updates them on every one: see MirrorDemoTextures.
        (DemoTexture.SkiaGl, DemoTexture.SkiaCpu, DemoTexture.Managed, DemoTexture.Gl) = (null, null, managed, gl);
        MirrorDemoTextures(gl);

        Directory.CreateDirectory(outDir);
        Console.WriteLine($"{scenes.Count} scenes at scale {scale.ToString(CultureInfo.InvariantCulture)} into {outDir}");
        Console.WriteLine($"{"scene",-28} {"size",-11} {"ssim",7} {"differing",10} {"max",4}");
        var table = new System.Text.StringBuilder();
        table.AppendLine($"{"scene",-28} {"size",-11} {"ssim",7} {"differing",10} {"max",4}");
        var ssims = new double[scenes.Count];

        for (int index = 0; index < scenes.Count; index++)
        {
            var scene = scenes[index];
            // ── Build: three frames, as a window settles ─────────────────────
            var runtime = BibuiRuntime.Create();
            Bibui.Text.Fontconfig.UseColorEmoji(runtime.Fonts);
            runtime.SetTheme(ThemeRegistry.Load(scene.Theme));
            if (scene.DropDown is not null) runtime.OpenDropDown(scene.DropDown);
            var gallery = scene.Gallery is { } state ? new Gallery { State = state } : null;
            var window = new WindowFrame(WindowFrame.PhysicalSize(scene.Width, scale), WindowFrame.PhysicalSize(scene.Height, scale), scale, 60f);
            for (int i = 0; i < 3; i++)
            {
                runtime.BeginBuild(window);
                if (gallery is not null) GalleryShell.BuildGallery(runtime, gallery);
                else scene.Build!(runtime);
                runtime.EndBuild();
            }
            int w = window.Width, h = window.Height;

            // ── Draw: the same list by each renderer ─────────────────────────
            if (harness.Target.Width != w || harness.Target.Height != h) harness.Resize(w, h);
            gl.Draw(runtime.DrawList);
            var glRgba = harness.Read();
            var bgra = FramePixels.Bgra(runtime, managed.Draw, out _, out _);
            var managedRgba = RgbaFromPremultipliedBgra(bgra);

            // ── Compare and write ────────────────────────────────────────────
            double ssim = Compare.Ssim(glRgba, managedRgba, w, h, w * 4);
            var (share, most) = Compare.Differing(glRgba, managedRgba);
            ssims[index] = ssim;
            Write(Path.Combine(outDir, scene.Name + "-gl.png"), glRgba, w, h);
            Write(Path.Combine(outDir, scene.Name + "-managed.png"), managedRgba, w, h);
            Write(Path.Combine(outDir, scene.Name + "-side.png"), SideBySide(glRgba, managedRgba, w, h), 3 * w + 2 * Gap, h);
            string line = string.Create(CultureInfo.InvariantCulture,
                $"{scene.Name,-28} {$"{w}x{h}",-11} {ssim,7:0.0000} {100 * share,9:0.00}% {most,4}");
            Console.WriteLine(line);
            table.AppendLine(line);
        }

        // ── The scenes that differ most ──────────────────────────────────────
        if (scenes.Count > 1)
        {
            var order = new int[scenes.Count];
            for (int i = 0; i < order.Length; i++) order[i] = i;
            var keys = (double[])ssims.Clone();
            Array.Sort(keys, order);
            var lowest = new System.Text.StringBuilder();
            lowest.AppendLine().AppendLine("lowest SSIM:");
            for (int i = 0; i < Math.Min(10, order.Length); i++)
                lowest.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  {scenes[order[i]].Name,-28} {ssims[order[i]]:0.0000}"));
            Console.Write(lowest);
            table.Append(lowest);
        }
        File.WriteAllText(Path.Combine(outDir, "table.txt"), table.ToString());
        Console.WriteLine($"pictures and table.txt in {outDir}");
        return 0;
    }

    private static int Usage(string error)
    {
        Console.Error.WriteLine(error);
        Console.Error.WriteLine("usage: gl-pixel-tests [--scene NAME] [--scale 1|1.5|2] [OUT_DIR]");
        Console.Error.WriteLine("       gl-pixel-tests --checks [FILTER]");
        return 2;
    }

    // ── The checks ───────────────────────────────────────────────────────────

    /// <summary>The layer and blur tests (GlLayerTests.cs), or those whose name holds <paramref name="filter"/>: 0 when all pass.</summary>
    private static int Checks(string? filter)
    {
        int passed = 0, failed = 0;
        Console.WriteLine("The GL renderer's layers and blur, with no window");
        GlRendererTests.RegisterLayers((name, test) =>
        {
            if (filter is not null && !name.Contains(filter, StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                test();
                Console.WriteLine($"  [PASS] {name}");
                passed++;
            }
            catch (Exception e)
            {
                Console.WriteLine($"  [FAIL] {name}");
                Console.WriteLine($"         {e.Message}");
                failed++;
            }
        });
        Console.WriteLine($"Results: {passed} passed, {failed} failed");
        return failed == 0 ? 0 : 1;
    }

    // ── The scenes ───────────────────────────────────────────────────────────

    /// <summary>Every gallery page, at the gallery's own window size, then the hard cases (HardScenes.cs).</summary>
    private static List<Scene> Scenes()
    {
        var scenes = new List<Scene>();
        foreach (var (name, state, dropDown) in GalleryShell.Pages())
            scenes.Add(new Scene { Name = "gallery-" + name, Width = 1100, Height = 820, Theme = "bibui-dark", Gallery = state, DropDown = dropDown });
        HardScenes.Add(scenes);
        return scenes;
    }

    // NOTE: the gallery's texture page (DemoTexture) makes its three textures
    // on the first renderer it is given, the managed one here, and updates the
    // two Stream ones on every renderer. The GL renderer is given the same three
    // first, in the same order, so its handles are the managed renderer's: each
    // renderer's TextureTable counts from the same start. The Static one's
    // checker is DemoTexture's, copied, since the page keeps its pixels private.
    private static void MirrorDemoTextures(GlRenderer gl)
    {
        const int Size = 32;
        var checker = new byte[Size * Size * 4];
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                int i = (y * Size + x) * 4;
                bool dark = ((x / 4) + (y / 4)) % 2 == 0;
                (checker[i], checker[i + 1], checker[i + 2], checker[i + 3]) = dark ? ((byte)37, (byte)99, (byte)235, (byte)255) : ((byte)226, (byte)232, (byte)240, (byte)255);
            }
        gl.CreateTexture(TextureFormat.RGBA8, TextureKind.Static, Size, Size, checker);
        gl.CreateTexture(TextureFormat.RGBA8, TextureKind.Stream, Size, Size, []);
        gl.CreateTexture(TextureFormat.R8, TextureKind.Stream, Size, Size, []);
    }

    // ── Pictures ─────────────────────────────────────────────────────────────

    /// <summary>The managed renderer's BGRA, premultiplied, as RGBA with straight alpha: what the GL framebuffer reads back as.</summary>
    private static byte[] RgbaFromPremultipliedBgra(byte[] bgra)
    {
        var rgba = new byte[bgra.Length];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            int a = bgra[i + 3];
            if (a == 0) continue;
            rgba[i] = (byte)Math.Min(255, (bgra[i + 2] * 255 + a / 2) / a);
            rgba[i + 1] = (byte)Math.Min(255, (bgra[i + 1] * 255 + a / 2) / a);
            rgba[i + 2] = (byte)Math.Min(255, (bgra[i] * 255 + a / 2) / a);
            rgba[i + 3] = (byte)a;
        }
        return rgba;
    }

    /// <summary>GL, managed and their difference times <see cref="Amplify"/>, left to right, opaque, with grey between.</summary>
    private static byte[] SideBySide(byte[] gl, byte[] managed, int w, int h)
    {
        int width = 3 * w + 2 * Gap;
        var side = new byte[width * h * 4];
        side.AsSpan().Fill(128);
        for (int y = 0; y < h; y++)
        {
            gl.AsSpan(y * w * 4, w * 4).CopyTo(side.AsSpan(y * width * 4));
            managed.AsSpan(y * w * 4, w * 4).CopyTo(side.AsSpan((y * width + w + Gap) * 4));
            int at = (y * width + 2 * (w + Gap)) * 4;
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4, o = at + x * 4;
                for (int c = 0; c < 3; c++) side[o + c] = (byte)Math.Min(255, Math.Abs(gl[i + c] - managed[i + c]) * Amplify);
                side[o + 3] = 255;
            }
        }
        // The two pictures shown opaque, as a window shows them.
        for (int i = 3; i < side.Length; i += 4) side[i] = 255;
        return side;
    }

    private static void Write(string path, byte[] rgba, int w, int h) =>
        File.WriteAllBytes(path, Png.Encode(rgba, w, h, w * 4, ChannelOrder.Rgba, AlphaMode.Straight));
}

using System.Text;

namespace Bibui.Gl;

/// <summary>
/// The GL functions bibui calls, as function pointers asked of the context's
/// loader once (the generated half, <c>Generated/GlFunctions.g.cs</c>, lists
/// them; <c>tools/khronos-scanner</c> makes it from Khronos' <c>gl.xml</c>).
/// Its fields are internal: a caller holds the table and passes it to
/// <see cref="GlTextures"/>, which makes the calls. Valid while the context it
/// was loaded on lives, on the thread where that context is current. The zero
/// table has nothing loaded, and <see cref="GlTextures"/> does nothing with it
/// (<see cref="Loaded"/>).
/// </summary>
public unsafe partial struct GlFunctions
{
    /// <summary>
    /// The table, from <paramref name="target"/>'s loader. Throws, naming the
    /// function, when the context lacks one: a context bibui cannot draw with is
    /// found here, once, at the entry (rule C6).
    /// </summary>
    public static GlFunctions FromTarget(GlTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.GetProcAddress == 0) throw new ArgumentException("The GlTarget has no loader (GetProcAddress is 0).", nameof(target));
        var f = default(GlFunctions);
        var missing = Load(ref f, (delegate* unmanaged<byte*, nint>)target.GetProcAddress);
        if (missing.Length > 0) throw new InvalidOperationException($"The GL context has no {missing}.");
        return f;
    }

    /// <summary>
    /// Whether <paramref name="f"/> was loaded. A table comes only from
    /// <see cref="FromTarget"/>, whole, or is the zero table, so its first
    /// function says which.
    /// </summary>
    public static bool Loaded(in GlFunctions f) => f.glGenTextures != null;

    /// <summary>
    /// <paramref name="name"/>'s address from <paramref name="target"/>'s loader, 0
    /// when it has none: for a library that loads its own functions through the
    /// same loader (Skia's <c>GRGlInterface</c>).
    /// </summary>
    public static nint ProcAddress(GlTarget target, string name)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.GetProcAddress == 0 || name.Length > 255) return 0;
        Span<byte> utf8 = stackalloc byte[256 * 3 + 1];
        int n = Encoding.UTF8.GetBytes(name, utf8);
        utf8[n] = 0;
        fixed (byte* p = utf8) return ((delegate* unmanaged<byte*, nint>)target.GetProcAddress)(p);
    }
}

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Bibui.Stdlib;

namespace Bibui.Platform.Wayland.Protocol;

/// <summary>struct wl_message: one request or event, as libwayland marshals it.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WlMessage
{
    public byte* Name;
    public byte* Signature;
    public WlInterface** Types;
}

/// <summary>struct wl_interface: what libwayland reads to marshal and demarshal an object's messages.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WlInterface
{
    public byte* Name;
    public int Version;
    public int MethodCount;
    public WlMessage* Methods;
    public int EventCount;
    public WlMessage* Events;
}

/// <summary>union wl_argument — 8 bytes on LP64.</summary>
[StructLayout(LayoutKind.Explicit, Size = 8)]
internal struct WlArgument
{
    [FieldOffset(0)] public int I;
    [FieldOffset(0)] public uint U;
    [FieldOffset(0)] public int F;    // wl_fixed_t
    [FieldOffset(0)] public nint S;   // const char*
    [FieldOffset(0)] public nint O;   // struct wl_object* (a proxy), or NULL for a new_id
    [FieldOffset(0)] public nint A;   // struct wl_array*
    [FieldOffset(0)] public int H;    // fd
}

/// <summary>struct wl_array.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct WlArray
{
    public nuint Size;
    public nuint Alloc;
    public void* Data;

    /// <summary>The array's contents read as <typeparamref name="T"/>s (the XML says which).</summary>
    public readonly ReadOnlySpan<T> As<T>() where T : unmanaged =>
        Data == null ? default : new ReadOnlySpan<T>(Data, (int)(Size / (nuint)sizeof(T)));
}

/// <summary>wl_fixed_t: a signed 24.8 fixed-point number.</summary>
[StructLayout(LayoutKind.Sequential)]
internal readonly struct WlFixed(int raw)
{
    public readonly int Raw = raw;
    public double ToDouble() => Raw / 256.0;
    public static WlFixed FromDouble(double d) => new((int)Math.Round(d * 256.0));
    public override string ToString() => ToDouble().ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// A typed proxy: one generated struct per protocol interface, holding the
/// <c>wl_proxy*</c>. The static members let generic code (binding a global,
/// for one) reach the interface table without reflection.
/// </summary>
internal unsafe interface IWlProxy<TSelf> where TSelf : struct, IWlProxy<TSelf>
{
    /// <summary>The interface table libwayland marshals this object's messages with.</summary>
    static abstract WlInterface* Interface { get; }

    /// <summary>The highest version of the interface these bindings speak — the version in the XML.</summary>
    static abstract uint MaxVersion { get; }

    static abstract TSelf FromHandle(nint handle);

    nint Handle { get; }
}

/// <summary>UTF-8, NUL-terminated, in native memory: what a request's string argument is.</summary>
internal static unsafe class WlUtf8
{
    /// <summary>
    /// <paramref name="s"/> as NUL-terminated UTF-8 pushed on <paramref name="arena"/>,
    /// for a native call to take; empty for null, which <c>fixed</c> and a
    /// <c>LibraryImport</c> span both make a null pointer. A request pushes it
    /// on a scratch arena, so it is freed when the request's scope ends.
    /// </summary>
    public static Span<byte> Push(Arena arena, string? s)
    {
        if (s is null) return default;
        var bytes = arena.Push<byte>(Encoding.UTF8.GetByteCount(s) + 1); // zeroed: the last byte is the NUL
        Encoding.UTF8.GetBytes(s, bytes);
        return bytes;
    }

    /// <summary>An event's string argument, or null.</summary>
    public static string? Read(byte* p) => p == null ? null : Marshal.PtrToStringUTF8((nint)p);
}

/// <summary>
/// Builds the interface tables for protocols libwayland does not export.
/// Tables refer to each other in cycles (xdg_surface.get_popup takes an
/// xdg_surface), so each is allocated first and filled afterwards.
///
/// <para>Every table, message and name lives as long as the process, so they
/// are pushed on one arena that is never released (rule M4). They are made by
/// the static initialisers of <see cref="WaylandInterfaces"/>, which run once.</para>
/// </summary>
internal static unsafe class WlTables
{
    // 1 MiB of address space; the tables take a few tens of KiB, and only
    // those pages are committed.
    private static readonly Arena s_arena = Arena.Create(1 << 20);

    // The arena's memory never moves, so its address may be kept in a table.
    private static T* Pointer<T>(Span<T> span) where T : unmanaged => (T*)Unsafe.AsPointer(ref MemoryMarshal.GetReference(span));

    private static byte* Utf8(string s) => Pointer(WlUtf8.Push(s_arena, s));

    public static WlInterface* New() => Pointer(s_arena.Push<WlInterface>(1));

    /// <summary>
    /// An interface that is only ever an argument's type, from a protocol we do
    /// not bind. libwayland compares interfaces by name, so a name is enough.
    /// </summary>
    public static WlInterface* Stub(string name)
    {
        var i = New();
        i->Name = Utf8(name);
        return i;
    }

    public static void Define(WlInterface* i, string name, int version, WlMessage* methods, int methodCount,
                              WlMessage* events, int eventCount)
    {
        i->Name = Utf8(name);
        i->Version = version;
        i->MethodCount = methodCount;
        i->Methods = methods;
        i->EventCount = eventCount;
        i->Events = events;
    }

    public static WlMessage* Messages(int count) => count == 0 ? null : Pointer(s_arena.Push<WlMessage>(count));

    public static void Message(WlMessage* m, string name, string signature, params ReadOnlySpan<nint> types)
    {
        m->Name = Utf8(name);
        m->Signature = Utf8(signature);
        var t = s_arena.Push<nint>(Math.Max(types.Length, 1));
        types.CopyTo(t);
        m->Types = (WlInterface**)Pointer(t);
    }

    /// <summary>
    /// One line per message, the format tools/wayland-scanner/check_tables.py
    /// derives from the XML: name, version, counts, then each message's
    /// signature and argument types.
    /// </summary>
    public static List<string> Dump(WlInterface* i)
    {
        var lines = new List<string> { $"interface {WlUtf8.Read(i->Name)} v{i->Version} methods={i->MethodCount} events={i->EventCount}" };
        for (int m = 0; m < i->MethodCount; m++) lines.Add("  r " + DumpMessage(&i->Methods[m]));
        for (int e = 0; e < i->EventCount; e++) lines.Add("  e " + DumpMessage(&i->Events[e]));
        return lines;
    }

    private static string DumpMessage(WlMessage* m)
    {
        var sig = WlUtf8.Read(m->Signature)!;
        int argc = 0;
        foreach (var c in sig) if (c != '?' && !char.IsAsciiDigit(c)) argc++;
        var types = new List<string>();
        for (int t = 0; t < argc; t++)
            types.Add(m->Types == null || m->Types[t] == null ? "-" : WlUtf8.Read(m->Types[t]->Name)!);
        return $"{WlUtf8.Read(m->Name)} '{sig}' [{string.Join(",", types)}]";
    }
}

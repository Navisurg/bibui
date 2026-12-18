using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Bibui.Stdlib;

namespace Bibui.Platform.Wayland;

/// <summary>Which Wayland object a <see cref="WaylandUserData"/> node stands for. The zero value is none.</summary>
internal enum UserDataKind
{
    None,
    Output,
    Offer,
    Source,
}

/// <summary>A mime type as an offer spelled it: room for the longest of <see cref="SelectionOffers.TextMimes"/>.</summary>
[InlineArray(32)]
internal struct MimeBytes
{
    private byte _byte;
}

/// <summary>The fds of sends our source has been asked for and the loop has not taken yet.</summary>
[InlineArray(WaylandUserData.PendingSends)]
internal struct PendingFds
{
    private int _fd;
}

/// <summary>
/// A Wayland object the platform tracks: an output, an offer or our data
/// source, one fat node with a <see cref="Kind"/> (rule C3). An object's
/// listener data is its node's address, so nodes are native memory that never
/// moves, linked by index.
///
/// <para><b>Where they live.</b> On the window's node arena, which holds only
/// them, slot 0 the nil node. A part takes a node from its own free list or
/// pushes one; the arena stays at its high-water mark until the window
/// releases it.</para>
///
/// <para><b>Who writes what.</b> A node's own callbacks write only what
/// happened into it (<i>callback</i>); the loop and its dispatch's registry and
/// data device callbacks do the rest (<i>loop</i>). All on the loop's thread.
/// Payload-free events are generation pairs, never cleared; events with a
/// payload wait in the node until the loop takes them.</para>
/// </summary>
internal struct WaylandUserData : IDllNode<WaylandUserData>
{
    /// <summary>How many sends wait in a source's node; the loop takes them after each dispatch.</summary>
    public const int PendingSends = 8;

    // ── Every kind (loop) ──
    public int Next, Prev;
    public UserDataKind Kind;
    public nint Proxy; // the wl_output, wl_data_offer or wl_data_source

    // ── Output ──
    public uint Name;          // loop: the registry's, which a global's removal names
    public int Scale;          // callback: wl_output.scale; 0 until said
    public int RefreshMilliHz; // callback: wl_output.mode (the current one); 0 until said
    public uint EnterGen;      // callback: wl_surface.enter names it
    public uint LeaveGen;      // callback: wl_surface.leave names it. The surface is on it while the two differ.

    // ── Offer ──
    public int MimeLength;     // callback: wl_data_offer.offer, the best text mime so far (0: none)
    public MimeBytes Mime;     // callback: as the offer spelled it
    public Arena Mimes;        // loop: made with the node, released when it dies.
                               // callback: every type the offer lists, in order, each NUL-ended

    // ── Source ──
    public uint CancelledGen;  // callback: wl_data_source.cancelled
    public uint SendsQueued;   // callback: wl_data_source.send puts its fd at SendFds[SendsQueued % PendingSends]
    public uint SendsTaken;    // loop: takes SendFds[SendsTaken % PendingSends] until it catches up
    public PendingFds SendFds;

    /// <summary>The nodes on <paramref name="arena"/>, nil first. A push does not grow a span taken before it.</summary>
    public static Span<WaylandUserData> Nodes(Arena arena) => MemoryMarshal.Cast<byte, WaylandUserData>(arena.Span(arena.BytesSince(0)));

    public static ref int NextOf(ref WaylandUserData node) => ref node.Next;
    public static ref int PrevOf(ref WaylandUserData node) => ref node.Prev;
}

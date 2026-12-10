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
/// source. One fat node with a <see cref="Kind"/> and the fields each
/// kind uses (rule C3). A struct linked by index (rules C4 and M5): an
/// object's listener data is its node's address, so the nodes are native
/// memory that never moves.
///
/// <para><b>Where they live.</b> On the window's node arena, a plain
/// <see cref="Arena"/> that holds nothing but these nodes, from connecting to
/// <c>Dispose</c>: slot 0 is the nil node, pushed first, and the rest follow
/// one after another, so an index is a slot (<see cref="Nodes"/>). A part
/// takes a node where it needs one: the first of its own free list, or else
/// one pushed at the end of the arena. A freed node goes on that part's free
/// list (the scale's outputs, the clipboard's offers and source), and the
/// arena stays at its high-water mark until the window releases it.</para>
///
/// <para><b>Who writes what.</b> A node's own callbacks write only into it,
/// and only what happened (marked <i>callback</i> below). The loop, and the
/// registry's and data device's callbacks, which run inside its dispatch and
/// are the window's and the clipboard's own, make and free nodes, move them
/// between lists and write the rest (<i>loop</i>). Nothing in a node points
/// back to a store or to the window. Everything runs on the loop's thread,
/// so no field needs an atomic.</para>
///
/// <para><b>Events with no payload are generations</b>, each written by one
/// side: a pair differs while the thing is so. An event that happens twice
/// before the loop looks loses nothing, and nothing is ever cleared.
/// <b>Events with a payload</b> wait in the node until the loop takes
/// them.</para>
/// </summary>
internal struct WaylandUserData : IDllNode<WaylandUserData>
{
    /// <summary>How many sends wait in a source's node for the loop; the loop takes them after each dispatch.</summary>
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

    // ── Source ──
    public uint CancelledGen;  // callback: wl_data_source.cancelled
    public uint SendsQueued;   // callback: wl_data_source.send puts its fd at SendFds[SendsQueued % PendingSends]
    public uint SendsTaken;    // loop: takes SendFds[SendsTaken % PendingSends] until it catches up
    public PendingFds SendFds;

    /// <summary>
    /// The nodes on <paramref name="arena"/>, which holds only them, the nil
    /// node first; empty for the zero arena (no connection). Pushing a node
    /// grows the arena, not a span taken before it: take it again after.
    /// </summary>
    public static Span<WaylandUserData> Nodes(Arena arena) => MemoryMarshal.Cast<byte, WaylandUserData>(arena.Span(arena.BytesSince(0)));

    public static ref int NextOf(ref WaylandUserData node) => ref node.Next;
    public static ref int PrevOf(ref WaylandUserData node) => ref node.Prev;
}

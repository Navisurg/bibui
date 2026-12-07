using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Bibui.Platform.Wayland.Protocol;
using Bibui.Stdlib;

namespace Bibui.Platform.Wayland;

/// <summary>A mime type as an offer spelled it: room for the longest of <see cref="SelectionOffers.TextMimes"/>.</summary>
[InlineArray(32)]
internal struct MimeBytes
{
    private byte _byte;
}

/// <summary>
/// An offer the compositor introduced on our data device: its proxy, and the
/// best text mime type it has listed so far, as it spelled it (length 0:
/// none). How good that is, is where it stands in
/// <see cref="SelectionOffers.TextMimes"/>. A node of
/// <see cref="SelectionOffers"/>; which of its lists it is on is its state.
/// </summary>
internal struct SelectionOffer : IDllNode<SelectionOffer>
{
    public int Next, Prev;

    public nint Handle;

    public int MimeLength;
    public MimeBytes Mime;

    public static ref int NextOf(ref SelectionOffer node) => ref node.Next;
    public static ref int PrevOf(ref SelectionOffer node) => ref node.Prev;

    /// <summary>The mime type to paste it as, as the offer spelled it; empty while it lists no text.</summary>
    public static ReadOnlySpan<byte> PasteMime(ref SelectionOffer offer) => ((ReadOnlySpan<byte>)offer.Mime)[..offer.MimeLength];
}

[InlineArray(SelectionOffers.Capacity)]
internal struct OfferNodes
{
    private SelectionOffer _node;
}

/// <summary>
/// The offers the compositor has introduced on our data device, and which is
/// the selection now: struct nodes in the store itself, on the window's arena,
/// each offer's listener data its node's <see cref="ListenerData"/> record. An
/// offer is on the <b>alive</b> list from <c>data_offer</c> until it is
/// superseded, then on <b>dead</b> until the clipboard destroys it, then
/// <b>unused</b>, to be reused. Pure bookkeeping: destroying is the caller's.
///
/// <para>The protocol introduces an offer (<c>data_offer</c>), lists its mime
/// types (<c>offer</c>), then names it the selection or a drag's
/// (<c>selection</c>, <c>enter</c>). A new selection supersedes every offer
/// but the drag's; a drag's offer lives until <c>leave</c> or the next
/// <c>enter</c>.</para>
/// </summary>
internal unsafe struct SelectionOffers
{
    /// <summary>
    /// Room for 255 offers alive at once. Alive are the selection's, a drag's,
    /// and any introduced but not yet named, which the next selection or
    /// enter supersedes: a handful. Past that an offer is destroyed as it is
    /// introduced.
    /// </summary>
    public const int Capacity = 256;

    /// <summary>The mime types we paste, best first. Matched without regard to case.</summary>
    public static readonly string[] TextMimes = ["text/plain;charset=utf-8", "UTF8_STRING", "text/plain"];

    public int AliveFirst, AliveLast;
    public int Dead;
    public int Unused;

    /// <summary>The selection's offer; 0 when the selection is empty, which names the nil node: no mime, nothing to paste.</summary>
    public int Current;

    /// <summary>The drag-and-drop offer; 0 for none. Never pasted from.</summary>
    public int Drag;

    public OfferNodes Nodes;

    /// <summary>One per node, beside the store on its arena: an introduced offer's listener data.</summary>
    public ListenerData* Listeners;

    public static SelectionOffers* Push(Arena arena)
    {
        var offers = ListenerData.PushStore<SelectionOffers>(arena);
        offers->Listeners = ListenerData.Push(arena, offers, Capacity);
        Span<SelectionOffer> nodes = offers->Nodes;
        for (int i = Capacity - 1; i > 0; i--) Sll.Push(nodes, ref offers->Unused, i);
        return offers;
    }

    /// <summary>A node for a new offer, alive; 0 when there is no room.</summary>
    public static int Introduced(ref SelectionOffers o, nint handle)
    {
        Span<SelectionOffer> nodes = o.Nodes;
        int offer = Sll.Pop(nodes, ref o.Unused);
        if (offer == 0) return 0;
        nodes[offer] = new SelectionOffer { Handle = handle };
        Dll.PushBack(nodes, ref o.AliveFirst, ref o.AliveLast, offer);
        return offer;
    }

    /// <summary>Where <paramref name="mime"/> stands among <see cref="TextMimes"/>, best first; their count for any other type, empty included.</summary>
    public static int TextMimeRank(ReadOnlySpan<byte> mime)
    {
        for (int rank = 0; rank < TextMimes.Length; rank++)
            if (Ascii.EqualsIgnoreCase(mime, TextMimes[rank])) return rank;
        return TextMimes.Length;
    }

    /// <summary>The offer lists <paramref name="mime"/>: kept when it is a text type better than the best so far.</summary>
    public static void MimeOffered(ref SelectionOffer offer, ReadOnlySpan<byte> mime)
    {
        if (TextMimeRank(mime) >= TextMimeRank(SelectionOffer.PasteMime(ref offer))) return;
        mime.CopyTo(offer.Mime); // a text mime fits: it is one of TextMimes, in another case
        offer.MimeLength = mime.Length;
    }

    /// <summary>The selection is now <paramref name="offer"/> (0: empty). Every other alive offer but the drag's dies.</summary>
    public static void Selection(ref SelectionOffers o, int offer)
    {
        foreach (int i in Sll.Each<SelectionOffer>(o.Nodes, o.AliveFirst))
            if (i != offer && i != o.Drag) Die(ref o, i);
        o.Current = offer;
    }

    /// <summary>A drag entered with <paramref name="offer"/>: the last drag's offer dies.</summary>
    public static void Enter(ref SelectionOffers o, int offer)
    {
        Leave(ref o);
        o.Drag = offer;
    }

    /// <summary>The drag left: its offer dies, unless it is the selection too.</summary>
    public static void Leave(ref SelectionOffers o)
    {
        if (o.Drag != 0 && o.Drag != o.Current) Die(ref o, o.Drag);
        o.Drag = 0;
    }

    public static void Clear(ref SelectionOffers o)
    {
        while (o.AliveFirst != 0) Die(ref o, o.AliveFirst);
        o.Current = o.Drag = 0;
    }

    private static void Die(ref SelectionOffers o, int offer)
    {
        Span<SelectionOffer> nodes = o.Nodes;
        Dll.Remove(nodes, ref o.AliveFirst, ref o.AliveLast, offer);
        Sll.Push(nodes, ref o.Dead, offer);
    }
}

/// <summary>
/// The text we copied, and how the session holds it. Default: we hold none.
/// </summary>
internal struct OwnSelection
{
    /// <summary>
    /// The text in UTF-8: everything pushed on this arena, which holds nothing
    /// else; default when we hold none. The one form kept: on Wayland the
    /// copying client serves every <c>send</c> itself, and a paste of our own
    /// selection decodes it. Whose it is follows from <see cref="Source"/>:
    /// with a source it was handed to the worker as it was made, and the
    /// clipboard only reads it until it lets go; without one it is the
    /// clipboard's to release.
    /// </summary>
    public Arena Text;

    /// <summary>The wl_data_source serving it; 0 while it is kept in-process (no serial, or no device).</summary>
    public nint Source;

    public static bool Holds(in OwnSelection own) => !own.Text.Is(default);

    public static ReadOnlySpan<byte> Bytes(in OwnSelection own) => own.Text.Span(own.Text.BytesSince(0));
}

/// <summary>What a paste does: return our own text, receive an offer's, or nothing.</summary>
internal enum PasteKind
{
    Nothing,
    Own,
    Receive,
}

/// <summary>A paste, decided by <see cref="WaylandClipboard.PasteFromState"/>.</summary>
internal struct Paste
{
    public PasteKind Kind;

    /// <summary>Receive: the offer, and the mime type to ask it for, as it spelled it.</summary>
    public nint Offer;
    public string Mime;
}

/// <summary>
/// The session clipboard, through wl_data_device_manager and wl_data_device.
/// Its state is data (<see cref="Offers"/>, <see cref="Own"/>); what a paste,
/// copy, send or selection change does is decided from it by the static
/// functions below, and carried out against the protocol by the thin steps
/// after them.
///
/// <list type="bullet">
/// <item><b>Copy</b> puts the text's bytes on an arena of their own, and, with
/// a device and an input serial to quote (which the caller passes), creates a
/// wl_data_source offering <see cref="SelectionOffers.TextMimes"/>, sets it as
/// the selection and hands the text to the window's worker. Each <c>send</c>
/// is handed to the worker as its fd (<see cref="WaylandWorker"/>), which
/// writes it without blocking, so a slow or absent reader never touches the
/// frame loop.</item>
/// <item><b>Paste</b> of another client's text: <see cref="BeginReceive"/>
/// asks the selection's offer to write into a pipe, which the window reads
/// onto <see cref="Arena"/> with <see cref="PasteTimeout"/>, dispatching its
/// display between waits. The API is synchronous; this is the bound.</item>
/// <item><b>The seat</b> is input's: the data device is made on it once both
/// it and the manager are bound (<see cref="MakeDevice"/>), and goes with it
/// (<see cref="DropDevice"/>).</item>
/// <item><b>Our own selection</b>: while we hold text, paste decodes it without
/// asking the compositor — no round trip through ourselves.
/// <c>cancelled</c> (another client copied) ends that.</item>
/// <item><b>No serial yet</b>: copy cannot set the session's selection without
/// one, so the text stays in-process — pasted inside the app until the
/// session's selection next changes.</item>
/// </list>
///
/// <para>Primary selection (middle-click) is not here; see the follow-up on
/// the board. Drag-and-drop offers are tracked only to be destroyed.</para>
/// </summary>
internal sealed unsafe class WaylandClipboard
{
    /// <summary>How long a paste waits for another client's text.</summary>
    public static readonly TimeSpan PasteTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Where a paste's bytes are read to, one run, until they are a string:
    /// the clipboard's own, so nothing else pushes onto it during a read. Made
    /// by the first paste of a frame, with room for the largest
    /// (<see cref="ClipboardPipe.DefaultMaxBytes"/>), and released as the next
    /// frame begins (<see cref="BeginFrame"/>), so a window that does not paste
    /// holds none, and a big paste's pages go with it. The zero arena between.
    /// </summary>
    public Arena Arena;

    /// <summary>The offers, on the window's arena: set by the window when it connects, null without a connection.</summary>
    public SelectionOffers* Offers;

    /// <summary>The window's worker, which serves sends: set by the window when it connects, null without a connection.</summary>
    public WaylandWorker? Worker;

    /// <summary>Ours: written by copy, cancelled, a selection change and teardown; read by paste and send.</summary>
    public OwnSelection Own;

    // The live protocol objects: the manager, and the data device on input's seat.
    private WlDataDeviceManager _manager;
    private WlDataDevice _device;

    /// <summary>Listener data naming this part, for its device and sources: the window's handle to it (<see cref="PartHandles"/>), set before it binds.</summary>
    public void* Data;

    /// <summary>True once a data device exists to copy and paste through.</summary>
    public bool HasDevice => !_device.IsNull;

    /// <summary>The selection's offer; the nil node's zero value when there is none, or no connection.</summary>
    public SelectionOffer Selection => Offers == null ? default : ((Span<SelectionOffer>)Offers->Nodes)[Offers->Current];

    /// <summary>A frame begins: the last frame's pastes are strings by now, and their arena goes.</summary>
    public void BeginFrame()
    {
        Arena.Release();
        Arena = default;
    }

    // ── Decisions: the clipboard's data → what to do ────────────────────────

    /// <summary>What a paste does now: our own text while we hold one; else the selection's best text mime, when there is a device to receive through.</summary>
    public static Paste PasteFromState(in OwnSelection own, bool hasDevice, SelectionOffer selection)
    {
        if (OwnSelection.Holds(own)) return new Paste { Kind = PasteKind.Own, Mime = "" };
        if (!hasDevice || selection.MimeLength == 0) return new Paste { Mime = "" };
        return new Paste { Kind = PasteKind.Receive, Offer = selection.Handle, Mime = Encoding.UTF8.GetString(SelectionOffer.PasteMime(ref selection)) };
    }

    /// <summary>Whether <paramref name="source"/> serves our text now: a <c>send</c> for it is written, a <c>cancelled</c> for it ends our selection.</summary>
    public static bool IsOurs(in OwnSelection own, nint source) => source != 0 && source == own.Source;

    /// <summary>The session's selection changed: text kept in-process gives way to it; text the session holds as ours stands.</summary>
    public static OwnSelection OwnFromSelectionChange(OwnSelection own) => own.Source != 0 ? own : default;

    /// <summary>A source was cancelled: when it is ours, another client took the selection, and we hold nothing.</summary>
    public static OwnSelection OwnFromCancelled(OwnSelection own, nint source) => IsOurs(own, source) ? default : own;

    /// <summary>Clipboard bytes as text: UTF-8, every mime we paste or offer; invalid sequences become U+FFFD.</summary>
    public static string TextFromUtf8(ReadOnlySpan<byte> utf8) => Encoding.UTF8.GetString(utf8);

    // ── Carrying them out ────────────────────────────────────────────────────

    /// <summary>
    /// Takes the selection with <paramref name="text"/>, quoting
    /// <paramref name="serial"/>, the latest input event's (0 before any: the
    /// text stays in-process, as it does without a device, and when the
    /// worker's queue is full). The caller flushes the display.
    /// </summary>
    public void SetText(ReadOnlySpan<char> text, uint serial)
    {
        try
        {
            Disown();
            int length = Encoding.UTF8.GetByteCount(text);
            var bytes = Arena.Create((nuint)length);
            Encoding.UTF8.GetBytes(text, bytes.Push<byte>(length));
            Own = new OwnSelection { Text = bytes };

            if (!HasDevice || serial == 0 || Worker is null) return;
            var source = _manager.CreateDataSource();
            source.AddListener(SourceListener, Data);
            foreach (var m in SelectionOffers.TextMimes) source.Offer(m);
            _device.SetSelection(source, serial);
            // From here the text is the worker's; a full queue keeps it in-process.
            if (!WaylandWorker.Push(Worker, new Work { Kind = WorkKind.Text, Text = bytes })) source.Destroy();
            else Own.Source = source.Handle;
        }
        catch (Exception e)
        {
            Debug.WriteLine($"bibui: clipboard write failed: {e.Message}");
        }
    }

    /// <summary>
    /// We let go of our text (a newer copy, a cancel, the selection moving on,
    /// teardown): a source's text is the worker's, told it is no longer
    /// current; an in-process one is released here.
    /// </summary>
    public void Disown()
    {
        if (Own.Source != 0)
        {
            new WlDataSource(Own.Source).Destroy();
            // A full queue: the worker keeps the text until the next one replaces it.
            WaylandWorker.Push(Worker!, new Work { Kind = WorkKind.Text });
        }
        else Own.Text.Release();
        Own = default;
    }

    /// <summary>
    /// Carries out a <see cref="PasteKind.Receive"/>: asks the offer to write
    /// into a pipe of ours, and begins reading it onto <see cref="Arena"/>. The
    /// caller reads it to the end and closes its fd; -1 when no pipe could be made.
    /// </summary>
    public PipeRead BeginReceive(in Paste paste)
    {
        if (Arena.Capacity == 0) Arena = Arena.Create(ClipboardPipe.DefaultMaxBytes);
        if (!ClipboardPipe.TryCreate(out int readFd, out int writeFd)) return new PipeRead { Fd = -1 };
        try { new WlDataOffer(paste.Offer).Receive(paste.Mime, writeFd); }
        catch
        {
            ClipboardPipe.Close(readFd);
            throw;
        }
        // libwayland took a duplicate as it marshalled the request; ours must
        // close, or the read never sees end of file.
        finally { ClipboardPipe.Close(writeFd); }
        return ClipboardPipe.BeginRead(readFd, Arena, PasteTimeout, (int)(Arena.Capacity - Arena.Pos));
    }

    // ── Events (the listeners below) ─────────────────────────────────────────

    internal void OnSelection(int offer)
    {
        SelectionOffers.Selection(ref *Offers, offer);
        DestroyDeadOffers();
        if (!OwnSelection.Holds(OwnFromSelectionChange(Own))) Disown();
    }

    internal void OnEnter(int offer)
    {
        SelectionOffers.Enter(ref *Offers, offer);
        DestroyDeadOffers();
    }

    internal void OnLeave()
    {
        SelectionOffers.Leave(ref *Offers);
        DestroyDeadOffers();
    }

    private void DestroyDeadOffers()
    {
        Span<SelectionOffer> nodes = Offers->Nodes;
        for (int dead; (dead = Sll.Pop(nodes, ref Offers->Dead)) != 0;)
        {
            new WlDataOffer(nodes[dead].Handle).Destroy();
            Sll.Push(nodes, ref Offers->Unused, dead);
        }
    }

    /// <summary>
    /// A reader wants our text in <paramref name="fd"/>, which is ours to
    /// close: handed to the worker when <paramref name="source"/> serves our
    /// text now, and closed at once when it does not or the worker's queue is
    /// full (the reader gets nothing).
    /// </summary>
    internal void OnSend(nint source, int fd)
    {
        if (!IsOurs(Own, source) || !WaylandWorker.Push(Worker!, new Work { Kind = WorkKind.Send, Fd = fd })) ClipboardPipe.Close(fd);
    }

    /// <summary>A source of ours was cancelled: done with, whether or not it is still the one we hold.</summary>
    internal void OnCancelled(nint source)
    {
        if (IsOurs(Own, source)) Disown();
        else new WlDataSource(source).Destroy();
    }

    // ── Globals ──────────────────────────────────────────────────────────────

    /// <summary>Binds wl_data_device_manager; true when <paramref name="iface"/> was it.</summary>
    public bool TryBind(WlRegistry registry, uint name, string iface, uint version)
    {
        if (iface != WlDataDeviceManager.InterfaceName || !_manager.IsNull) return false;
        // 3: the drag actions; nothing here needs 4's release.
        _manager = registry.Bind<WlDataDeviceManager>(name, Math.Min(version, 3u));
        return true;
    }

    /// <summary>Makes the data device on <paramref name="seat"/> (input's), once there is a manager and none is made yet.</summary>
    public void MakeDevice(WlSeat seat)
    {
        if (_manager.IsNull || seat.IsNull || !_device.IsNull) return;
        _device = _manager.GetDataDevice(seat);
        _device.AddListener(DeviceListener, Data);
    }

    /// <summary>The seat is going: every offer and source goes, and the device; the manager stays for the next seat.</summary>
    public void DropDevice()
    {
        if (Offers != null)
        {
            SelectionOffers.Clear(ref *Offers);
            DestroyDeadOffers();
        }
        Disown();
        if (_device.IsNull) return;
        if (_device.Version >= WlDataDevice.ReleaseSince) _device.Release();
        else _device.DestroyProxy();
        _device = default;
    }

    /// <summary>Destroys every offer, source and object it made; copes with having made nothing. Before input releases the seat.</summary>
    public void Destroy()
    {
        DropDevice();
        if (!_manager.IsNull) _manager.DestroyProxy();
        _manager = default;
    }

    // ── Listeners ────────────────────────────────────────────────────────────
    // The device's and the sources' data is a GCHandle to the clipboard; an
    // offer's names its node. The listeners queue nothing for the runtime:
    // they update the bookkeeping and hand sends to the worker, which is all
    // the protocol needs of them.

    private static WaylandClipboard Of(void* data) => (WaylandClipboard)GCHandle.FromIntPtr((nint)data).Target!;

    private static readonly WlDataDevice.Listener* DeviceListener = WlDataDevice.Listener.Create(new()
    {
        DataOffer = &OnDeviceDataOffer, Enter = &OnDeviceEnter, Leave = &OnDeviceLeave, Selection = &OnDeviceSelection,
    });
    private static readonly WlDataOffer.Listener* OfferListener = WlDataOffer.Listener.Create(new() { Offer = &OnOfferOffer });
    private static readonly WlDataSource.Listener* SourceListener =
        WlDataSource.Listener.Create(new() { Send = &OnSourceSend, Cancelled = &OnSourceCancelled });

    // The node an offer's events name: its listener's data. 0 for a null
    // offer (an empty selection), and for one never introduced, which is not ours to read.
    private static int OfferOf(WlDataOffer offer) =>
        offer.IsNull ? 0 : ListenerData.IndexOf(WaylandNative.wl_proxy_get_user_data(offer.Handle));

    // A failure here is the clipboard's alone: it is traced, not thrown into
    // libwayland. The bodies are static lambdas given their arguments, so
    // nothing is allocated per event.
    private static void Guard<T>(void* data, T args, Action<WaylandClipboard, T> body)
    {
        try { body(Of(data), args); }
        catch (Exception e) { Debug.WriteLine($"bibui: clipboard event failed: {e}"); }
    }

    // An offer is listened on at once, with its node as the data: its mime
    // types follow straight after. With no room for it, it is destroyed unread.
    [UnmanagedCallersOnly]
    private static void OnDeviceDataOffer(void* data, WlDataDevice device, WlDataOffer offer) =>
        Guard(data, offer, static (c, offer) =>
        {
            int node = SelectionOffers.Introduced(ref *c.Offers, offer.Handle);
            if (node == 0) offer.Destroy();
            else offer.AddListener(OfferListener, &c.Offers->Listeners[node]);
        });

    // Its data is the offer's node, not the clipboard; nothing here throws.
    [UnmanagedCallersOnly]
    private static void OnOfferOffer(void* data, WlDataOffer offer, byte* mime) =>
        SelectionOffers.MimeOffered(
            ref ((Span<SelectionOffer>)ListenerData.StoreOf<SelectionOffers>(data)->Nodes)[ListenerData.IndexOf(data)],
            MemoryMarshal.CreateReadOnlySpanFromNullTerminated(mime));

    [UnmanagedCallersOnly]
    private static void OnDeviceSelection(void* data, WlDataDevice device, WlDataOffer offer) =>
        Guard(data, OfferOf(offer), static (c, offer) => c.OnSelection(offer));

    [UnmanagedCallersOnly]
    private static void OnDeviceEnter(void* data, WlDataDevice device, uint serial, WlSurface surface, WlFixed x, WlFixed y, WlDataOffer offer) =>
        Guard(data, OfferOf(offer), static (c, offer) => c.OnEnter(offer));

    [UnmanagedCallersOnly]
    private static void OnDeviceLeave(void* data, WlDataDevice device) => Guard(data, 0, static (c, _) => c.OnLeave());

    // The fd is ours: OnSend hands it to the worker or closes it; on a failure it is closed here.
    [UnmanagedCallersOnly]
    private static void OnSourceSend(void* data, WlDataSource source, byte* mime, int fd)
    {
        try { Of(data).OnSend(source.Handle, fd); }
        catch (Exception e)
        {
            Debug.WriteLine($"bibui: clipboard send failed: {e}");
            ClipboardPipe.Close(fd);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnSourceCancelled(void* data, WlDataSource source) =>
        Guard(data, source.Handle, static (c, source) => c.OnCancelled(source));
}

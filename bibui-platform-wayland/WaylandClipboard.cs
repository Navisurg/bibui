using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Bibui.Platform.Wayland.Protocol;
using Bibui.Stdlib;

namespace Bibui.Platform.Wayland;

/// <summary>
/// An offer the compositor introduced on our data device: its proxy, and the
/// best text mime type it has listed so far (empty: none). How good that is,
/// is where it stands in <see cref="SelectionOffers.TextMimes"/>. A node of
/// <see cref="SelectionOffers"/>; which of its lists it is on is its state.
/// </summary>
internal sealed class SelectionOffer : IDllClassNode<SelectionOffer>
{
    public SelectionOffer? Next { get; set; }
    public SelectionOffer? Prev { get; set; }

    public nint Handle;

    /// <summary>The mime type to paste it as, as the offer spelled it; empty while it lists no text.</summary>
    public string PasteMime = "";

    // The listener's data, so the offer's events name the node. Freed with the clipboard.
    public GCHandle Self;
}

/// <summary>
/// The offers the compositor has introduced on our data device, and which is
/// the selection now. An offer is on the <b>alive</b> list from
/// <c>data_offer</c> until it is superseded, then on <b>dead</b> until the
/// clipboard destroys it, then <b>unused</b>, to be reused. Pure bookkeeping:
/// destroying is the caller's.
///
/// <para>The protocol introduces an offer (<c>data_offer</c>), lists its mime
/// types (<c>offer</c>), then names it the selection or a drag's
/// (<c>selection</c>, <c>enter</c>). A new selection supersedes every offer
/// but the drag's; a drag's offer lives until <c>leave</c> or the next
/// <c>enter</c>.</para>
/// </summary>
internal sealed class SelectionOffers
{
    /// <summary>The mime types we paste, best first. Matched without regard to case.</summary>
    public static readonly string[] TextMimes = ["text/plain;charset=utf-8", "UTF8_STRING", "text/plain"];

    public SelectionOffer? AliveFirst, AliveLast;
    public SelectionOffer? Dead;
    public SelectionOffer? Unused;

    /// <summary>The selection's offer, or null when the selection is empty.</summary>
    public SelectionOffer? Current;

    /// <summary>The drag-and-drop offer, or null. Never pasted from.</summary>
    public SelectionOffer? Drag;

    public SelectionOffer Introduced(nint handle)
    {
        var offer = Sll.NodeFromFreeList(ref Unused);
        offer.Handle = handle;
        offer.PasteMime = "";
        Dll.PushBack(ref AliveFirst, ref AliveLast, offer);
        return offer;
    }

    /// <summary>Where <paramref name="mime"/> stands among <see cref="TextMimes"/>, best first; their count for any other type, empty included.</summary>
    public static int TextMimeRank(string mime)
    {
        for (int rank = 0; rank < TextMimes.Length; rank++)
            if (string.Equals(mime, TextMimes[rank], StringComparison.OrdinalIgnoreCase)) return rank;
        return TextMimes.Length;
    }

    /// <summary>The offer lists <paramref name="mime"/>: kept when it is a text type better than the best so far.</summary>
    public static void MimeOffered(SelectionOffer offer, string mime)
    {
        if (TextMimeRank(mime) < TextMimeRank(offer.PasteMime)) offer.PasteMime = mime;
    }

    /// <summary>The selection is now <paramref name="offer"/> (null: empty). Every other alive offer but the drag's dies.</summary>
    public void Selection(SelectionOffer? offer)
    {
        foreach (var o in Sll.Each(AliveFirst))
            if (o != offer && o != Drag) Die(o);
        Current = offer;
    }

    /// <summary>A drag entered with <paramref name="offer"/>: the last drag's offer dies.</summary>
    public void Enter(SelectionOffer? offer)
    {
        Leave();
        Drag = offer;
    }

    /// <summary>The drag left: its offer dies, unless it is the selection too.</summary>
    public void Leave()
    {
        if (Drag is { } drag && drag != Current) Die(drag);
        Drag = null;
    }

    public void Clear()
    {
        while (AliveFirst is { } o) Die(o);
        Current = Drag = null;
    }

    /// <summary>The selection's best text mime type; empty when it offers no text, or there is none.</summary>
    public string PasteMime() => Current?.PasteMime ?? "";

    private void Die(SelectionOffer offer)
    {
        Dll.Remove(ref AliveFirst, ref AliveLast, offer);
        Sll.Push(ref Dead, offer);
    }
}

/// <summary>
/// The text we copied, and how the session holds it. Default: we hold none.
/// </summary>
internal struct OwnSelection
{
    /// <summary>
    /// The text, in UTF-8; null when we hold none. The one form kept: on
    /// Wayland the copying client serves every <c>send</c> itself, and a paste
    /// of our own selection decodes it.
    /// </summary>
    // NOTE: a managed array, not arena memory: the threads serving sends keep
    // it past a new copy, which drops ours.
    public byte[]? Bytes;

    /// <summary>The wl_data_source serving it; 0 while it is kept in-process (no serial, or no device).</summary>
    public nint Source;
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
/// Its state is data (<see cref="SelectionOffers"/>, <see cref="Own"/>); what a
/// paste, copy, send or selection change does is decided from it by the static
/// functions below, and carried out against the protocol by the thin steps
/// after them.
///
/// <list type="bullet">
/// <item><b>Copy</b> keeps the text's bytes, and, with a device and an input
/// serial to quote (which the caller passes), creates a wl_data_source offering
/// <see cref="SelectionOffers.TextMimes"/> and sets it as the selection. Each
/// <c>send</c> is served on a thread of its own, through a non-blocking fd
/// with a stall bound, so a slow or absent reader never touches the frame
/// loop.</item>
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

    /// <summary>How long a copy's writer waits for a reader that has taken nothing.</summary>
    public static readonly TimeSpan SendStall = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Where a paste's bytes are read to, one run, until they are a string:
    /// the clipboard's own, so nothing else pushes onto it during a read. Made
    /// by the first paste of a frame, with room for the largest
    /// (<see cref="ClipboardPipe.DefaultMaxBytes"/>), and released as the next
    /// frame begins (<see cref="BeginFrame"/>), so a window that does not paste
    /// holds none, and a big paste's pages go with it. The zero arena between.
    /// </summary>
    public Arena Arena;

    public readonly SelectionOffers Offers = new();

    /// <summary>Ours: written by copy, cancelled, a selection change and teardown; read by paste and send.</summary>
    public OwnSelection Own;

    // The live protocol objects: the manager, and the data device on input's seat.
    private WlDataDeviceManager _manager;
    private WlDataDevice _device;
    private GCHandle _self;

    /// <summary>True once a data device exists to copy and paste through.</summary>
    public bool HasDevice => !_device.IsNull;

    /// <summary>A frame begins: the last frame's pastes are strings by now, and their arena goes.</summary>
    public void BeginFrame()
    {
        Arena.Release();
        Arena = default;
    }

    // ── Decisions: the clipboard's data → what to do ────────────────────────

    /// <summary>What a paste does now: our own text while we hold one; else the selection's best text mime, when there is a device to receive through.</summary>
    public static Paste PasteFromState(in OwnSelection own, bool hasDevice, SelectionOffer? selection)
    {
        if (own.Bytes is not null) return new Paste { Kind = PasteKind.Own, Mime = "" };
        if (!hasDevice || selection is not { PasteMime.Length: > 0 } offer) return new Paste { Mime = "" };
        return new Paste { Kind = PasteKind.Receive, Offer = offer.Handle, Mime = offer.PasteMime };
    }

    /// <summary>The bytes a <c>send</c> for <paramref name="source"/> writes; null when the source is not ours (any more): its fd is only closed.</summary>
    public static byte[]? SendFromSource(in OwnSelection own, nint source) =>
        source == own.Source ? own.Bytes : null;

    /// <summary>The session's selection changed: text kept in-process gives way to it; text the session holds as ours stands.</summary>
    public static OwnSelection OwnFromSelectionChange(OwnSelection own) => own.Source != 0 ? own : default;

    /// <summary>A source was cancelled: when it is ours, another client took the selection, and we hold nothing.</summary>
    public static OwnSelection OwnFromCancelled(OwnSelection own, nint source) => source == own.Source ? default : own;

    /// <summary>Clipboard bytes as text: UTF-8, every mime we paste or offer; invalid sequences become U+FFFD.</summary>
    public static string TextFromUtf8(ReadOnlySpan<byte> utf8) => Encoding.UTF8.GetString(utf8);

    // ── Carrying them out ────────────────────────────────────────────────────

    /// <summary>
    /// Takes the selection with <paramref name="text"/>, quoting
    /// <paramref name="serial"/>, the latest input event's (0 before any: the
    /// text stays in-process, as it does without a device). The caller flushes
    /// the display.
    /// </summary>
    public void SetText(ReadOnlySpan<char> text, uint serial)
    {
        try
        {
            if (Own.Source != 0) new WlDataSource(Own.Source).Destroy();
            var bytes = new byte[Encoding.UTF8.GetByteCount(text)];
            Encoding.UTF8.GetBytes(text, bytes);
            Own = new OwnSelection { Bytes = bytes };

            if (!HasDevice || serial == 0) return;
            var source = _manager.CreateDataSource();
            source.AddListener(SourceListener, (void*)GCHandle.ToIntPtr(_self));
            foreach (var m in SelectionOffers.TextMimes) source.Offer(m);
            _device.SetSelection(source, serial);
            Own.Source = source.Handle;
        }
        catch (Exception e)
        {
            Debug.WriteLine($"bibui: clipboard write failed: {e.Message}");
        }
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

    internal void OnSelection(SelectionOffer? offer)
    {
        Offers.Selection(offer);
        DestroyDeadOffers();
        Own = OwnFromSelectionChange(Own);
    }

    internal void OnEnter(SelectionOffer? offer)
    {
        Offers.Enter(offer);
        DestroyDeadOffers();
    }

    internal void OnLeave()
    {
        Offers.Leave();
        DestroyDeadOffers();
    }

    private void DestroyDeadOffers()
    {
        while (Sll.Pop(ref Offers.Dead) is { } dead)
        {
            new WlDataOffer(dead.Handle).Destroy();
            dead.Handle = 0;
            Sll.Push(ref Offers.Unused, dead);
        }
    }

    /// <summary>
    /// A reader wants our text in <paramref name="fd"/>, which is ours to
    /// close. Served from a thread so a reader that is slow, or never reads,
    /// stalls only that thread, and only for <see cref="SendStall"/>.
    /// </summary>
    internal void OnSend(nint source, int fd)
    {
        if (SendFromSource(Own, source) is not { } bytes)
        {
            ClipboardPipe.Close(fd);
            return;
        }
        var writer = new Thread(() =>
        {
            try { ClipboardPipe.WriteAll(fd, bytes, SendStall); }
            finally { ClipboardPipe.Close(fd); }
        })
        { IsBackground = true, Name = "bibui clipboard send" };
        writer.Start();
    }

    /// <summary>A source of ours was cancelled: done with, whether or not it is still the one we hold.</summary>
    internal void OnCancelled(nint source)
    {
        Own = OwnFromCancelled(Own, source);
        new WlDataSource(source).Destroy();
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
        if (!_self.IsAllocated) _self = GCHandle.Alloc(this);
        _device = _manager.GetDataDevice(seat);
        _device.AddListener(DeviceListener, (void*)GCHandle.ToIntPtr(_self));
    }

    /// <summary>The seat is going: every offer and source goes, and the device; the manager stays for the next seat.</summary>
    public void DropDevice()
    {
        Offers.Clear();
        DestroyDeadOffers();
        if (Own.Source != 0) new WlDataSource(Own.Source).Destroy();
        Own = default;
        if (_device.IsNull) return;
        if (_device.Version >= WlDataDevice.ReleaseSince) _device.Release();
        else _device.DestroyProxy();
        _device = default;
    }

    /// <summary>Destroys every offer, source and object it made; copes with having made nothing. Before input releases the seat.</summary>
    public void Destroy()
    {
        DropDevice();
        foreach (var o in Sll.Each(Offers.Unused))
            if (o.Self.IsAllocated) o.Self.Free();
        Offers.Unused = null;
        if (!_manager.IsNull) _manager.DestroyProxy();
        _manager = default;
        if (_self.IsAllocated) _self.Free();
    }

    // ── Listeners ────────────────────────────────────────────────────────────
    // The data pointer is a GCHandle to the clipboard. Its listeners queue
    // nothing for the runtime: they update the bookkeeping and serve sends,
    // which is all the protocol needs of them. A failure here is the
    // clipboard's alone: it is swallowed rather than taking the window down.

    private static WaylandClipboard Of(void* data) => (WaylandClipboard)GCHandle.FromIntPtr((nint)data).Target!;

    private static readonly WlDataDevice.Listener* DeviceListener = WlDataDevice.Listener.Create(new()
    {
        DataOffer = &OnDeviceDataOffer, Enter = &OnDeviceEnter, Leave = &OnDeviceLeave, Selection = &OnDeviceSelection,
    });
    private static readonly WlDataOffer.Listener* OfferListener = WlDataOffer.Listener.Create(new() { Offer = &OnOfferOffer });
    private static readonly WlDataSource.Listener* SourceListener =
        WlDataSource.Listener.Create(new() { Send = &OnSourceSend, Cancelled = &OnSourceCancelled });

    // The node an offer's events name: its listener's data. Null for a null
    // offer (an empty selection), and for one never introduced, which is not ours to read.
    private static SelectionOffer? OfferOf(WlDataOffer offer)
    {
        if (offer.IsNull) return null;
        var data = WaylandNative.wl_proxy_get_user_data(offer.Handle);
        return data == null ? null : GCHandle.FromIntPtr((nint)data).Target as SelectionOffer;
    }

    // A failure here is the clipboard's alone: it is traced, not thrown into
    // libwayland. The bodies are static lambdas given their arguments, so
    // nothing is allocated per event.
    private static void Guard<T>(void* data, T args, Action<WaylandClipboard, T> body)
    {
        try { body(Of(data), args); }
        catch (Exception e) { Debug.WriteLine($"bibui: clipboard event failed: {e}"); }
    }

    // An offer is listened on at once, with its node as the data: its mime types follow straight after.
    [UnmanagedCallersOnly]
    private static void OnDeviceDataOffer(void* data, WlDataDevice device, WlDataOffer offer) =>
        Guard(data, offer, static (c, offer) =>
        {
            var node = c.Offers.Introduced(offer.Handle);
            if (!node.Self.IsAllocated) node.Self = GCHandle.Alloc(node);
            offer.AddListener(OfferListener, (void*)GCHandle.ToIntPtr(node.Self));
        });

    // Its data is the offer's node, not the clipboard: guarded here.
    [UnmanagedCallersOnly]
    private static void OnOfferOffer(void* data, WlDataOffer offer, byte* mime)
    {
        try
        {
            if (WlUtf8.Read(mime) is { } m) SelectionOffers.MimeOffered((SelectionOffer)GCHandle.FromIntPtr((nint)data).Target!, m);
        }
        catch (Exception e) { Debug.WriteLine($"bibui: clipboard event failed: {e}"); }
    }

    [UnmanagedCallersOnly]
    private static void OnDeviceSelection(void* data, WlDataDevice device, WlDataOffer offer) =>
        Guard(data, OfferOf(offer), static (c, offer) => c.OnSelection(offer));

    [UnmanagedCallersOnly]
    private static void OnDeviceEnter(void* data, WlDataDevice device, uint serial, WlSurface surface, WlFixed x, WlFixed y, WlDataOffer offer) =>
        Guard(data, OfferOf(offer), static (c, offer) => c.OnEnter(offer));

    [UnmanagedCallersOnly]
    private static void OnDeviceLeave(void* data, WlDataDevice device) => Guard(data, 0, static (c, _) => c.OnLeave());

    // The fd is ours: OnSend closes it, or hands it to the thread that does; on a failure it is closed here.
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

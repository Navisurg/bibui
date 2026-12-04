using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Bibui.Platform.Wayland.Protocol;
using Bibui.Stdlib;

namespace Bibui.Platform.Wayland;

/// <summary>
/// An offer the compositor introduced on our data device: its proxy, and the
/// best text mime type it has listed so far (empty: none). A node of
/// <see cref="SelectionOffers"/>; which of its lists it is on is its state.
/// </summary>
internal sealed class SelectionOffer : IDllClassNode<SelectionOffer>
{
    public SelectionOffer? Next { get; set; }
    public SelectionOffer? Prev { get; set; }

    public nint Handle;

    /// <summary>The mime type to paste it as, as the offer spelled it; empty while it lists no text.</summary>
    public string PasteMime = "";

    // Where PasteMime is in SelectionOffers.TextMimes: a later mime replaces it only when better.
    public int PasteRank;

    // This node, as its wl_data_offer listener's data, so its events name it
    // without a search. Made once per node, freed with the clipboard.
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

    /// <summary>A new offer, alive, listing nothing yet.</summary>
    public SelectionOffer Introduced(nint handle)
    {
        var offer = Sll.NodeFromFreeList(ref Unused);
        offer.Handle = handle;
        offer.PasteMime = "";
        offer.PasteRank = TextMimes.Length;
        Dll.PushBack(ref AliveFirst, ref AliveLast, offer);
        return offer;
    }

    /// <summary>The offer lists <paramref name="mime"/>: kept when it is a text type better than the best so far.</summary>
    public static void MimeOffered(SelectionOffer offer, string mime)
    {
        for (int rank = 0; rank < offer.PasteRank; rank++)
            if (string.Equals(mime, TextMimes[rank], StringComparison.OrdinalIgnoreCase))
            {
                offer.PasteMime = mime;
                offer.PasteRank = rank;
                return;
            }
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

    /// <summary>Every offer dies: teardown.</summary>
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

// What the clipboard asks of the protocol, by proxy handle. Each is a hook in
// ClipboardWire.
internal delegate nint CreateSourceHook(ReadOnlySpan<string> mimes);
internal delegate void SetSelectionHook(nint source, uint serial);
internal delegate void DestroySourceHook(nint source);
internal delegate void ReceiveHook(nint offer, string mime, int fd);
internal delegate void DestroyOfferHook(nint offer);
internal delegate void FlushHook();
internal delegate void DispatchHook();

/// <summary>
/// The requests <see cref="WaylandClipboard"/> sends, as hooks set up once. The
/// live ones speak wl_data_device (the clipboard's own, and the window's flush
/// and dispatch); a test sets its own, so nothing it does reaches the session's
/// real selection. A hook left null does nothing: a create without one makes no
/// source (0).
/// </summary>
internal struct ClipboardWire
{
    /// <summary>A new wl_data_source offering the mimes, listened on.</summary>
    public CreateSourceHook? CreateSource;
    public SetSelectionHook? SetSelection;
    public DestroySourceHook? DestroySource;

    /// <summary>wl_data_offer.receive: asks the offer's owner to write the mime into the fd.</summary>
    public ReceiveHook? Receive;
    public DestroyOfferHook? DestroyOffer;

    /// <summary>Sends what is queued to the compositor.</summary>
    public FlushHook? Flush;

    /// <summary>Dispatches what has arrived, without waiting: a paste's wait keeps answering pings.</summary>
    public DispatchHook? Dispatch;
}

/// <summary>
/// The session clipboard, through wl_data_device_manager and wl_data_device.
///
/// <list type="bullet">
/// <item><b>Copy</b> creates a wl_data_source offering
/// <see cref="SelectionOffers.TextMimes"/> and sets it as the selection with
/// the latest input serial, which the caller passes (the window's input keeps
/// it). Each <c>send</c> is served on a thread of its own, through a
/// non-blocking fd with a stall bound, so a slow or absent reader never
/// touches the frame loop. The text is encoded once, at copy.</item>
/// <item><b>Paste</b> reads the current selection's offer through a pipe:
/// <c>receive</c>, flush, then read onto the scratch arena with
/// <see cref="PasteTimeout"/>, dispatching the display between waits. The API
/// is synchronous; this is the bound.</item>
/// <item><b>Our own selection</b>: while our source is the selection (not yet
/// <c>cancelled</c>), paste returns the text we copied without asking the
/// compositor — no round trip through ourselves. <c>cancelled</c> (another
/// client copied) destroys the source and ends that.</item>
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
    public TimeSpan PasteTimeout { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>How long a copy's writer waits for a reader that has taken nothing.</summary>
    public TimeSpan SendStall { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The requests, set up once: the live ones by the window, a fake by a test.</summary>
    public ClipboardWire Wire;

    /// <summary>True once a data device exists to copy and paste through.</summary>
    public bool HasDevice;

    private readonly SelectionOffers _offers = new();

    // Ours: the text we copied, its bytes, and the source that serves it (0
    // when the text never reached the session: no serial, or no device).
    // NOTE: the bytes are a managed array, not arena memory: the threads
    // serving sends keep them past a new copy, which drops ours.
    private string? _ownText;
    private byte[]? _ownBytes;
    private nint _ownSource;

    // Text kept in-process: ours, but never sent to the session (no serial,
    // or no device). It stands until the session's selection changes.
    private bool OwnIsLocal => _ownText is not null && _ownSource == 0;

    // The live protocol objects: the manager, a wl_seat proxy of the
    // clipboard's own (a second proxy for the seat input binds is fine), and
    // the data device on them.
    private WlDataDeviceManager _manager;
    private WlSeat _seat;
    private uint _seatName;
    private WlDataDevice _device;
    private GCHandle _self;

    /// <summary>Writers still running (for tests: a send finishes on its own thread).</summary>
    private int _sending;
    public int SendsInFlight => Volatile.Read(ref _sending);

    /// <summary>
    /// The live clipboard: binds wl_data_device_manager and a wl_seat of its
    /// own, and sends its requests on them. The window adds its flush and dispatch.
    /// </summary>
    public WaylandClipboard()
    {
        Wire = new ClipboardWire
        {
            CreateSource = CreateLiveSource,
            SetSelection = SetLiveSelection,
            DestroySource = DestroyLiveSource,
            Receive = ReceiveLive,
            DestroyOffer = DestroyLiveOffer,
        };
    }

    /// <summary>Tests': over a fake wire, with or without a device.</summary>
    internal WaylandClipboard(ClipboardWire wire, bool hasDevice = true)
    {
        Wire = wire;
        HasDevice = hasDevice;
    }

    internal SelectionOffers Offers => _offers;

    /// <summary>True while the selection is the text we copied.</summary>
    public bool OwnsSelection => _ownText is not null;

    // ── The window's side ────────────────────────────────────────────────────

    /// <summary>The selection's text now; empty when it holds none, no text, or the read failed.</summary>
    public string GetText()
    {
        try
        {
            if (_ownText is not null) return _ownText;
            if (!HasDevice) return "";
            return Receive();
        }
        catch (Exception e)
        {
            Debug.WriteLine($"bibui: clipboard read failed: {e.Message}");
            return "";
        }
    }

    /// <summary>
    /// Takes the selection with <paramref name="text"/>, quoting
    /// <paramref name="serial"/>, the latest input event's (null before any:
    /// the text stays in-process).
    /// </summary>
    public void SetText(string text, uint? serial)
    {
        try
        {
            DropOwn();
            _ownText = text;
            _ownBytes = Encoding.UTF8.GetBytes(text);
            if (!HasDevice || serial is not uint s) return;

            _ownSource = Wire.CreateSource?.Invoke(SelectionOffers.TextMimes) ?? 0;
            Wire.SetSelection?.Invoke(_ownSource, s);
            Wire.Flush?.Invoke();
        }
        catch (Exception e)
        {
            Debug.WriteLine($"bibui: clipboard write failed: {e.Message}");
        }
    }

    private string Receive()
    {
        if (_offers.Current is not { PasteMime.Length: > 0 } offer) return "";
        var mime = offer.PasteMime;
        if (!ClipboardPipe.TryCreate(out int readFd, out int writeFd)) return "";
        try
        {
            Wire.Receive?.Invoke(offer.Handle, mime, writeFd);
            Wire.Flush?.Invoke();
            // libwayland has sent a duplicate; ours must close, or the read never sees end of file.
            ClipboardPipe.Close(writeFd);
            writeFd = -1;

            // The text's bytes live on the scratch arena until they are a string.
            using var scratch = Scratch.Begin();
            // The limit leaves the chunks' own room (under 1%) and a chunk's slack free.
            long room = (long)(scratch.Arena.Capacity - scratch.Arena.Pos);
            var read = ClipboardPipe.BeginRead(readFd, PasteTimeout, (int)Math.Clamp(room - room / 64 - (1 << 15), 0, ClipboardPipe.DefaultMaxBytes));
            PipeStatus status;
            while ((status = ClipboardPipe.Read(ref read, scratch.Arena)) == PipeStatus.Waiting) Wire.Dispatch?.Invoke();
            return status == PipeStatus.Done ? ClipboardPipe.TextFrom(read, scratch.Arena) : "";
        }
        finally
        {
            ClipboardPipe.Close(writeFd);
            ClipboardPipe.Close(readFd);
        }
    }

    private void DropOwn()
    {
        if (_ownSource != 0) Wire.DestroySource?.Invoke(_ownSource);
        _ownSource = 0;
        _ownText = null;
        _ownBytes = null;
    }

    // ── Events, by handle (the listeners below, or a test) ───────────────────

    internal SelectionOffer OnDataOffer(nint offer) => _offers.Introduced(offer);

    internal static void OnOfferMime(SelectionOffer offer, string mime) => SelectionOffers.MimeOffered(offer, mime);

    internal void OnSelection(SelectionOffer? offer)
    {
        _offers.Selection(offer);
        DestroyDeadOffers();
        // Text kept in-process stands until the session's selection changes.
        if (OwnIsLocal) DropOwn();
    }

    internal void OnEnter(SelectionOffer? offer)
    {
        _offers.Enter(offer);
        DestroyDeadOffers();
    }

    internal void OnLeave()
    {
        _offers.Leave();
        DestroyDeadOffers();
    }

    private void DestroyDeadOffers()
    {
        while (Sll.Pop(ref _offers.Dead) is { } dead)
        {
            Wire.DestroyOffer?.Invoke(dead.Handle);
            dead.Handle = 0;
            Sll.Push(ref _offers.Unused, dead);
        }
    }

    /// <summary>
    /// A reader wants our text in <paramref name="fd"/>, which is ours to
    /// close. Served from a thread so a reader that is slow, or never reads,
    /// stalls only that thread, and only for <see cref="SendStall"/>.
    /// </summary>
    internal void OnSend(nint source, string mime, int fd)
    {
        if (source != _ownSource || _ownBytes is not { } bytes)
        {
            ClipboardPipe.Close(fd);
            return;
        }
        var stall = SendStall;
        Interlocked.Increment(ref _sending);
        var writer = new Thread(() =>
        {
            try { ClipboardPipe.WriteAll(fd, bytes, stall); }
            finally
            {
                ClipboardPipe.Close(fd);
                Interlocked.Decrement(ref _sending);
            }
        })
        { IsBackground = true, Name = "bibui clipboard send" };
        writer.Start();
    }

    /// <summary>Another client took the selection: our source is done with.</summary>
    internal void OnCancelled(nint source)
    {
        if (source == _ownSource)
        {
            _ownSource = 0; // destroyed just below, not again by DropOwn
            DropOwn();
        }
        Wire.DestroySource?.Invoke(source);
    }

    // ── Globals ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Binds wl_data_device_manager, and a wl_seat proxy of its own, and makes
    /// the data device once it has both. True when it bound a global that is
    /// the clipboard's alone: the seat is input's too, so it binds its own
    /// proxy of it and passes it on.
    /// </summary>
    public bool TryBind(WlRegistry registry, uint name, string iface, uint version)
    {
        switch (iface)
        {
            case WlDataDeviceManager.InterfaceName when _manager.IsNull:
                // 3: the drag actions; nothing here needs 4's release.
                _manager = registry.Bind<WlDataDeviceManager>(name, Math.Min(version, 3u));
                break;
            case WlSeat.InterfaceName when _seat.IsNull:
                // Version 1, no listener: only a handle for get_data_device.
                // Its events (capabilities) are dropped by libwayland.
                _seat = registry.Bind<WlSeat>(name, 1);
                _seatName = name;
                break;
            default:
                return false;
        }
        if (!_manager.IsNull && !_seat.IsNull && _device.IsNull)
        {
            if (!_self.IsAllocated) _self = GCHandle.Alloc(this);
            _device = _manager.GetDataDevice(_seat);
            _device.AddListener(DeviceListener, (void*)GCHandle.ToIntPtr(_self));
            HasDevice = true;
        }
        return iface != WlSeat.InterfaceName;
    }

    /// <summary>A global went away: when it is our seat, the clipboard goes with it.</summary>
    public void OnGlobalRemove(uint name)
    {
        if (!_seat.IsNull && _seatName == name) Destroy();
    }

    /// <summary>Destroys every offer and source, and whatever it bound; copes with having bound nothing.</summary>
    public void Destroy()
    {
        _offers.Clear();
        DestroyDeadOffers();
        foreach (var o in Sll.Each(_offers.Unused))
            if (o.Self.IsAllocated) o.Self.Free();
        _offers.Unused = null;
        if (_ownSource != 0) Wire.DestroySource?.Invoke(_ownSource);
        _ownSource = 0;
        _ownText = null;
        _ownBytes = null;

        if (!_device.IsNull)
        {
            if (_device.Version >= WlDataDevice.ReleaseSince) _device.Release();
            else _device.DestroyProxy();
            HasDevice = false;
        }
        if (!_manager.IsNull) _manager.DestroyProxy();
        if (!_seat.IsNull) _seat.DestroyProxy();
        _device = default;
        _manager = default;
        _seat = default;
        _seatName = 0;
        if (_self.IsAllocated) _self.Free();
    }

    // ── The live wire ────────────────────────────────────────────────────────

    private nint CreateLiveSource(ReadOnlySpan<string> mimes)
    {
        var source = _manager.CreateDataSource();
        source.AddListener(SourceListener, (void*)GCHandle.ToIntPtr(_self));
        foreach (var m in mimes) source.Offer(m);
        return source.Handle;
    }

    private void SetLiveSelection(nint source, uint serial) => _device.SetSelection(new WlDataSource(source), serial);

    private void DestroyLiveSource(nint source) => new WlDataSource(source).Destroy();

    private void ReceiveLive(nint offer, string mime, int fd) => new WlDataOffer(offer).Receive(mime, fd);

    private void DestroyLiveOffer(nint offer) => new WlDataOffer(offer).Destroy();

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

    private static void Failed(Exception e) => Debug.WriteLine($"bibui: clipboard event failed: {e}");

    [UnmanagedCallersOnly]
    private static void OnDeviceDataOffer(void* data, WlDataDevice device, WlDataOffer offer)
    {
        // Listened on at once, with its node as the data: its mime types follow straight after.
        try
        {
            var node = Of(data).OnDataOffer(offer.Handle);
            if (!node.Self.IsAllocated) node.Self = GCHandle.Alloc(node);
            offer.AddListener(OfferListener, (void*)GCHandle.ToIntPtr(node.Self));
        }
        catch (Exception e) { Failed(e); }
    }

    [UnmanagedCallersOnly]
    private static void OnOfferOffer(void* data, WlDataOffer offer, byte* mime)
    {
        var m = WlUtf8.Read(mime);
        if (m is null) return;
        try { OnOfferMime((SelectionOffer)GCHandle.FromIntPtr((nint)data).Target!, m); }
        catch (Exception e) { Failed(e); }
    }

    [UnmanagedCallersOnly]
    private static void OnDeviceSelection(void* data, WlDataDevice device, WlDataOffer offer)
    {
        try { Of(data).OnSelection(OfferOf(offer)); }
        catch (Exception e) { Failed(e); }
    }

    [UnmanagedCallersOnly]
    private static void OnDeviceEnter(void* data, WlDataDevice device, uint serial, WlSurface surface, WlFixed x, WlFixed y, WlDataOffer offer)
    {
        try { Of(data).OnEnter(OfferOf(offer)); }
        catch (Exception e) { Failed(e); }
    }

    [UnmanagedCallersOnly]
    private static void OnDeviceLeave(void* data, WlDataDevice device)
    {
        try { Of(data).OnLeave(); }
        catch (Exception e) { Failed(e); }
    }

    [UnmanagedCallersOnly]
    private static void OnSourceSend(void* data, WlDataSource source, byte* mime, int fd)
    {
        var m = WlUtf8.Read(mime) ?? "";
        try { Of(data).OnSend(source.Handle, m, fd); }
        catch (Exception e)
        {
            Failed(e);
            ClipboardPipe.Close(fd);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnSourceCancelled(void* data, WlDataSource source)
    {
        try { Of(data).OnCancelled(source.Handle); }
        catch (Exception e) { Failed(e); }
    }
}

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Bibui.Core;
using Bibui.Core.Runtime.Platform;
using Bibui.Platform.Wayland.Protocol;
using Bibui.Stdlib;

namespace Bibui.Platform.Wayland;

/// <summary>
/// The offers the compositor has introduced on our data device, and which is
/// the selection now. Each is a <see cref="WaylandUserData"/> node of kind
/// <see cref="UserDataKind.Offer"/> on the window's node arena, its listener
/// data its node, into which its callback writes the best text mime it lists,
/// as it spelled it, and every type it lists, in order. An offer is on the
/// <b>alive</b> list from <c>data_offer</c> until it is superseded, then on
/// <b>dead</b> until the clipboard destroys it and frees its node onto
/// <b>free</b>. Pure bookkeeping: destroying is the caller's.
///
/// <para>The protocol introduces an offer (<c>data_offer</c>), lists its mime
/// types (<c>offer</c>), then names it the selection or a drag's
/// (<c>selection</c>, <c>enter</c>). A new selection supersedes every offer
/// but the drag's; a drag's offer lives until <c>leave</c> or the next
/// <c>enter</c>, or once dropped until it is read and finished.</para>
/// </summary>
internal struct SelectionOffers
{
    /// <summary>The mime types we paste, best first. Matched without regard to case.</summary>
    public static readonly string[] TextMimes = ["text/plain;charset=utf-8", "UTF8_STRING", "text/plain"];

    /// <summary>
    /// Room for an offer's types, each NUL-ended; a type listed past it is not
    /// kept. Owners list a few hundred bytes.
    /// </summary>
    public const int MimeListBytes = 4096;

    public int AliveFirst, AliveLast;
    public int Dead;

    /// <summary>The clipboard's freed nodes, offers' and our source's, to reuse: the loop's.</summary>
    public int Free;

    /// <summary>The selection's offer; 0 when the selection is empty, which names the nil node: no mime, nothing to paste.</summary>
    public int Current;

    /// <summary>The drag-and-drop offer; 0 for none. Never pasted from.</summary>
    public int Drag;

    /// <summary>The drag's offer once dropped, until the loop has read it; 0 for none.</summary>
    public int Dropped;

    /// <summary>A node for a new offer, alive: one freed before, or else one pushed on <paramref name="nodes"/>, the window's node arena.</summary>
    public static int Introduced(ref SelectionOffers o, Arena nodes, nint handle)
    {
        Span<WaylandUserData> n = WaylandUserData.Nodes(nodes);
        int offer = Sll.Pop(n, ref o.Free);
        if (offer == 0)
        {
            offer = n.Length;
            nodes.Push<WaylandUserData>(1);
            n = WaylandUserData.Nodes(nodes);
        }
        n[offer] = new WaylandUserData
        {
            Kind = UserDataKind.Offer, Proxy = handle, Mimes = Arena.Create(MimeListBytes),
        };
        Dll.PushBack(n, ref o.AliveFirst, ref o.AliveLast, offer);
        return offer;
    }

    /// <summary>The mime type to paste an offer as, as it spelled it; empty while it lists no text.</summary>
    public static ReadOnlySpan<byte> PasteMime(ref WaylandUserData offer) => ((ReadOnlySpan<byte>)offer.Mime)[..offer.MimeLength];

    /// <summary>Where <paramref name="mime"/> stands among <see cref="TextMimes"/>, best first; their count for any other type, empty included.</summary>
    public static int TextMimeRank(ReadOnlySpan<byte> mime)
    {
        for (int rank = 0; rank < TextMimes.Length; rank++)
            if (Ascii.EqualsIgnoreCase(mime, TextMimes[rank])) return rank;
        return TextMimes.Length;
    }

    /// <summary>
    /// The offer's callback: it lists <paramref name="mime"/>, added to its types,
    /// and kept as the one to paste when it is a text type better than the best so far.
    /// </summary>
    public static void MimeOffered(ref WaylandUserData offer, ReadOnlySpan<byte> mime)
    {
        if (offer.Mimes.Capacity - offer.Mimes.Pos > (nuint)mime.Length)
            mime.CopyTo(offer.Mimes.Push<byte>(mime.Length + 1)); // the push is zeroed: NUL-ended
        if (TextMimeRank(mime) >= TextMimeRank(PasteMime(ref offer))) return;
        mime.CopyTo(offer.Mime); // a text mime fits: it is one of TextMimes, in another case
        offer.MimeLength = mime.Length;
    }

    /// <summary>The selection is now <paramref name="offer"/> (0: empty). Every other alive offer but the drag's dies.</summary>
    public static void Selection(ref SelectionOffers o, Span<WaylandUserData> nodes, int offer)
    {
        foreach (int i in Sll.Each(nodes, o.AliveFirst))
            if (i != offer && i != o.Drag && i != o.Dropped) Die(ref o, nodes, i);
        o.Current = offer;
    }

    /// <summary>A drag entered with <paramref name="offer"/>: the last drag's offer dies.</summary>
    public static void Enter(ref SelectionOffers o, Span<WaylandUserData> nodes, int offer)
    {
        Leave(ref o, nodes);
        o.Drag = offer;
    }

    /// <summary>The drag left: its offer dies, unless it is the selection too.</summary>
    public static void Leave(ref SelectionOffers o, Span<WaylandUserData> nodes)
    {
        if (o.Drag != 0 && o.Drag != o.Current) Die(ref o, nodes, o.Drag);
        o.Drag = 0;
    }

    /// <summary>
    /// The drag was dropped: its offer waits apart from any drag for the loop to
    /// read it. False, and nothing moves, with no offer or one still unread.
    /// </summary>
    public static bool Drop(ref SelectionOffers o)
    {
        if (o.Drag == 0 || o.Dropped != 0) return false;
        (o.Dropped, o.Drag) = (o.Drag, 0);
        return true;
    }

    /// <summary>The drop was read and finished: its offer dies, unless it is selected.</summary>
    public static void DropRead(ref SelectionOffers o, Span<WaylandUserData> nodes)
    {
        if (o.Dropped != 0 && o.Dropped != o.Current) Die(ref o, nodes, o.Dropped);
        o.Dropped = 0;
    }

    public static void Clear(ref SelectionOffers o, Span<WaylandUserData> nodes)
    {
        while (o.AliveFirst != 0) Die(ref o, nodes, o.AliveFirst);
        o.Current = o.Drag = o.Dropped = 0;
    }

    private static void Die(ref SelectionOffers o, Span<WaylandUserData> nodes, int offer)
    {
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

    /// <summary>The node of the wl_data_source serving it; 0 while it is kept in-process (no serial, or no device).</summary>
    public int Source;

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
/// <item><b>A drag from another app</b>: its enter and motion are reported as
/// <see cref="WindowEventKind.DragEnter"/> and the pointer's
/// <see cref="WindowEventKind.MouseMove"/>, and its offer is accepted as a
/// copy whenever it lists a type: whether a box takes it is core's to decide
/// at the drop. A drop is reported as <see cref="WindowEventKind.Drop"/>; the
/// loop reads its text after the dispatch it came in, as a paste reads, and
/// finishes it.</item>
/// </list>
///
/// <para>Primary selection (middle-click) is not here; see the follow-up on
/// the board.</para>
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

    public SelectionOffers Offers;

    /// <summary>
    /// The types the selection's offer lists, as strings: the loop's, made once
    /// per selection change so asking for them allocates nothing. Empty with no
    /// selection.
    /// </summary>
    public string[] SelectionTypes = [];

    /// <summary>
    /// What the window's drag offers and carries, made at its enter and at its
    /// drop: what <c>GetDropTypes</c> and <c>GetDropText</c> answer. They go once
    /// no drag is over the window and the runtime has taken the frame's events
    /// (<see cref="BeginFrame"/>). The loop's.
    /// </summary>
    public string[] DropTypes = [];
    public string DropText = "";

    /// <summary>A drag is over the window, from enter to leave or drop. The loop's.</summary>
    public bool DragOver;

    /// <summary>The window's queue, where a drag's events go: set by the window.</summary>
    public List<WindowEvent> Events = [];

    /// <summary>
    /// The window's node arena, where the offers and our source are (the
    /// window's; this part pushes its nodes on it): set by the window when it
    /// connects, the zero arena without a connection.
    /// </summary>
    public Arena Nodes;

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
    public WaylandUserData Selection => Nodes.Capacity == 0 ? default : WaylandUserData.Nodes(Nodes)[Offers.Current];

    /// <summary>
    /// A frame begins: the last frame's pastes are strings by now, and their
    /// arena goes; so does a drop's data, once the runtime has
    /// <paramref name="taken"/> the events that held it.
    /// </summary>
    public void BeginFrame(bool taken)
    {
        Arena.Release();
        Arena = default;
        if (taken && !DragOver) (DropTypes, DropText) = ([], "");
    }

    // ── Decisions: the clipboard's data → what to do ────────────────────────

    /// <summary>What a paste does now: our own text while we hold one; else the selection's best text mime, when there is a device to receive through.</summary>
    public static Paste PasteFromState(in OwnSelection own, bool hasDevice, WaylandUserData selection)
    {
        if (OwnSelection.Holds(own)) return new Paste { Kind = PasteKind.Own, Mime = "" };
        if (!hasDevice || selection.MimeLength == 0) return new Paste { Mime = "" };
        return new Paste { Kind = PasteKind.Receive, Offer = selection.Proxy, Mime = Encoding.UTF8.GetString(SelectionOffers.PasteMime(ref selection)) };
    }

    /// <summary>
    /// What a drop reads: its <c>text/uri-list</c> when <paramref name="types"/>
    /// (the offer's) lists one, else its best text mime, else nothing.
    /// </summary>
    public static Paste DropFromOffer(in WaylandUserData offer, string[] types)
    {
        foreach (string type in types)
            if (type.Equals("text/uri-list", StringComparison.OrdinalIgnoreCase))
                return new Paste { Kind = PasteKind.Receive, Offer = offer.Proxy, Mime = type };
        return PasteFromState(default, true, offer);
    }

    /// <summary>
    /// The types <paramref name="offer"/> lists, in its order, as it spelled
    /// them; empty for the nil node.
    /// </summary>
    public static string[] TypesFromOffer(in WaylandUserData offer)
    {
        ReadOnlySpan<byte> list = offer.Mimes.Span(offer.Mimes.BytesSince(0));
        var types = new string[list.Count((byte)0)];
        for (int i = 0; i < types.Length; i++)
        {
            int end = list.IndexOf((byte)0);
            types[i] = Encoding.UTF8.GetString(list[..end]);
            list = list[(end + 1)..];
        }
        return types;
    }

    /// <summary>
    /// What the clipboard offers now: our own text types while we hold text,
    /// else the selection's.
    /// </summary>
    public static ReadOnlySpan<string> TypesFromState(in OwnSelection own, string[] selectionTypes)
        => OwnSelection.Holds(own) ? SelectionOffers.TextMimes : selectionTypes;

    /// <summary>The session's selection changed: text kept in-process gives way to it; text the session holds as ours stands.</summary>
    public static OwnSelection OwnFromSelectionChange(OwnSelection own) => own.Source != 0 ? own : default;

    /// <summary>Our source was cancelled: another client took the selection, and we hold nothing.</summary>
    public static OwnSelection OwnFromSource(OwnSelection own, in WaylandUserData source) => source.CancelledGen != 0 ? default : own;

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
            Span<WaylandUserData> nodes = WaylandUserData.Nodes(Nodes);
            int node = Sll.Pop(nodes, ref Offers.Free);
            if (node == 0)
            {
                node = nodes.Length;
                Nodes.Push<WaylandUserData>(1);
                nodes = WaylandUserData.Nodes(Nodes);
            }
            nodes[node] = new WaylandUserData { Kind = UserDataKind.Source, Proxy = source.Handle };
            source.AddListener(SourceListener, Unsafe.AsPointer(ref nodes[node])); // the node's address: its listener data
            foreach (var m in SelectionOffers.TextMimes) source.Offer(m);
            _device.SetSelection(source, serial);
            // From here the text is the worker's; a full queue keeps it in-process.
            if (WaylandWorker.Push(Worker, new Work { Kind = WorkKind.Text, Text = bytes })) Own.Source = node;
            else
            {
                source.Destroy();
                Sll.Push(nodes, ref Offers.Free, node);
            }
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
            Span<WaylandUserData> nodes = WaylandUserData.Nodes(Nodes);
            ref var source = ref nodes[Own.Source];
            TakeSends(ref source, Worker!); // asked for before we let go: they get this text
            new WlDataSource(source.Proxy).Destroy();
            Sll.Push(nodes, ref Offers.Free, Own.Source);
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
        SelectionOffers.Selection(ref Offers, WaylandUserData.Nodes(Nodes), offer);
        DestroyDeadOffers();
        SelectionTypes = TypesFromOffer(Selection);
        if (!OwnSelection.Holds(OwnFromSelectionChange(Own))) Disown();
    }

    internal void OnEnter(int offer)
    {
        SelectionOffers.Enter(ref Offers, WaylandUserData.Nodes(Nodes), offer);
        DestroyDeadOffers();
    }

    internal void OnLeave()
    {
        SelectionOffers.Leave(ref Offers, WaylandUserData.Nodes(Nodes));
        DestroyDeadOffers();
    }

    // A drag's events, after its offer's bookkeeping. The pointer is where the
    // drag is: its moves are the pointer's.
    internal void DragEntered(float x, float y)
    {
        DropTypes = TypesFromOffer(WaylandUserData.Nodes(Nodes)[Offers.Drag]);
        (DropText, DragOver) = ("", true);
        Events.Add(WindowEvent.DragEnter());
        DragMoved(x, y);
    }

    internal void DragMoved(float x, float y)
    {
        if (!DragOver) return;
        Events.Add(WindowEvent.Mouse(WindowEventKind.MouseMove, x, y, MouseButton.Unknown));
    }

    // Before the offer's bookkeeping. A dropped drag's leave says nothing.
    internal void DragLeft()
    {
        if (DragOver) Events.Add(WindowEvent.DragLeave());
        DragOver = false;
    }

    internal void Dropped()
    {
        if (!DragOver || !SelectionOffers.Drop(ref Offers)) return;
        DragOver = false;
        Events.Add(WindowEvent.Drop());
    }

    /// <summary>The loop has read and finished the drop: its offer goes.</summary>
    public void DropRead()
    {
        SelectionOffers.DropRead(ref Offers, WaylandUserData.Nodes(Nodes));
        DestroyDeadOffers();
    }

    private void DestroyDeadOffers()
    {
        Span<WaylandUserData> nodes = WaylandUserData.Nodes(Nodes);
        for (int dead; (dead = Sll.Pop(nodes, ref Offers.Dead)) != 0;)
        {
            new WlDataOffer(nodes[dead].Proxy).Destroy();
            nodes[dead].Mimes.Release();
            Sll.Push(nodes, ref Offers.Free, dead);
        }
    }

    /// <summary>
    /// After each dispatch, the loop takes what our source's callbacks wrote
    /// into its node: each send's fd goes to the worker, and a cancel ends our
    /// selection. Our source is the only one: a newer copy destroys the older.
    /// </summary>
    public void TakeSourceEvents()
    {
        if (Own.Source == 0) return;
        ref var source = ref WaylandUserData.Nodes(Nodes)[Own.Source];
        TakeSends(ref source, Worker!);
        if (!OwnSelection.Holds(OwnFromSource(Own, source))) Disown();
    }

    /// <summary>
    /// Hands each send the source's node holds to <paramref name="worker"/>,
    /// which writes the current text into its fd; a send the worker's queue
    /// has no room for is closed (the reader gets nothing).
    /// </summary>
    public static void TakeSends(ref WaylandUserData source, WaylandWorker worker)
    {
        for (; source.SendsTaken != source.SendsQueued; source.SendsTaken++)
        {
            int fd = source.SendFds[(int)(source.SendsTaken % WaylandUserData.PendingSends)];
            if (!WaylandWorker.Push(worker, new Work { Kind = WorkKind.Send, Fd = fd })) ClipboardPipe.Close(fd);
        }
    }

    /// <summary>
    /// The source's callback: a reader wants our text in <paramref name="fd"/>,
    /// which is ours to close. It waits in the node for the loop; with
    /// <see cref="WaylandUserData.PendingSends"/> already waiting it is closed
    /// at once (the reader gets nothing).
    /// </summary>
    public static void SendAsked(ref WaylandUserData source, int fd)
    {
        if (source.SendsQueued - source.SendsTaken == WaylandUserData.PendingSends)
        {
            ClipboardPipe.Close(fd);
            return;
        }
        source.SendFds[(int)(source.SendsQueued % WaylandUserData.PendingSends)] = fd;
        source.SendsQueued++;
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
        DragLeft();
        SelectionOffers.Clear(ref Offers, WaylandUserData.Nodes(Nodes));
        DestroyDeadOffers();
        SelectionTypes = [];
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
    // The device's data is the window's handle to the clipboard: its callbacks
    // keep the offers' lists. An offer's and our source's data is its node,
    // and their callbacks write only into it; the loop takes the rest.

    private static WaylandClipboard Of(void* data) => (WaylandClipboard)GCHandle.FromIntPtr((nint)data).Target!;

    private static readonly WlDataDevice.Listener* DeviceListener = WlDataDevice.Listener.Create(new()
    {
        DataOffer = &OnDeviceDataOffer, Enter = &OnDeviceEnter, Leave = &OnDeviceLeave,
        Motion = &OnDeviceMotion, Drop = &OnDeviceDrop, Selection = &OnDeviceSelection,
    });
    private static readonly WlDataOffer.Listener* OfferListener = WlDataOffer.Listener.Create(new() { Offer = &OnOfferOffer });
    private static readonly WlDataSource.Listener* SourceListener =
        WlDataSource.Listener.Create(new() { Send = &OnSourceSend, Cancelled = &OnSourceCancelled });

    // The node an offer's events name: its listener's data, an address on the
    // node arena, counted from the nil node. 0 for a null offer (an empty
    // selection), and for one never listened on, which has no node.
    private int OfferOf(WlDataOffer offer)
    {
        var node = offer.IsNull ? null : (WaylandUserData*)WaylandNative.wl_proxy_get_user_data(offer.Handle);
        return node == null ? 0 : (int)(node - (WaylandUserData*)Unsafe.AsPointer(ref WaylandUserData.Nodes(Nodes)[0]));
    }

    // A failure here is the clipboard's alone: it is traced, not thrown into
    // libwayland. The bodies are static lambdas given their arguments, so
    // nothing is allocated per event.
    private static void Guard<T>(void* data, T args, Action<WaylandClipboard, T> body)
    {
        try { body(Of(data), args); }
        catch (Exception e) { Debug.WriteLine($"bibui: clipboard event failed: {e}"); }
    }

    // An offer is listened on at once, with its node as the data: its mime
    // types follow straight after.
    [UnmanagedCallersOnly]
    private static void OnDeviceDataOffer(void* data, WlDataDevice device, WlDataOffer offer) =>
        Guard(data, offer, static (c, offer) =>
        {
            int node = SelectionOffers.Introduced(ref c.Offers, c.Nodes, offer.Handle);
            offer.AddListener(OfferListener, Unsafe.AsPointer(ref WaylandUserData.Nodes(c.Nodes)[node]));
        });

    // Its data is the offer's node, and it writes only there; nothing here throws.
    [UnmanagedCallersOnly]
    private static void OnOfferOffer(void* data, WlDataOffer offer, byte* mime) =>
        SelectionOffers.MimeOffered(ref *(WaylandUserData*)data, MemoryMarshal.CreateReadOnlySpanFromNullTerminated(mime));

    [UnmanagedCallersOnly]
    private static void OnDeviceSelection(void* data, WlDataDevice device, WlDataOffer offer) =>
        Guard(data, offer, static (c, offer) => c.OnSelection(c.OfferOf(offer)));

    // Accepted as a copy, as the first type it lists, whenever it lists one:
    // without, no drop comes. Actions first: from version 3 a drop with none
    // agreed is no drop.
    [UnmanagedCallersOnly]
    private static void OnDeviceEnter(void* data, WlDataDevice device, uint serial, WlSurface surface, WlFixed x, WlFixed y, WlDataOffer offer) =>
        Guard(data, (offer, serial, x, y), static (c, a) =>
        {
            c.OnEnter(c.OfferOf(a.offer));
            c.DragEntered((float)a.x.ToDouble(), (float)a.y.ToDouble());
            if (c.DropTypes.Length == 0) return;
            var copy = WlDataDeviceManager.DndAction.Copy;
            if (a.offer.Version >= WlDataOffer.SetActionsSince) a.offer.SetActions(copy, copy);
            a.offer.Accept(a.serial, c.DropTypes[0]);
        });

    [UnmanagedCallersOnly]
    private static void OnDeviceMotion(void* data, WlDataDevice device, uint time, WlFixed x,
        WlFixed y) =>
        Guard(data, (x, y), static (c, a) => c.DragMoved((float)a.x.ToDouble(),
            (float)a.y.ToDouble()));

    [UnmanagedCallersOnly]
    private static void OnDeviceDrop(void* data, WlDataDevice device) =>
        Guard(data, 0, static (c, _) => c.Dropped());

    [UnmanagedCallersOnly]
    private static void OnDeviceLeave(void* data, WlDataDevice device) =>
        Guard(data, 0, static (c, _) =>
        {
            c.DragLeft();
            c.OnLeave();
        });

    // Our source's: its data is its node, and they write only there. The mime
    // is not kept: every type we offer is the same UTF-8. Nothing here throws.
    [UnmanagedCallersOnly]
    private static void OnSourceSend(void* data, WlDataSource source, byte* mime, int fd) => SendAsked(ref *(WaylandUserData*)data, fd);

    [UnmanagedCallersOnly]
    private static void OnSourceCancelled(void* data, WlDataSource source) => ((WaylandUserData*)data)->CancelledGen++;
}

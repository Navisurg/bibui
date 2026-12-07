using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Bibui.Core;
using Bibui.Platform.Wayland.Protocol;
using Bibui.Core.Runtime.Platform;

namespace Bibui.Platform.Wayland;

/// <summary>
/// Pointer and keyboard: wl_seat, wl_pointer and wl_keyboard, turned
/// into the <see cref="WindowEvent"/>s the Silk host produces, with the same
/// <c>Key</c> and <c>MouseButton</c> values.
///
/// <list type="bullet">
/// <item><b>Pointer</b>: enter, leave, motion, button and axis are gathered per
/// wl_pointer.frame and reported by <see cref="PointerFrame"/> — one move per
/// frame, then buttons, then one scroll in wheel notches (value120 when the
/// seat has it). Positions are surface-local: logical window coordinates.</item>
/// <item><b>Keyboard</b>: the compositor's keymap goes to libxkbcommon
/// (<see cref="XkbKeyboard"/>); a press reports its <c>Key</c>, then the text
/// it types after dead keys and Compose. Ctrl and Alt make it a shortcut, which
/// types nothing — as GLFW.</item>
/// <item><b>Modifiers</b> come from wl_keyboard.modifiers through the xkb state,
/// and are asked (<see cref="HeldModifiers"/>) as each event is reported and
/// stamped on it, never accumulated. None while the window does not have the
/// keyboard.</item>
/// <item><b>Repeat</b> is the client's on Wayland. Timed by
/// <see cref="KeyRepeat"/> on a timerfd that the host polls beside the display
/// (<see cref="RepeatFd"/>), so it runs on the loop thread. A repeat sends the
/// key down again, marked <see cref="WindowEvent.Repeat"/>, and types its text
/// again — as GLFW reports one, and as the Silk window passes it on.</item>
/// <item><b>Focus</b>: on wl_keyboard.leave every held key and button is
/// released, the repeat stops, and FocusLost follows — GLFW's order.</item>
/// </list>
///
/// <para>Listeners add to <c>events</c>, the host's queue, and do nothing else:
/// no runtime call from inside dispatch. The serial of the latest input event
/// is kept (<see cref="LastSerial"/>) for the clipboard to quote, and the
/// pointer's life and enters are told to the cursor, which reads whether it is
/// inside from <see cref="Frame"/>.</para>
/// </summary>
/// <param name="events">Where events go: the host's queue.</param>
/// <param name="cursor">
/// The cursor: told when the pointer is made and released, and of every enter
/// — the shape is set per enter, quoting its serial.
/// </param>
internal sealed unsafe class WaylandInput(List<WindowEvent> events, WaylandScaleAndCursor cursor)
{
    /// <summary>The highest wl_seat version asked for. 10 would let the compositor repeat keys itself; repeat stays the client's.</summary>
    public const uint SeatVersion = 9;

    /// <summary>
    /// The lowest wl_seat version taken, which its wl_pointer has too: 5, the
    /// first with wl_pointer.frame (2016). Every pointer event is reported at
    /// its frame; an older pointer would need a second path through input.
    /// </summary>
    public const uint MinSeatVersion = WlPointer.Listener.FrameSince;

    /// <summary>The wl_seat version to bind when the compositor offers <paramref name="offered"/>; throws below <see cref="MinSeatVersion"/>.</summary>
    public static uint SeatVersionFor(uint offered) => offered >= MinSeatVersion
        ? Math.Min(offered, SeatVersion)
        : throw new InvalidOperationException(
            $"The compositor offers wl_seat version {offered}; bibui needs {MinSeatVersion} or later (wl_pointer.frame).");

    private readonly List<WindowEvent> _events = events;
    private readonly WaylandScaleAndCursor _cursor = cursor;

    /// <summary>The pointer's frame, and the one record of whether it is inside and its enter's serial: the cursor reads them.</summary>
    public readonly PointerFrame Frame = new(events);
    private readonly KeyRepeat _repeat = new();
    private readonly HashSet<uint> _keysDown = [];

    private GCHandle _self;
    private uint _seatName;
    private WlSeat _seat;
    private WlPointer _pointer;
    private WlKeyboard _keyboard;
    private XkbKeyboard? _xkb;
    private bool _keyboardFocused;
    private int _timerFd = -1;

    /// <summary>
    /// The serial of the latest wl_keyboard.enter, wl_keyboard.key or
    /// wl_pointer.button, or 0 before any (a compositor's serials start at 1):
    /// what the clipboard quotes in wl_data_device.set_selection, which a
    /// compositor ignores without a recent serial.
    /// </summary>
    public uint LastSerial { get; private set; }

    /// <summary>What the keyboard holds now; nothing while the window does not have it.</summary>
    public KeyModifiers HeldModifiers =>
        _keyboardFocused && _xkb is not null ? _xkb.HeldModifiers : KeyModifiers.None;

    /// <summary>The seat's pointer, or a null proxy while there is none: the cursor is shown on it.</summary>
    public WlPointer Pointer => _pointer;

    /// <summary>The seat, or a null proxy while there is none: the clipboard's data device is made on it.</summary>
    public WlSeat Seat => _seat;

    /// <summary>True when the global <paramref name="name"/> is the seat input bound.</summary>
    public bool IsSeat(uint name) => !_seat.IsNull && name == _seatName;

    /// <summary>The key-repeat timerfd for the host to poll, or -1 while there is none.</summary>
    public int RepeatFd => _timerFd;

    /// <summary>The repeat schedule; repeat_info sets it.</summary>
    internal KeyRepeat Repeat => _repeat;

    /// <summary>A keyboard compiled from names, standing in for the compositor's keymap — for tests, which have no compositor.</summary>
    internal void UseKeyboard(XkbKeyboard xkb)
    {
        _xkb?.Dispose();
        _xkb = xkb;
    }

    // ── Globals ──────────────────────────────────────────────────────────────

    public bool TryBind(WlRegistry registry, uint name, string iface, uint version)
    {
        if (iface != WlSeat.InterfaceName || !_seat.IsNull) return false; // the first seat only
        if (!_self.IsAllocated) _self = GCHandle.Alloc(this);
        _seatName = name;
        _seat = registry.Bind<WlSeat>(name, SeatVersionFor(version));
        _seat.AddListener(SeatListener, Data);
        return true;
    }

    public void OnGlobalRemove(uint name)
    {
        if (!IsSeat(name)) return;
        DropKeyboard();
        DropPointer();
        ReleaseSeat();
    }

    /// <summary>Destroys whatever it bound; copes with having bound nothing, and with being called twice.</summary>
    public void Destroy()
    {
        DropKeyboard();
        DropPointer();
        ReleaseSeat();
        _xkb?.Dispose();
        _xkb = null;
        if (_timerFd >= 0) Libc.close(_timerFd);
        _timerFd = -1;
        if (_self.IsAllocated) _self.Free();
    }

    private void* Data => (void*)GCHandle.ToIntPtr(_self);

    private void ReleaseSeat()
    {
        if (_seat.IsNull) return;
        if (_seat.Version >= WlSeat.ReleaseSince) _seat.Release();
        else _seat.DestroyProxy();
        _seat = default;
    }

    // ── Devices ──────────────────────────────────────────────────────────────

    private void OnCapabilities(WlSeat.Capability caps)
    {
        bool pointer = (caps & WlSeat.Capability.Pointer) != 0;
        bool keyboard = (caps & WlSeat.Capability.Keyboard) != 0;

        if (pointer && _pointer.IsNull)
        {
            _pointer = _seat.GetPointer();
            _pointer.AddListener(PointerListener, Data);
            _cursor.AttachPointer(_pointer);
        }
        else if (!pointer) DropPointer();

        if (keyboard && _keyboard.IsNull)
        {
            _keyboard = _seat.GetKeyboard();
            _keyboard.AddListener(KeyboardListener, Data);
        }
        else if (!keyboard) DropKeyboard();
    }

    private void DropPointer()
    {
        if (_pointer.IsNull) return;
        Frame.Leave(HeldModifiers);
        _cursor.DetachPointer();
        if (_pointer.Version >= WlPointer.ReleaseSince) _pointer.Release();
        else _pointer.DestroyProxy();
        _pointer = default;
    }

    private void DropKeyboard()
    {
        if (_keyboard.IsNull) return;
        if (_keyboardFocused) LoseFocus();
        if (_keyboard.Version >= WlKeyboard.ReleaseSince) _keyboard.Release();
        else _keyboard.DestroyProxy();
        _keyboard = default;
    }

    // ── Keyboard ─────────────────────────────────────────────────────────────

    private void OnKeymap(WlKeyboard.KeymapFormat format, int fd, uint size)
    {
        try
        {
            if (format != WlKeyboard.KeymapFormat.XkbV1 || size == 0) return;
            var xkb = Xkb();
            if (xkb is null) return;
            // Version 7 and later require MAP_PRIVATE: the compositor may share one fd.
            nint map = Libc.mmap(0, size, Libc.PROT_READ, InputLibc.MAP_PRIVATE, fd, 0);
            if (map == Libc.MAP_FAILED) return;
            try { xkb.LoadKeymap((byte*)map, size, composeLocale: null); }
            finally { Libc.munmap(map, size); }
        }
        finally
        {
            Libc.close(fd);
        }
    }

    /// <summary>The xkb keyboard, made on the first keymap; null on a machine without libxkbcommon, where keys still report but type nothing.</summary>
    private XkbKeyboard? Xkb() => _xkb ??= XkbNative.IsAvailable ? XkbKeyboard.Create() : null;

    internal void OnKeyboardEnter()
    {
        // The keys already held as focus arrives are not pressed here: GLFW
        // ignores them too, and reporting them would fire their shortcuts.
        _keyboardFocused = true;
    }

    internal void OnKeyboardLeave()
    {
        if (_keyboardFocused) LoseFocus();
    }

    /// <summary>
    /// Focus went elsewhere: what was held is released — keys, then buttons —
    /// the repeat stops, a half-typed Compose sequence is dropped, and
    /// FocusLost says so. GLFW's order on losing focus.
    /// </summary>
    private void LoseFocus()
    {
        _keyboardFocused = false;
        foreach (var code in _keysDown) _events.Add(WindowEvent.KeyRelease(KeyFor(code), HeldModifiers));
        _keysDown.Clear();
        _repeat.Stop();
        ArmRepeat();
        _xkb?.ResetCompose();
        _xkb?.UpdateMask(0, 0, 0, 0);
        Frame.ReleaseAll(HeldModifiers);
        _events.Add(WindowEvent.FocusLost());
    }

    private Key KeyFor(uint code) =>
        _xkb is { HasKeymap: true } xkb ? xkb.KeyFor(code) : KeyTable.FromEvdev(code);

    internal void OnKey(uint code, WlKeyboard.KeyState state)
    {
        if (state == WlKeyboard.KeyState.Released)
        {
            if (!_keysDown.Remove(code)) return;
            _events.Add(WindowEvent.KeyRelease(KeyFor(code), HeldModifiers));
            _repeat.Release(code);
            ArmRepeat();
            return;
        }
        if (state != WlKeyboard.KeyState.Pressed) return; // Repeated (v10) is not asked for

        _keysDown.Add(code);
        _events.Add(WindowEvent.KeyPress(KeyFor(code), HeldModifiers));
        Span<byte> text = stackalloc byte[XkbKeyboard.MaxText];
        if (_xkb is { } typing) EmitText(text[..typing.Press(code, text)]);

        // GLFW's rule: a key that repeats takes the repeat over; one that does
        // not (a modifier) leaves the held key repeating.
        if (_xkb is { HasKeymap: true } xkb && xkb.Repeats(code))
        {
            _repeat.Press(code, NowMs());
            ArmRepeat();
        }
    }

    /// <summary>
    /// Reports typed <paramref name="utf8"/> as one <see cref="WindowEventKind.KeyChar"/>
    /// per character: an emoji is one, and half of one types nothing.
    /// </summary>
    internal void EmitText(ReadOnlySpan<byte> utf8)
    {
        while (!utf8.IsEmpty)
        {
            Rune.DecodeFromUtf8(utf8, out var r, out int used); // invalid bytes come out as U+FFFD
            _events.Add(WindowEvent.Text(r));
            utf8 = utf8[used..];
        }
    }

    // ── Repeat ───────────────────────────────────────────────────────────────

    /// <summary>
    /// The repeat timer fired: the host saw <see cref="RepeatFd"/> readable.
    /// For each repeat due, the held key goes down again (a
    /// <see cref="WindowEvent.KeyRepeat"/>, so a held Backspace or arrow
    /// repeats) and types its text again — its text now, so Shift pressed
    /// mid-repeat changes case — as GLFW reports a repeat; then it arms the
    /// timer for the next.
    /// </summary>
    public void OnRepeatTimer()
    {
        if (_timerFd < 0) return;
        ulong expirations;
        Libc.read(_timerFd, &expirations, sizeof(ulong)); // drain; the schedule counts, not the fd
        if (_repeat.Key is uint code && _keyboardFocused)
        {
            int n = _repeat.Take(NowMs());
            Span<byte> text = stackalloc byte[XkbKeyboard.MaxText];
            for (int i = 0; i < n; i++)
            {
                _events.Add(WindowEvent.KeyRepeat(KeyFor(code), HeldModifiers));
                if (_xkb is { } xkb) EmitText(text[..xkb.Text(code, text)]);
            }
        }
        ArmRepeat();
    }

    /// <summary>Arms the timerfd for the next repeat, or disarms it when none is due.</summary>
    private void ArmRepeat()
    {
        if (_repeat.NextDue is not double due)
        {
            if (_timerFd >= 0) SetTimer(0);
            return;
        }
        if (_timerFd < 0)
        {
            _timerFd = InputLibc.timerfd_create(InputLibc.CLOCK_MONOTONIC, InputLibc.TFD_CLOEXEC | InputLibc.TFD_NONBLOCK);
            if (_timerFd < 0) throw new InvalidOperationException($"timerfd_create failed: errno {Libc.Errno}");
        }
        // Relative, and never zero: a zero it_value disarms.
        SetTimer(Math.Max(1L, (long)((due - NowMs()) * 1_000_000.0)));
    }

    private void SetTimer(long ns)
    {
        var spec = new InputLibc.ITimerSpec { ValueSec = ns / 1_000_000_000L, ValueNsec = ns % 1_000_000_000L };
        InputLibc.timerfd_settime(_timerFd, 0, &spec, null);
    }

    private static double NowMs() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

    // ── Listeners ────────────────────────────────────────────────────────────
    // A listener that throws would unwind through libwayland. One bad event
    // must not take input down, so Guard traces it and goes on. Its bodies are
    // static lambdas given their arguments: nothing is allocated per event.

    private static WaylandInput Self(void* data) => (WaylandInput)GCHandle.FromIntPtr((nint)data).Target!;

    private static void Guard<T>(void* data, T args, Action<WaylandInput, T> body)
    {
        try { body(Self(data), args); }
        catch (Exception e) { Trace.TraceError($"[wayland input] {e}"); }
    }

    private static readonly WlSeat.Listener* SeatListener =
        WlSeat.Listener.Create(new() { Capabilities = &OnSeatCapabilities });

    private static readonly WlPointer.Listener* PointerListener = WlPointer.Listener.Create(new()
    {
        Enter = &OnPointerEnter, Leave = &OnPointerLeave, Motion = &OnPointerMotion, Button = &OnPointerButton,
        Axis = &OnPointerAxis, Frame = &OnPointerFrame, AxisDiscrete = &OnPointerAxisDiscrete, AxisValue120 = &OnPointerAxisValue120,
    });

    private static readonly WlKeyboard.Listener* KeyboardListener = WlKeyboard.Listener.Create(new()
    {
        Keymap = &OnKeyboardKeymap, Enter = &OnKeyboardEnter, Leave = &OnKeyboardLeave, Key = &OnKeyboardKey,
        Modifiers = &OnKeyboardModifiers, RepeatInfo = &OnKeyboardRepeatInfo,
    });

    [UnmanagedCallersOnly]
    private static void OnSeatCapabilities(void* data, WlSeat seat, WlSeat.Capability caps) =>
        Guard(data, caps, static (s, caps) => s.OnCapabilities(caps));

    [UnmanagedCallersOnly]
    private static void OnPointerEnter(void* data, WlPointer pointer, uint serial, WlSurface surface, WlFixed x, WlFixed y) =>
        Guard(data, (serial, x: (float)x.ToDouble(), y: (float)y.ToDouble()), static (s, a) =>
        {
            s.Frame.Enter(a.serial, a.x, a.y);
            s._cursor.OnPointerEnter(s._pointer, a.serial);
        });

    [UnmanagedCallersOnly]
    private static void OnPointerLeave(void* data, WlPointer pointer, uint serial, WlSurface surface) =>
        Guard(data, 0, static (s, _) => s.Frame.Leave(s.HeldModifiers));

    [UnmanagedCallersOnly]
    private static void OnPointerMotion(void* data, WlPointer pointer, uint time, WlFixed x, WlFixed y) =>
        Guard(data, (x: (float)x.ToDouble(), y: (float)y.ToDouble()), static (s, a) => s.Frame.Motion(a.x, a.y));

    [UnmanagedCallersOnly]
    private static void OnPointerButton(void* data, WlPointer pointer, uint serial, uint time, uint button, WlPointer.ButtonState state) =>
        Guard(data, (serial, button, state), static (s, a) =>
        {
            s.LastSerial = a.serial;
            s.Frame.Button(a.button, a.state == WlPointer.ButtonState.Pressed);
        });

    [UnmanagedCallersOnly]
    private static void OnPointerAxis(void* data, WlPointer pointer, uint time, WlPointer.Axis axis, WlFixed value) =>
        Guard(data, (axis, value: (float)value.ToDouble()), static (s, a) => s.Frame.AxisValue(a.axis == WlPointer.Axis.HorizontalScroll, a.value));

    [UnmanagedCallersOnly]
    private static void OnPointerAxisDiscrete(void* data, WlPointer pointer, WlPointer.Axis axis, int discrete) =>
        Guard(data, (axis, discrete), static (s, a) => s.Frame.AxisDiscrete(a.axis == WlPointer.Axis.HorizontalScroll, a.discrete));

    [UnmanagedCallersOnly]
    private static void OnPointerAxisValue120(void* data, WlPointer pointer, WlPointer.Axis axis, int value120) =>
        Guard(data, (axis, value120), static (s, a) => s.Frame.AxisValue120(a.axis == WlPointer.Axis.HorizontalScroll, a.value120));

    [UnmanagedCallersOnly]
    private static void OnPointerFrame(void* data, WlPointer pointer) =>
        Guard(data, 0, static (s, _) => s.Frame.Frame(s.HeldModifiers));

    [UnmanagedCallersOnly]
    private static void OnKeyboardKeymap(void* data, WlKeyboard keyboard, WlKeyboard.KeymapFormat format, int fd, uint size) =>
        Guard(data, (format, fd, size), static (s, a) => s.OnKeymap(a.format, a.fd, a.size));

    [UnmanagedCallersOnly]
    private static void OnKeyboardEnter(void* data, WlKeyboard keyboard, uint serial, WlSurface surface, WlArray* keys) =>
        Guard(data, serial, static (s, serial) =>
        {
            s.LastSerial = serial;
            s.OnKeyboardEnter();
        });

    [UnmanagedCallersOnly]
    private static void OnKeyboardLeave(void* data, WlKeyboard keyboard, uint serial, WlSurface surface) =>
        Guard(data, 0, static (s, _) => s.OnKeyboardLeave());

    [UnmanagedCallersOnly]
    private static void OnKeyboardKey(void* data, WlKeyboard keyboard, uint serial, uint time, uint key, WlKeyboard.KeyState state) =>
        Guard(data, (serial, key, state), static (s, a) =>
        {
            s.LastSerial = a.serial;
            s.OnKey(a.key, a.state);
        });

    [UnmanagedCallersOnly]
    private static void OnKeyboardModifiers(void* data, WlKeyboard keyboard, uint serial, uint depressed, uint latched, uint locked, uint group) =>
        Guard(data, (depressed, latched, locked, group), static (s, a) => s._xkb?.UpdateMask(a.depressed, a.latched, a.locked, a.group));

    [UnmanagedCallersOnly]
    private static void OnKeyboardRepeatInfo(void* data, WlKeyboard keyboard, int rate, int delay) =>
        Guard(data, (rate, delay), static (s, a) => s.Repeat.SetInfo(a.rate, a.delay));
}

/// <summary>The libc calls key repeat and the keymap need beyond <see cref="Libc"/>'s.</summary>
internal static unsafe class InputLibc
{
    private const string C = "libc";

    public const int MAP_PRIVATE = 2;
    public const int CLOCK_MONOTONIC = 1;
    public const int TFD_CLOEXEC = 0x80000, TFD_NONBLOCK = 0x800;

    /// <summary>struct itimerspec on LP64: interval, then value, each { time_t sec; long nsec; }.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct ITimerSpec
    {
        public long IntervalSec, IntervalNsec, ValueSec, ValueNsec;
    }

    [DllImport(C, ExactSpelling = true)] public static extern int timerfd_create(int clockid, int flags);
    [DllImport(C, ExactSpelling = true)] public static extern int timerfd_settime(int fd, int flags, ITimerSpec* newValue, ITimerSpec* oldValue);
}

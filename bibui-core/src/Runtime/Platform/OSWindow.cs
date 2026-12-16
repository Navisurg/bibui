namespace Bibui.Core.Runtime.Platform;

/// <summary>
/// The OS layer below the UI: every way from bibui into the OS, for one window.
/// A platform fills in the hooks once, when it opens its window, by binding its
/// own methods (<c>SetClipboardText = window.SetClipboardText</c>); the app
/// hands it to the runtime once (<c>runtime.OS = window.OS</c>), and core and
/// the app both call it directly. There is no global: one per window.
///
/// <para>Every call is a <c>Get…</c>, which returns what the OS holds now and
/// changes nothing, or a <c>Set…</c>, which relays an intent in bibui's terms.
/// When a <c>Set…</c> reaches the OS is the platform's choice, and no caller
/// keeps what it last sent to compare. <see cref="Wake"/> is the one exception.</para>
///
/// <para>A null hook is one this host cannot do, and its caller's answer for
/// nothing applies: no text pasted, nothing copied, the pointer unchanged, no
/// wake. <c>default</c> is a window with no OS at all, as a headless runtime
/// has. A test hands the runtime one of fakes, or replaces a single hook
/// (<c>runtime.OS.SetClipboardText = …</c>).</para>
/// </summary>
public struct OSWindow
{
    /// <summary>The clipboard's text now, read when Ctrl+V becomes a paste.</summary>
    public GetClipboardTextHook? GetClipboardText;

    /// <summary>
    /// The MIME types the clipboard offers now: read when Ctrl+V becomes a
    /// paste, and by <c>BibUiEvent.MimeTypesFromEvent</c>. A paste reads the
    /// text only when they include a text type; on a host that cannot list them
    /// (null) it reads the text as before.
    /// </summary>
    public GetClipboardTypesHook? GetClipboardTypes;

    /// <summary>
    /// The MIME types the drag over the window offers, while it is over it and
    /// in the frame it is dropped in: read by <c>BibUiEvent.MimeTypesFromEvent</c>
    /// for a drop, and by a box deciding how to look while it is dragged over.
    /// </summary>
    public GetDropTypesHook? GetDropTypes;

    /// <summary>
    /// The text of the drop the runtime is turning into a paste: read by the
    /// platform at the drop, and asked for by the runtime once, for its
    /// <c>PasteData</c>.
    /// </summary>
    public GetDropTextHook? GetDropText;

    /// <summary>Copy: called by a text field when it handles Ctrl+C or Ctrl+X.</summary>
    public SetClipboardTextHook? SetClipboardText;

    /// <summary>The pointer's shape over the window.</summary>
    public SetCursorHook? SetCursor;

    /// <summary>
    /// Ends the platform's wait for events, so a frame asked for is drawn. The
    /// one hook called from any thread at any time, so a platform's must be
    /// non-blocking and thread-safe. Only the runtime calls it
    /// (<see cref="BibuiRuntime.RequestFrame"/>); app code calls
    /// <c>RequestFrame</c>, never <c>Wake</c>.
    /// </summary>
    public WakeHook? Wake;
}

/// <summary>The clipboard's text now; empty when it holds none.</summary>
public delegate string GetClipboardTextHook();

/// <summary>
/// The MIME types the clipboard offers now, in the order its owner listed them;
/// empty when it holds nothing. The span is the platform's and lives until the
/// next frame. It reads what the platform already knows: no round trip to the
/// clipboard's owner.
/// </summary>
public delegate ReadOnlySpan<string> GetClipboardTypesHook();

/// <summary>
/// The MIME types the drag over the window offers, in the order its owner listed
/// them; empty with no drag. The span is the platform's and lives until the next
/// frame. No round trip to the drag's owner.
/// </summary>
public delegate ReadOnlySpan<string> GetDropTypesHook();

/// <summary>
/// The text of the last drop: its <c>text/uri-list</c> when it offers one, else
/// its text; empty with none. Valid in the frame the drop is delivered in.
/// </summary>
public delegate string GetDropTextHook();

/// <summary>
/// Puts <paramref name="text"/> on the clipboard, in whatever formats this OS
/// offers for text. The span is the caller's and lives only for the call (a
/// text field's is a slice of its text); a platform that keeps it copies it.
/// </summary>
public delegate void SetClipboardTextHook(ReadOnlySpan<char> text);

/// <summary>Shows <paramref name="shape"/> while the pointer is over the window, as the nearest shape this OS has.</summary>
public delegate void SetCursorHook(CursorShape shape);

/// <summary>Makes the window's wait for events return. Any thread; non-blocking.</summary>
public delegate void WakeHook();

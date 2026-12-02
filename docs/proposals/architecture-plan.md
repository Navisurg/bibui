# Plan: bibui in line with its architecture document

`docs/architecture.md` describes what bibui should be. This plan brings the
code and that document into agreement, and then builds a review process on top
of it, so an issue can lead to a PR that is reviewed against the document
rather than against memory.

The fixes themselves are listed in
[architecture-fixes.md](architecture-fixes.md).

## Steps

| # | Step | Output | Done when | Status |
|---|---|---|---|---|
| 1 | Write the list of fixes | `architecture-fixes.md` | Every place where the code or the document is wrong is listed, with its fix, or marked as deferred debt | Done |
| 2 | Review the list of fixes | Comments on step 1 | Each fix is accepted, changed or moved to deferred | Done |
| 3 | Finish the architecture document | `architecture.md` | No placeholders left: non-goals, checklist, layer sections, known debt; every statement true of the code after step 4, or marked as target | Later: the G items wait until after step 4 |
| 4 | Fix the fixes | One PR per group in `architecture-fixes.md` | Every "fix now" item is merged, and the document needs no "today it…" notes for them | |
| 5 | Design the review process | A proposal | Goals, the checklist, issue and PR templates, an agent entry file, and which checks CI runs are agreed | |
| 6 | Implement the review process | Templates, agent file, CI checks | They are in the repository and used on a trial issue | |
| 7 | Review the open PRs | Reviews | Each open PR is rebased onto the fixed code and reviewed with the process from step 6 | |

## How we work

- **The document leads, the code follows.** A change of mind during step 4 is
  made in `architecture.md` first, then in the code.
- **The fixes are small PRs, grouped by bridge.** The groups in
  `architecture-fixes.md` are meant to merge one at a time, each leaving bibui
  building and its tests passing.
- **Open PRs wait.** The PRs that touch the same bridges (the clipboard by MIME
  type, files dropped on a box, the pointer's shape) are reviewed in step 7,
  after they are rebased onto the fixed code. They are not reworked before then.
- **Breaking changes break, for now.** While bibui does not follow semantic
  versioning, a fix removes or changes public API directly, with no
  deprecation first. When bibui follows it again, fixes deprecate first, as
  `docs/versioning.md` describes. Each
  breaking change is marked **Breaking** in `CHANGELOG.md`, with what a caller
  uses instead.

## First change: `OSWindow`

The first change made to follow the rules. It replaces the separate window
delegates on the runtime with the OS layer the rules describe, and adds no new
feature: every call it introduces exists today in another form. The open PRs
that touch the OS (the clipboard by MIME type, files dropped on a box, the
pointer's shape) are then rebased onto it, and add their features as new
`Get…`/`Set…` calls and events.

It covers fix groups A, B and C in `architecture-fixes.md`, following the rules
as they now stand; where those groups still describe tells in `EndBuild` or a
`ClipboardContent`, this section replaces them.

### What it adds

```csharp
// One per window. Filled in by the platform when the window opens; a hook a
// platform cannot provide stays null (rule A8).
public struct OSWindow
{
    public GetClipboardTextHook? GetClipboardText;   // the clipboard's text now, or empty
    public SetClipboardTextHook? SetClipboardText;   // put this text on the clipboard
    public SetCursorHook? SetCursor;                 // show this pointer shape
    public WakeHook? Wake;                           // any thread; only RequestFrame calls it
}
```

- **Where it lives:** in `bibui-core`'s `Runtime.Platform` namespace for now,
  beside `WindowEvent` and `WindowFrame`. Moving the window's vocabulary into an
  OS layer project of its own is rule A2's known debt, and a later change.
- **Who holds it:** the platform window builds it once, binding its own methods
  (`SetClipboardText = window.SetClipboardText`). The app holds the instance;
  core is handed it once when the window is connected, and the app may call it
  directly for its own decisions.
- **What calls it:** a text field calls `os.SetClipboardText(selection)` when it
  handles Ctrl+C or Ctrl+X; core calls `os.GetClipboardText()` when it turns
  Ctrl+V into a paste (in `ApplyInput`, where `ClipboardGet` is read today).
  `RequestFrame` calls `Wake`. When each call reaches the OS is the platform's
  choice (rule P10).
- **The platforms already have these calls:** Silk, Wayland and the browser
  each have `GetClipboardText`, `SetClipboardText`, `SetCursor` and `Wake`.
  The change binds them; it does not write them. Their `GetClipboardText`
  returns `null` for nothing today, and returns an empty string instead (A8).
- **The cursor:** `SetCursor` is bound now, since all three windows already
  have one, so the cursor feature later only adds the build's side.

### What it removes

- `runtime.WindowClipboard` (the tuple of `Func`/`Action`) and
  `runtime.ClipboardGet`/`ClipboardSet` (the second override): replaced by the
  clipboard hooks. A test sets its own hooks in the `OSWindow` it hands the
  runtime.
- `runtime.WakeUp`: replaced by `OSWindow.Wake`. App code keeps calling
  `RequestFrame`.
- The wiring in the five `bibui-apps/*` packages and `samples/counter-browser`
  (`runtime.WakeUp = …`, `runtime.WindowClipboard = …`) becomes one line that
  hands the window's `OSWindow` to the runtime.

Each removal is made directly, with no deprecation first, and marked
**Breaking** in `CHANGELOG.md` with what a caller uses instead.

### Rules it follows

A3 (hooks in a struct, set up once), A8 (a missing hook is null, and core has
an answer for it), S1 (no caller keeps what it last sent), P9 (one `OSWindow`
per window, no global), P10 (immediate mode, timing is the platform's), P11
(every call a `Get…` or `Set…`, `Wake` the exception), P12 (a host that cannot
leaves a hook null; no other platform changes), P14 (tested without a real OS).

### Tests

- Runtime tests with a fake `OSWindow`: Ctrl+C and Ctrl+X call
  `SetClipboardText` with the selected text; Ctrl+V reads `GetClipboardText`; a
  runtime with no hooks copies nothing and pastes nothing, without failing;
  `RequestFrame` calls `Wake`.
- Each platform's own tests where it has them (the Wayland fake wire) for its
  hooks.
- The pixel fixtures unchanged: nothing is drawn differently.

### Documentation it updates

`docs/concepts.md`, `docs/app-packages.md` and `docs/browser.md` (which tell
readers to set `WakeUp` and `WindowClipboard`), the `OSWindow` section of
`architecture.md` (which still describes tells in `EndBuild`), and the
CHANGELOG.

### Not in it

Clipboard types other than text, drag and drop, the build asking for a cursor,
the window's title: these are the open PRs' features, or later ones, added on
top of `OSWindow` once it exists.

## Decided so far

- The OS layer is `OSWindow`: one instance per window, passed to whoever needs
  it (core and the app call it directly), with hooks each platform implements.
  There is no global. `WindowFrame` and the events stay `BeginBuild`'s
  arguments.
- `OSWindow`'s API is immediate mode: a call relays what the caller wants at
  that call. When and how it reaches the OS is the platform's choice; no caller
  keeps what it last sent, to compare.
- Every `OSWindow` call is a `Get…` (returns what the OS holds now) or a `Set…`
  (relays an intent). Results of OS work started earlier become available at
  BeginFrame, held on `OSWindow`.
- `Wake` is the one `OSWindow` call that may come from any thread, and only
  `RequestFrame` makes it.
- Hooks are named delegate types in structs, never interfaces.
- Desktop services (the file chooser, and later others) are one project, with a
  layer per OS chosen at compile time, and an immediate mode API.
- The layer cycles inside `bibui-core` are known debt, fixed later. No new
  cycle is allowed.
- `Box.Draw` set to a lambda every frame is known debt, fixed later.
- Interfaces are allowed for performance and type constraints (the managed
  rasteriser's struct sinks), never to say what something is or can do
  (`IDrawable`, `IKeyboard`, `IInput`).
- The browser platform is largely vibe-coded, with little control. It stays
  as it is, outside the document's guarantees, until it is reviewed.

## Open

Nothing yet.

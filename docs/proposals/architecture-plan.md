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
- **Breaking changes follow `docs/versioning.md`.** Each fix says whether it
  breaks the public API; those land as deprecations first where the versioning
  rules ask for it.

## Decided so far

- The window layer below the UI is one struct of hooks per window,
  `OSWindow`, set on the runtime once when the window is connected. Core calls
  down into it. `WindowFrame` and the events stay `BeginBuild`'s arguments.
- Tells carry intent in bibui's terms; the platform interprets it. Copy hands
  over a `ClipboardContent` of a kind (text) in a runtime-owned `BibuiStr`,
  and the platform chooses its OS's formats.
- Hooks are named delegate types in structs, never interfaces. Asks are named
  `Get…` and run during the build in response to an event; tells are named
  `Set…` and run in `EndBuild`.
- Wake is a hook in `OSWindow`, the only one callable from any thread. App
  code calls `RequestFrame`.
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

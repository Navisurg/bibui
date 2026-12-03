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

## Decided so far

- The OS layer is `OSWindow`: one set of hooks per window, set once by the
  platform, passed to whoever needs it (core and the app call it directly),
  with hooks each platform implements. There is no global. `WindowFrame` and
  the events stay `BeginBuild`'s arguments.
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

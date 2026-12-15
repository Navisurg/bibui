# bibui rules

The rules a change to bibui follows. Each rule is one plain statement, followed
by what breaking it looks like in a diff, any stated exception, whether a break
blocks a merge, and a link to the part of [architecture.md](architecture.md)
that explains it.

**Blocking** means a break stops the merge; **advice** means a reviewer may
accept it with a reason. Where a rule names **known debt**, today's code breaks
it, and a change neither copies the debt nor fixes it on the side.

Every rule applies to all of bibui (core, text, the platforms, the renderers,
desktop services), except groups K and T, which are for one project each.

A rule may have exceptions. A PR that deviates from a rule says so and why, and
a reviewer pays close attention to it.

Sometimes following one rule means breaking another, or a rule seems not to
fit. That is allowed, but the PR names the rules involved and why it chose as
it did, so a reviewer can decide.

## N. Fit

This section covers a set of rule to determine whether a change fits for Bibui
as a library, or if it should be defined in your application layer.

**N1. bibui covers what a person sees and does, and stops there.** That
includes what a person does through the OS: input, the clipboard and drag and
drop in the window (platform integration), and OS UI outside it, such as a file
chooser, a notification or opening a link (desktop services). It stops at what
the app does with the result: a file chooser returns paths; reading the file is
the app's. bibui's APIs are immediate mode and composable, so an app joins them
with its own layers (storage, files, network, background work) in its own
code. bibui provides none of those layers, and is not changed to make one app's
integration easier.
- *The test:* does a person see it, or do it? If not, it is the app's.
- *Breaks it:* a non-UI API in bibui (file system, storage, network, database,
  async); an OS feature no person sees or does (watching files, background
  sync); a desktop service that goes on past the person's part (a file chooser
  that also opens the file); a change whose reason is fitting a particular
  app's systems.
- *Blocking.* → [Any Non UI related API](architecture.md#any-non-ui-related-api), [bibui and apps use the same primitives](architecture.md#bibui-and-apps-use-the-same-primitives)

**N2. Change bibui only as a last resort.** Before a PR, the author has made
sure the problem cannot be solved by composing bibui's API, or by new functions
and data structures in the app. A PR is for a clear missing capability: what
cannot be built on top of bibui at all. The PR says what was tried in app code
and why it falls short.
- *Breaks it:* a PR whose need could be met in the app; a PR for style, naming,
  ergonomics, convenience overloads or a nicer way to do what is already
  possible.
- *Deprioritised, and may be closed.* → [bibui and apps use the same primitives](architecture.md#bibui-and-apps-use-the-same-primitives)

**N3. There are two node types, `Box` and `Text`.** Everything else is
composed from them.
- *Breaks it:* a new `UiNode` subclass, or a new kind of node in the tree.
- *Blocking.* → [Core bibui project](architecture.md#core-bibui-project)

**N4. Built-in widgets are generic, common and reusable.** What one app needs
stays in that app.
- *Breaks it:* a widget, or an option on one, that serves a single app's case.
- *Advice.* → [Builtin widgets](architecture.md#builtin-widgets)

**N5. An app's code names no platform and no renderer.** Changing the compile
target moves it, unchanged, to another platform or renderer.
- *Breaks it:* a platform or renderer type in an app-facing API; app code that
  must change to switch target.
- *Blocking.* → [A typical bibui application](architecture.md#a-typical-bibui-application)

**N6. When a feature cannot be built on bibui, add the smallest missing
primitive, not the feature.** Name the primitive that would let the feature be
built in the app, or in a project above bibui. That primitive is the PR; the
feature is app code, or a later PR in a project of its own. It is the split
between `Box` and `Text` and the widgets built from them: the primitives are
bibui, and a widget belongs in bibui only when it serves every app. A feature
built from the primitives is a widget in that sense.
- *Signs that a change is a feature, not a primitive:* the feature's own words
  in core or a renderer; the same feature written once in every renderer; types
  or parameters only this feature uses; a PR that grows by thousands of lines.
- *Signs that it needs a new layer:* a concern with its own vocabulary that no
  existing layer needs, called by app code and by nothing in bibui. It becomes
  a project of its own that calls down into bibui; bibui knows nothing of it.
- *Breaks it:* a feature that an app could build from bibui's public API, added
  to bibui; a second route to a capability bibui already has.
- *Blocking.* → [bibui and apps use the same primitives](architecture.md#bibui-and-apps-use-the-same-primitives)

## A. Layers and data across boundaries

Where two layers meet, intent crosses as data that the other side interprets
(A4, A5). When code must call something that has several implementations it
does not know, it calls a hook (A3), and the hook's call carries data too.

**A1. Dependencies point down. No new cycle between projects or layers.**
- *Breaks it:* a project reference to a project above; a layer using a type
  from a layer above it; a new pair of layers using each other.
- *Known debt:* the Draw ⇄ Public and Public ⇄ Theming cycles, Draw using
  `WindowFrame`, platform and renderer projects referencing `bibui-core`.
- *Blocking.* → [Only Downwards Dependent Layer dependencies](architecture.md#only-downwards-dependent-layer-dependencies)

**A2. A type lives in the layer whose concern it is.** A project holds its
own layers' data structures and the operations on them, together. It does not
hold another concern's types because they were convenient to put there.
`bibui-core` is the UI; the window's vocabulary (`WindowEvent`, `WindowFrame`,
`CursorShape`, `OSWindow`) is the cross-platform OS layer's.
- *Breaks it:* a type added to a project that is not its concern; a project
  referenced only for a type that is not that project's concern.
- *Known debt:* the window's vocabulary lives in `bibui-core`, so every platform
  references core for it. It belongs in the cross-platform OS layer's project,
  which core and the platforms both use.
- *Advice.* → [Only Downwards Dependent Layer dependencies](architecture.md#only-downwards-dependent-layer-dependencies)

**A3. A hook is for calling code whose implementer the caller does not
know:** platform-independent code reaching what each platform fills in, as
`OSWindow` does. Hooks only cross layers, never within one. They are named
delegate types, grouped in a struct, set up once by the implementer. A hook is
called only through its struct, by the code that holds it; it is never passed
to a function.
- *Breaks it:* a hook within a layer, or one whose implementer the caller
  knows (one implementation, or the same project), for example to let tests
  swap it; a struct of hooks used as an interface, so each layer or test can
  implement it; `Func`/`Action` as a hook; a lambda made per frame for a hook;
  a hook as a lone field instead of in its struct; a hook passed as an argument
  (see C7).
- *Known debt:* `Box.Draw` set to a lambda every frame. Until it can carry
  data, a component may set it to a capturing lambda; this is the only place a
  per-frame closure is allowed.
- *Blocking.* → [Layers Are Immediate Mode](architecture.md#layers-are-immediate-mode-and-no-layer-mirrors-anothers-state)

**A4. Information crosses a boundary as a data structure, not through an
interface.** With data, a side that has nothing to say says nothing (A8). An
interface makes every implementer answer every member, so a side that cannot
must pretend or throw. A hook (A3) is the one kind of call that crosses, and
its call carries data: what it returns and what it takes are data structures,
not further calls or objects to call back.
- *Breaks it:* an interface one side implements and the other calls.
- *Blocking.* → [Cross Layer Data Flow](architecture.md#cross-layer-data-flow)

**A5. The producing side relays what happened or what it intends; the
receiving side interprets it.**
- *Breaks it:* the producer interpreting on the receiver's behalf: a platform
  counting clicks, a recorder emitting renderer-specific ops; an action done
  where it is asked for, instead of relayed as data (a kind and its fields) and
  handled in one place.
- *Blocking.* → [Cross Layer Data Flow](architecture.md#cross-layer-data-flow)

**A6. Only the receiver's vocabulary crosses.**
- *Breaks it:* a type, handle or enum of the producing side in the receiver's
  signatures: an OS handle in core, a `UiNode` or a theme in a renderer, a Skia
  type in a `DrawOp`.
- *Blocking.* → [Cross Layer Data Flow](architecture.md#cross-layer-data-flow)

**A7. To change what crosses a boundary, change its data structure.**
- *Breaks it:* information carried across by another route: a static, a
  global, an extra call beside the data structure.
- *Blocking.* → [Cross Layer Data Flow](architecture.md#cross-layer-data-flow)

**A8. Relaying nothing is always valid, and zero is a valid value.** The zero
value of anything that crosses a boundary (an event, a field, a hook, a handle)
means "nothing happened" or "not available", and the receiver has a defined
answer for it. The same holds for all bibui data: `default` of a bibui struct is
a valid, empty value, and an ask that has nothing returns an empty value, not a
`null` the caller must check. So
a side that cannot do something simply does not relay it. For example, a
platform without drag and drop never marks a pointer event as carrying a drag
and leaves `OSWindow.Drag` empty; core sees no drag, which it already handles,
and no code anywhere says "this platform has no drag and drop".
- *Breaks it:* an enum or struct whose default is a meaningful value; a field
  that must be set for the data to be valid; a hook that must be provided; a
  `NotSupportedException` for something a side cannot do.
- *Known debt:* `WindowEventKind`'s zero is `MouseDown`, so a default
  `WindowEvent` is a press; `MouseButton`'s zero is `Left`, and its values are
  GLFW's numbering, cast across by the Silk platform.
- *Blocking.* → (to write, in Cross Layer Data Flow)

**A9. Take the app's data in plain types.** A bibui API accepts what the app
already has: spans, strings, numbers, its own arrays. It does not make the app
convert into a bibui type to call it.
- *Breaks it:* an API taking a bibui wrapper type where a span or a number
  would do; a copy the app must make only to satisfy the signature.
- *Advice.* → (to write)

## S. State

**S1. Derive from state you already have.**
- *Breaks it:* a second copy of existing state; a state machine that must be
  kept in step with another.
- *Blocking.* → [Layers Are Immediate Mode](architecture.md#layers-are-immediate-mode-and-no-layer-mirrors-anothers-state)

**S2. No layer asks its caller to mirror state the caller already holds.** APIs
are immediate mode: the caller states what it wants each call.
- *Breaks it:* an API that needs an object created, kept in sync and destroyed
  to stand for something the caller already has (a checkbox object whose
  `Checked` follows the app's `bool`).
- *Blocking.* → [Layers Are Immediate Mode](architecture.md#layers-are-immediate-mode-and-no-layer-mirrors-anothers-state)

**S3. bibui never holds app state.** A component takes the value to draw and
returns what happened; the caller updates its own state.
- *Breaks it:* a component keeping the app's value between frames, or writing
  the caller's state itself.
- *Blocking.* → [Immediate mode API and Who State Management](architecture.md#immediate-mode-api-and-who-state-management)

**S4. A cache's key covers every input, and dropping the cache changes nothing
but time.** Caches are for performance, never for correctness.
- *Breaks it:* a cache that needs invalidating; a key missing an input that
  changes the answer. Caches are for performance.
- *Blocking.* → [What state bibui keeps, and why](architecture.md#what-state-bibui-keeps-and-why)

**S5. What a layer hands out from its per-frame buffers is valid until the
frame ends.**
- *Breaks it:* holding lines from `LinesFromText`, a text's glyphs or a hook's buffer past
  the end of the frame.
- *Blocking.* → [What state bibui keeps, and why](architecture.md#what-state-bibui-keeps-and-why)

**S6. Something that happened is counted as a generation, not kept as a
flag.** The side that sees it counts it up; the side that acts on it compares
it with a count of its own. Each count has one writer, nothing is lost when it
happens twice before anyone looks, and nothing has to be cleared.
- *Breaks it:* a flag set by one side that the other must remember to clear; a
  bool that loses an event when it happens again before it is read.
- *Advice.* → [Layers Are Immediate Mode](architecture.md#layers-are-immediate-mode-and-no-layer-mirrors-anothers-state)

## M. Memory

**M1. A steady frame allocates no managed garbage.**
- *Breaks it:* `new` of a class, a lambda that captures, LINQ, boxing or string
  building in code that runs every frame.
- *Allowed:* a capturing lambda for `Box.Draw` (see A3).
- *Blocking.* → [Don't Rely on the GC](architecture.md#dont-rely-on-the-gc)

**M2. Objects that come and go are reused through pools and free lists.**
- *Breaks it:* a class made per item and dropped for the GC.
- *Advice.* → [Don't Rely on the GC](architecture.md#dont-rely-on-the-gc)

**M3. A widget call allocates nothing of its own.** Widget state a widget needs
between frames is the caller's (a state object the caller holds and passes in);
memory it needs within a frame is the layer's per-frame buffers. The caller
decides where widget state lives. The runtime's own state (interaction state,
retained boxes, caches) is the runtime's.
- *Breaks it:* a widget renting or allocating its own buffers on every call;
  widget state a widget keeps for itself instead of in the caller's state
  object.
- *Blocking.* → [Don't Rely on the GC](architecture.md#dont-rely-on-the-gc)

**M4. Memory that shares a lifetime comes from an arena.** Things freed
together are pushed on one arena and freed together by popping it; temporary
memory comes from a scratch arena for the scope that needs it. Memory handed to
native code comes from an arena, not from an allocation per call.
- *Breaks it:* an allocation per item for things that die together; a buffer
  allocated, or an array pinned, for each native call.
- *Advice.* → [Don't Rely on the GC](architecture.md#dont-rely-on-the-gc)

**M5. Prefer nodes that carry their own links over collections that wrap
them.** A node type has its `Next` (and `Prev` where needed); a list is its
first and last node. Then it is plain which arena a node lives on, which list
it is in, and a freed node goes on a free list to be reused. Nodes are
`sealed` classes, linked by reference and reused through a free list, by
default (C4). Struct nodes linked by index are for memory that must be native
or contiguous: on an arena handed to native code, or bulk data iterated in
order.
- *Breaks it:* a `List<T>` of nodes that already form a list; a node allocated
  again instead of reused from a free list; a class node that is not sealed;
  state kept as flags on a node when it could be which list the node is on; a
  fixed capacity that makes "full" a failure path, where an arena and a free
  list would grow.
- *Advice.* → [Don't Rely on the GC](architecture.md#dont-rely-on-the-gc)

**M6. Unsafe calls and native resources are fine inside bibui, but the
public primitives and calls you use when you use bibui have a safe API.** The
pointer is made inside the call that needs it: memory crosses a public API as a
span, a `ref` or a handle such as `ArenaSlice<T>`, and native calls take it the
same way through `LibraryImport`.
- *Breaks it:* a public member that takes or returns a pointer, or that needs
  `unsafe` from the caller.
- *Advice.* → [Don't Rely on the GC](architecture.md#dont-rely-on-the-gc)

## C. Code style

**C1. No async/await, and no `Task` in an API.**
- *Breaks it:* an `async` method, an `await`, a `Task`-returning API.
- *Known debt:* `bibui-platform-portal`'s file chooser (fix D2 in
  [architecture-fixes.md](proposals/architecture-fixes.md)). The browser platform is
  outside the document's guarantees until it is reviewed.
- *Blocking.* → [No Async/Await](architecture.md#no-asyncawait)

**C2. Interfaces only for performance or as type constraints, never to say
what something is or can do.**
- *Breaks it:* `IDrawable`, `IKeyboard`, `IInput`, `IClipboard`; an interface
  with one implementation; an interface as the type of a field or parameter to
  make a test seam.
- *Allowed:* an interface used only as a generic constraint over structs, to
  specialise a hot loop (`ICoverageSink`).
- *Known debt:* `IPathStroker`, `IMaskBlur`.
- *Blocking.* → [Style of Data Structures](architecture.md#style-of-data-structures)

**C3. Few fat types, with a kind and flags, over many small types and
hierarchies.** A new kind of thing is a combination of flags and fields on the
existing type, or an entry in a table plus a function, not a new type. A
button is a box with flags.
- *Breaks it:* a new inheritance hierarchy; a small type per variant of one
  thing; a subclass to add a kind to an open set; virtual dispatch per element
  in a hot loop, where a switch on a kind or a table would do.
- *Advice.* → [Style of Data Structures](architecture.md#style-of-data-structures)

**C4. Structs for values, classes for things that are referred to.** A struct
is for what is copied: positions, rectangles, colours, keys, handles, and bulk
data written and read in order (a draw list's entries, GPU instances). A class
is for a node or fat state that other code refers to and that is reused
through a free list. A struct whose copies would be changed by mistake should
be a class.
- *Breaks it:* a node or long-lived state kept as a struct only to avoid a
  class, so that code reaches it through `ref` and indices and a copy changed by
  mistake goes unnoticed; a small value made a class.
- *Allowed:* struct nodes where their memory must be native or contiguous: on
  an arena handed to native code (its address as a callback's user data), or
  bulk data iterated in order.
- *Advice.* → [Style of Data Structures](architecture.md#style-of-data-structures)

**C5. A function that produces a thing reads like a pure function and is
named `ThingFromOtherThing`.** It works only on its arguments.
- *Advice.* → [General style](architecture.md#general-style)

**C6. Code paths are valid for any input; failures are data.** Zero and empty
inputs take the same path as any other. A failure becomes a sentinel or an empty
result, checked once at an entry point, not deep in the call stack. An
exception is only for a programmer's misuse at a public API's entry, or a
failure at the process's boundary.
- *Breaks it:* an exception as control flow; an exception for a missing
  capability (that is A8); `null` returned for "nothing"; the same check
  repeated at every level of a call stack.
- *Blocking.* → (to write)

**C7. A callback as a function argument is a warning sign and is reviewed
closely.** Behaviour that differs by platform or host lives behind an API made
for it, such as `OSWindow`, which the caller calls directly; not in a callback
passed down, and not in an interface.
- *Breaks it:* `FromKey(key, ctrl, shift, clipboard)`, which took a callback so
  it could read whichever clipboard the host had. `FromKey` decides that the
  key is a paste; the runtime reads the clipboard through `OSWindow`.
- *Allowed:* a static function that only builds a value from its arguments,
  such as `ResourceCache.FromKey`'s `produce`. The PR still names it.
- *Blocking.*

## E. Composition

These rules have no explanation section in `architecture.md` yet; it is to be
written.

**E1. Build bottom up, from primitives that compose.** Do not widen a code
path to handle more and more cases. A code path is either a generalisation that
handles many cases through data (one path, with the case expressed as a flag, a
kind or a field), or a primitive that usage code composes with other
primitives and builds on top of.
- *Breaks it:* changing a primitive to handle another case with a branch of its
  own, rather than as data its existing path already handles.
- *Breaks it:* a new type that only combines primitives for convenience, such
  as a node pool made of an arena and a free list. It hides the primitives it
  is made of, and so whose memory it is and how long it lives. The next caller
  that needs something slightly different changes the shared type for its own
  case, and the other callers pay for it. Use the primitives where they are
  needed, and combine them there.
- *Allowed:* flags that change behaviour inside a data transformation, such as
  the interaction flags in `bibui-core`; generalising a simple case so that one
  path, through data, handles the simple case and a broader set of inputs.
- *Blocking.* → (to write)

**E2. Pay only for what you use.** A caller that doesn't use a capability gets
the same work, allocations, cache keys and pixels as before it existed.
- *Breaks it:* the plain case's code path, cache key or per-call work changing
  for a feature it doesn't use; a fixture or benchmark of the plain case
  moving.
- *Blocking.* → (to write)

**E3. Cross-cutting options come from scope, not from every component.**
Theme, font, size and similar settings apply to a subtree.
- *Breaks it:* a component gaining a parameter for something its scope already
  provides.
- *Advice.* → (to write)

**E4. Domain knowledge lives at the highest layer that needs it.** Lower
layers and generic widgets stay generic.
- *Breaks it:* a generic layer or widget learning about one domain: Markdown,
  syntax, one app's data.
- *Known debt:* `StyledTextField` and the Markdown editor live in core (see
  the planned `bibui-widgets` project).
- *Blocking.* → (to write)

**E5. Larger work is a pipeline of stages, with a data type between each.** Each
stage is a `ThingFromOtherThing` and can be tested on its own.
- *Breaks it:* one function that parses, decides and draws.
- *Advice.* → (to write)

**E6. A mechanism needed twice becomes one parameterised piece, but not before
the second caller.** Write the usage code first; the shape to extract comes
from the code that uses it.
- *Breaks it:* a second copy of a mechanism with logic of its own, such as a
  cache or a hash table; an abstraction extracted with one caller.
- *Not this rule:* the same few lines of primitives in several places, such as
  taking a node from a free list or else pushing one on an arena. That is not a
  mechanism to extract; see E1.
- *Advice.* → (to write)

**E7. Continuous granularity: a higher-level function can be replaced by a few
calls to the lower-level ones it is built from.** The primitives a built-in
widget is made of are reachable by an app, so an app can build the same
widget, or a variant of it, without changing bibui. Implementation details may
stay private; the primitives may not.
- *Breaks it:* a built-in widget that depends on a primitive an app cannot
  reach; a mid-level function changed to suit one use, so another use loses its
  level.
- *A primitive, not a detail:* a data transformation a widget builds on, such
  as styling ranges into runs, or text into lines. It is public, so an app can
  build the same widget or measure what it draws.
- *Blocking.* → (to write)

**E8. Using one part does not require another.** Each part of bibui works on
its own: the runtime without `BibuiApp`, a widget without a particular theme, a
feature without a particular platform.
- *Breaks it:* a hidden requirement that using A means also using B.
- *Advice.* → (to write)

## P. Platform integration

**P1. Every OS feature takes one shape, by the sorting questions:** a
`WindowEvent`, a `WindowFrame` field, a claim on a box, a `Get…` or a `Set…`
on `OSWindow`, or a desktop service. The PR names it. A feature passes N1's test first: a person
sees it or does it.
- *Breaks it:* a shape outside the list; a PR that does not say which.
- *Blocking.* → [Sorting a feature](architecture.md#sorting-a-feature)

**P2. What the OS reports, and the results of OS work started earlier, become
available to bibui at BeginFrame.** Events and the window's state arrive as
`WindowEvent`s and `WindowFrame`; a result of earlier OS work is held on
`OSWindow`, for a `Get…` to read.
- *Breaks it:* a platform calling into the runtime; core polling the OS; a
  result of OS work reaching core in the middle of a frame.
- *Blocking.* → [The two directions](architecture.md#the-two-directions)

**P3. A platform reports in the vocabulary core already has.** A new
`WindowEventKind` only for something no existing kind describes.
- *Breaks it:* a new event kind for a variant of pointer or key input.
- *Blocking.* → [Platforms report, core interprets](architecture.md#platforms-report-core-interprets)

**P4. Events carry facts, not content.** Content the OS holds stays in the
platform, behind an ask, and the core or another layer can interpret the fact
however it likes.
- *Breaks it:* a list or a byte array on a `WindowEvent`.
- *Blocking.* → [Platforms report, core interprets](architecture.md#platforms-report-core-interprets)

**P5. A platform decides nothing that depends on the UI.**
- *Breaks it:* hit-testing, counting clicks, choosing a type for the app,
  debouncing or reordering events, in a platform.
- *Blocking.* → [Platforms report, core interprets](architecture.md#platforms-report-core-interprets)

**P6. Core interprets with the mechanisms it already has: hot, active, claims
and ask order.**
- *Breaks it:* bookkeeping for a feature beside hot and active (its own owner,
  its own hover); a parallel interaction system, or any other parallel
  system that mirros another parts state machine.
- *Blocking.* → [Platforms report, core interprets](architecture.md#platforms-report-core-interprets),
 [Layers Are Immediate Mode](architecture.md#layers-are-immediate-mode-and-no-layer-mirrors-anothers-state)

**P7. Only bibui's terms cross the OS boundary.** The platform translates the
OS's formats.
- *Breaks it:* a native handle, protocol object or platform enum in core; core
  parsing a format of one OS.
- *Blocking.* → [Only bibui's terms cross the OS boundary](architecture.md#only-bibuis-terms-cross-the-os-boundary)

**P8. What has a place in the UI is a claim on a box:** an `InteractionKinds`
flag and fields on `Interaction`.
- *Breaks it:* a window-wide event the app must route to a box by position.
- *Blocking.* → [Things in the UI are claims on boxes](architecture.md#things-in-the-ui-are-claims-on-boxes)

**P9. The OS layer is `OSWindow`: one set of hooks per window, set once by the
platform and passed to whoever needs it.** Core and the app call it
directly; there is no global.
- *Breaks it:* a call from core or the app to a platform by name; an OS feature
  reached by any other route than `OSWindow`; a global OS object.
- *Blocking.* → [OSWindow](architecture.md#oswindow)

**P10. `OSWindow`'s API is immediate mode.** A call relays what the caller wants
at that call: on Ctrl+C, the text field calls `os.SetClipboardText(selection)`. When and
how it reaches the OS is the platform's choice.
- *Breaks it:* a caller keeping a stateful object that must be kept in sync,
or some duplicate state to do diff-tracking to check if a call must be made.
- *Blocking.* → [OSWindow](architecture.md#oswindow)

**P11. Every `OSWindow` call is a `Get…` or a `Set…`.** A `Get…` returns what
the OS holds now; a `Set…` relays an intent. `Wake` is the one exception: it may
come from any thread, and only `RequestFrame` makes it.
- *Breaks it:* an `OSWindow` call named otherwise; a `Get…` that changes
  something; a `Set…` that returns the OS's state; app code calling `Wake`.
- *Blocking.* → [OSWindow](architecture.md#oswindow), [Wake](architecture.md#wake)

**P12. Hosts differ only in what they relay.** This follows from A4, A5, A6 and
A8: a host that cannot do something does not relay it, and core already has a
defined answer for nothing. So a feature may come to one platform first; the
others gain nothing yet, and change no code. A platform without drag and drop just never
produces a drag.
- *Breaks it:* a stub or an exception standing for a missing capability; a
  platform's names, types or notions in core or in the data that crosses (a
  Wayland serial on a `WindowEvent`); another platform's code having to change
  to keep working; a platform referring to another; core branching on which
  platform it runs on; an app-facing API that exists on one host only; no test
  of what core does when nothing is relayed.
- *The PR says* which hosts relay the feature.
- *Blocking.* → [Hosts differ](architecture.md#hosts-differ-so-the-contract-allows-less)

**P13. OS UI outside the window is a desktop service:** one project, one
immediate mode API, a layer per OS chosen at compile time. Core does not know
it. A service covers the person's part and returns plain data (a file chooser
returns paths); what the app does next is the app's.
- *Breaks it:* a desktop feature in core or in a platform window; a
  `Task`-based service API; a service that goes on past the person's part.
- *Blocking.* → [Desktop services](architecture.md#desktop-services-are-one-project-of-their-own)

**P14. A platform is tested on its transformations, without a real OS.**
Platform tests give the platform's transformations the OS's data (protocol
events, offers, bytes) and check the bibui data that comes out (`WindowEvent`s,
what an `OSWindow` call returns). Core and app code are tested with a test
`OSWindow`. Neither needs a seam inside the platform.
- *Breaks it:* a fake of the OS's protocol inside a platform that tests swap
  in, as an interface or a struct of hooks; a test that checks which calls a
  platform made instead of the data it produced; an integration whose only
  test needs a real window.
- *Blocking.* → [What a PR for an integration shows](architecture.md#what-a-pr-for-an-integration-shows)

**P15. An OS callback writes what happened into the node it is given; the
loop that owns the lists reads the nodes and acts.** The OS hands a callback
one pointer, its user data, and that pointer is the node. The callback records
the event in the node (a generation, S6, or the event's payload); the
platform's loop, which holds the lists and the rest of the platform's state,
interprets it in one place (A5).
- *Breaks it:* a callback that changes state outside its node (moves it between
  lists, queues work elsewhere); a pointer from a node back to its container or
  the window, kept so a callback can.
- *Advice.* → [Platform layer](architecture.md#platform-layer)

## K. bibui-core

**K1. Core never opens a window, calls a platform-specific OS API, or names a
platform or a renderer.** It reaches the OS only through `OSWindow`.
- *Blocking.* → [bibui-core, Never](architecture.md#never)

**K2. Core depends on no bibui project but `bibui-text`.**
- *Blocking.* → [bibui-core, Depends on](architecture.md#depends-on)

**K3. All bibui interatable "widgets" relay intend on what happened to them**
- **Breaks it:** Taking a callback when something happens. 
- → [What state bibui keeps, and why](architecture.md#what-state-bibui-keeps-and-why)

## T. bibui-text

**T1. The text layer depends on no bibui project but `bibui-stdlib`, never
calls core, and draws nothing.**
- *Blocking.* → [bibui-text, Never](architecture.md#never-1)

# Purpose

This document is meant to detail the architecture of bibui, and help agents
and humans write PRs and feature requests for bibui.

# Architecture

Bibui has an architecture defined by projects and layers, where a project
exit to group a single or multiple layers together.

Three principles shape it. Each is stated as numbered rules in
[rules.md](rules.md), and explained under Bibui Rules below; the project
descriptions below are instances of them.

1. **Layers go down.** A layer calls into the layers below it. 
   We use hooks - a delegate in a struct, set up once - to call into layers above, or
   to call into specific platform layers. See
   [Layers Are Immediate Mode](#layers-are-immediate-mode-and-no-layer-mirrors-anothers-state).
2. **Data crosses boundaries.** Between layers and projects, information
   travels as data structures. One side relays what happened, or what it
   intends; the other side interprets it. See
   [Cross Layer Data Flow](#cross-layer-data-flow).
3. **Derive from state you already have.** Layers are immediate mode, and no
   layer keeps a mirror of another layer's state. See
   [What state bibui keeps, and why](#what-state-bibui-keeps-and-why).

Both projects and layers must only point downwards for their dependencies.
At the bottom, we have leaf level projects/layers such as `bibui-gl`, the
GL layer: GL's bindings and the GL renderer on them, which knows nothing
about bibui apps.
Similarly, bibui-text exists to answer questions about text such as sizing,
fonts, grapheme clusters and more. It depends only on `bibui-stdlib`, the
bottom layer, for its arenas, lists and hash table.
Both contain just one layer - the project itself.

On the other hand, bibui-core is a project with multiple layers to define
how you build bibui user interfaces. This project knows nothing  about opening
a window on a specific OS or platform, or how to do any rendering
with say skia or OpenGL - `bibui-core` is completely self contained in this
respect , and you need to connect it with other pieces to get any sort of application.
The `Runtime` layer of bibui-core however depends `bibui-text` to do text sizing.


For the architecture walk through, we will go over some relevant projects
and layers, and explain why they exist and for what purpose. We will
also lay out which projects or layers a project depends on.

## A typical bibui application.

A typical bibui application targets a platform and renderer.
For [samples/counter](../samples/counter) we specify a simple bibui program in
[samples/counter/Program.cs](../samples/counter/Program.cs) which doesn't depend
on any specific OS platform or renderer. The app only depends on `BibuiRuntime`
and `BibuiApp`.

`BibuiRuntime` is a fat class with everything you need to build up bibui
user interfaces. A typical app, has one instance to be used everywhere.

`BibuiApp` glues together a platform with a renderer. It is a convenicence
helper for openeing a window, rendering to it, and getting user inputs from
the OS.
In [BibuiApp.cs](../bibui-apps/BibuiApp.cs) the class is defined as partial,
and the actual implementation of BibuiApp for each platform gets compiled in
when you choose a platform such as [Silk](../bibui-platform-silk) for the window
and inputs and  [Skia + OpenGL](../bibui-raster-skia) for rendering.
This way, you can compile the same bibui app to different platforms by changing
the compile target for the platform+renderer, and you won't have compiled in
dependencies for other platforms.

**Goal:** an app's code names no platform and no renderer. Changing its compile
target (for example `-p:App=Wayland`) moves the same app, unchanged, to
another platform or renderer. Every platform+renderer package provides the same
`partial` members of `BibuiApp`, so the choice is made at compile time, not
through an interface at run time.

We provide a set of curated platforms + renderers we use, but the layered
architecture lets you implement your own platform+renderer.
Note also, that you don't need to use `BibuiApp` when building a bibui app.
We provide it as a convenience, to give a standardized way to start and manage
a bibui application.

## Bibui Layers and Projects

Bibui consists of a combination of multiple projects and layers within a project.
Each project contains at least one layer to define what the project can do.
A project may also define multiple layers. In either case,
projects and layers are organized hierarchically so that dependencies only point
downward to projects and layers beneath.
The layers, from the app down:

```
app code                 builds the UI every frame, from state it holds
   |
   v
bibui-core               the UI: boxes and text, layout, interaction, the DrawList
   |
   +--> bibui-text       called with its own state (Fonts): widths, glyphs, lines
   +--> renderer         GL, Skia (CPU or GL) or managed: interprets the DrawList
   +--> window layer     a platform (Silk, Wayland, browser): the OS's window

bibui-apps               the loop that joins one platform and one renderer,
                         chosen at compile time

bibui-stdlib             below every layer: arenas, intrusive lists and other
                         C-style helpers any project may use
```

Arrows point from a layer to the layers below it. Input comes back up as data
(`WindowEvent`s), handed to core by the loop, never as a call into core.

NOTE: today the platform and renderer projects reference `bibui-core`, the
other way round, because the data structures that cross (`WindowEvent`,
`WindowFrame`, `DrawList`) live in core. That is known debt: moving those data
structures below core makes the project references point the way the layers
do.

Platforms and renderers are swappable because each one meets core at the same
data structures: a platform produces `WindowEvent`s and `WindowFrame`, a
renderer interprets the `DrawList`. For instance, we may build a macOS Cocoa
platform and reuse the Skia renderer.

### Core bibui project

One of the most important top level project is the [core bibui layer](../bibui-core/src/).
This is a definition of several it contains at least the following layers.

1. Draw
2. Imaging
3. Layout
4. Runtime
5. Theming

We will go over briefly what some of the layers in a core project does

#### Layers

**Draw**
At the bottom sits the `Draw` layer which emits drawing operations which a
renderer then converts to dedicated draw calls that makes sense for that
renderer.
Draw uses no other layers.
It also holds the geometry every renderer draws paths from (`PathGeometry`,
#164): a path and a stroke become polygons, with no pixels. Curves are
flattened to a tolerance, a stroke is dashed and outlined (its joins, caps
and hairlines), and the polygons are filled non-zero. The GL renderer covers
them, the managed renderer fills them, and neither depends on the other.
A hairline (a stroke a device pixel wide or thinner) is the one-pixel band
centred on its line, each pixel its exact share: the GL renderer's
placement, the rule for both (#164; why, in `PathGeometry.PolygonsFromPath`).

**Public**
This defines the core data structures of Bibui. This includes the bibui
[layout nodes](../bibui-core/src/Public/LayoutNodes.cs) such as `UiNode` and `Box`
and [`Text`](../bibui-core/src/Public/ComponentModels.cs) for showing text. The
tree has two node types, each one level below `UiNode`: `Box` and `Text`.
`UiNode` holds the links and the layout's fields; a `Box` adds its claims, its
`Draw` and its eased hover; a `Text` adds what it shows and the face it is set
in. Everything else, the runtime's icon and spinner included, is a box that
draws itself. Whether the two become one node with a kind is a later question.

In short, you can think of the only bibui builtin components as being `Box` or
`Text`. There will not come anything else, and you must compose these to build
up your interface.

Other cores data structures defined in the `Public` layer are things like strings,
and platform independent events such as `BibUiEvent`.

In short this layer defines everything that lets bibui-core be completely independent
of any platform.

**Layout**
This layer is inspired by [Ryan Fleury's UI series](https://www.dgtlgrove.com/p/ui-part-2-build-it-every-frame-immediate) for an auto-layout algorithm
working on the builtin bibui components.

#### What crosses its boundaries

- **In, from the app:** the app's own values, each frame, as arguments to
  components; nothing of the app's is kept.
- **In, from the window layer:** `WindowEvent`s and the `WindowFrame`, once a
  frame, through `BeginBuild`.
- **Out, to the app:** what happened to each box (`Interaction`), returned
  when the app asks.
- **Out, to the renderer:** the frame as a `DrawList`.
- **Down, into bibui-text:** calls with the text layer's state (`Fonts`),
  returning widths, glyphs and lines, and the glyph nodes the draw list names.

What crosses the boundary into `bibui-core` is facts from another layer,
and not a instructions on what to do. 
This has a clean separation, where facts and interpretation are separated, 
and `bibui-core` is free to interpret the facts relayed to it
as it pleases. 
An example is the WindowEvent facts translated to BibUiEvent 
intent which a Box can handle. This is the general pattern in bibui:
communication across layers issues intent and facts through data types,
and the receiving layer must then interpret it however it likes.

### Platform layer

`bibui-core` by itself is platform independent. For input, the core translates
generic [window events](../bibui-core/src/Runtime/Platform/WindowEvent.cs) into intent
[BibUiEvent](../bibui-core/src/Public/BibUiEvent.cs) which bibui boxes can consume.

This leaves a gap for how OS and platform events get pushed into bibui.
A platform is therefore responsible for translating its own events
into `WindowEvent`s and pass it to the bibui runtime. 

Similarly, to relay the size of the OS window, we use the `WindowFrame` struct
which we update each frame.

To build a new platform for bibui-core, you therefore just need to write a
layer that can transform the platform dependent events into bibui-events.
Similarly, you will have to hook an existing bibui renderer into your new
platform or build a new one that fits the platform.

#### When a frame is drawn

The contract every platform keeps, and what it means today:

1. **A platform answers the OS itself whenever it reads events** (`GetEvents`):
   a ping, a configure, a release, input. That never needs an app frame.
2. **An app frame is one function** (`BibuiApp.Frame`, the loop's body),
   built for a reason. Input, a configure, or a request from outside a build
   (a client, a worker, through `Wake`) is built at once, whether or not the
   window is shown. A request the build makes (an animation's next frame,
   `runtime.RequestedFromOutside` false) is built once the platform has shown
   the last frame. With no reason the loop waits in `GetEvents(wait: true)`.
   The loop is the same on every platform.
3. **Normally the loop calls the frame.** Only while the OS holds the loop
   (live resize on Windows and macOS) does the platform call it itself,
   through `OnRefresh`. The Wayland platform calls `OnRefresh` for a
   configure or a new scale, from `GetEvents`.
4. **The platform asks for a frame when it can show one.** On Wayland the
   ask is the last swap's `wl_surface.frame` callback. A frame drawn before
   it waits in the framebuffer and is swapped when it comes, with no build;
   otherwise the ask ends the loop's wait, and a frame the build asked for is
   built and swapped at once. So an animation runs at the compositor's pace,
   and nothing sleeps on a clock. A frame waits while two generations differ,
   `ProducedGen` and `ShownGen` (`WaylandWindow.FrameWaits`). A swap chain's
   waitable object on Windows and a display link on macOS are the same ask,
   for later platforms. *The Silk platform has no ask yet*: each frame sleeps
   out its time at the refresh rate after its swap, standing in for a vsync.
5. **Hidden, frames are built for outside reasons and not shown.** A
   compositor sends no frame callbacks to a window it does not show, so the
   Wayland window builds for input and outside requests (a test client is
   answered), shows nothing, stops building for its animations, and keeps
   answering pings. Shown again, the callback comes and the frame drawn
   meanwhile is shown at once.

#### Layers

A platform translates the OS's events into `WindowEvent`s and the window's
state into a `WindowFrame`; how it is built inside differs from platform to
platform. The Silk platform is one layer over GLFW. The Wayland platform
([bibui-platform-wayland](../bibui-platform-wayland)) talks to the compositor
itself, so it has two:

- **Protocol**: typed proxies and listener tables generated from the protocol
  XML (`tools/wayland-scanner`), over libwayland-client. A request's string
  argument is UTF-8 on the thread's scratch arena for the length of the call,
  and the interface tables are pushed once on an arena that lives as long as
  the process (both from `bibui-stdlib`). Beside it, the EGL functions the
  window presents with, written by hand from Khronos' `EGL/egl.h` at a named
  commit, one line each, and libwayland-egl's three.
- **The window** (`WaylandWindow`): one class that holds the connection, the
  surface and the queue of `WindowEvent`s, with its parts as fields, each
  binding its own globals: input (`WaylandInput`), the clipboard
  (`WaylandClipboard`), and scale and the cursor (`WaylandScaleAndCursor`).
  Every Wayland object it tracks (an output, an offer, our data source) is
  one fat node, `WaylandUserData`, with a kind and the fields
  each kind uses. They are struct nodes linked by index, since an object's
  listener data is its node's address (rules C4 and M5). They live on the
  window's node arena, a plain `Arena` that holds only them, the nil node
  first, so they are one span and an index is a slot. A part takes a node
  where it needs one, from the primitives: the first of its own free list,
  or else a push at the arena's end (rule E1). The arena never shrinks, and
  the window releases it when it disconnects. Its callbacks write only into its node, and only what
  happened: an event with no payload bumps a generation (the surface is on
  an output while its enter and leave generations differ; our source is
  cancelled once its cancel generation is not 0), and one with a payload
  waits in the node (our source's sends). The loop, which owns the
  lists, reads the nodes and moves them; no node points back to a store or
  to the window. The window and its parts are each named by one handle,
  made once when the window opens and freed by `Dispose` (`PartHandles`).
  Listeners record what the compositor said into plain state, and send only
  what the protocol wants at once (a pong, the cursor on a pointer enter,
  destroying a superseded offer). That state is
  turned into what bibui and the compositor take, input as its events arrive
  and the rest by the loop, never by a call into the runtime:
  - wl_pointer events, gathered per `wl_pointer.frame` (`PointerFrame`), and
    key events through libxkbcommon (`XkbKeyboard`), become `WindowEvent`s on
    the queue; key repeat is a schedule (`KeyRepeat`) timed by a timerfd.
  - The xdg configure handshake (`ToplevelConfigure`) and the preferred scale
    (`ScaleState`) become the window's logical size and scale; the buffer
    size is derived from the two. The outputs are on one list, and the scale
    and refresh rate are derived from those the surface is on.
  - The window presents through EGL (`EglWindow`): one struct of the
    window's, holding an `EglContext` (the platform's EGL layer: the EGL display on its
    connection, a config and an OpenGL ES 3.0 context, the one kind it
    makes; the GL layer asks GL what it is, #164) and a window surface on a
    `wl_egl_window` at the framebuffer's size, storing sRGB values as written.
    It is made once the first configure has sized the window, after checking
    once that EGL is 1.5 with `EGL_KHR_platform_wayland` and OpenGL ES (functions from
    the strings EGL answers to what it lacks, tested on data); it is told the
    derived size where the window is
    sized (`ApplySize`), and keeps no size of its own; it is swapped as a
    frame ends, a failed swap being thrown once by the next `GetEvents`; and
    it is destroyed before the surface. The driver owns the buffers and
    attaches and commits one at each swap, so nothing of theirs is tracked
    here. The swap interval is 0, and a frame is swapped only once the last
    swap's `wl_surface.frame` has come, so a hidden window's swap never
    blocks and its pings are answered. The window's GL framebuffer is a `GlTarget`
    (`bibui-gl`), whose loader is `eglGetProcAddress`. `Bibui.App.Wayland`
    draws it with the GL renderer (`bibui-gl`). A renderer that draws on the
    CPU draws into a `GlCpuFramebuffer` instead, whose memory (one arena per
    size) is uploaded into one texture and blitted onto the framebuffer.
  - The wanted cursor (`CursorState`) becomes what to show (`CursorShow`),
    sent by cursor-shape-v1 or an XCursor theme, chosen by an enum derived
    from what is bound. Whether the pointer is inside, and its enter's
    serial, are kept once, by the pointer's frame (`PointerFrame`), and the
    cursor is given them; so is the pointer, which input holds.
  - The clipboard's offers (`SelectionOffers`: alive, then dead until
    destroyed) each hold the best text type they list, as the offer spelled
    it, and every type they list, in order, on an arena of the offer's; the
    selection's best text type becomes what to paste, and its types, made
    strings once per selection change, what `GetClipboardTypes` answers
    (`TypesFromState`: our own text types while we hold text); the data
    device is made on input's seat. The text we copied is kept once, as
    UTF-8 on an arena of its own, which serves each `send` (`OwnSelection`);
    our source's sends
    and its cancel wait in its node, and the loop takes them after each
    dispatch. What a paste, a copy, a
    `send` and a selection change do is decided from that data by functions
    (`PasteFromState`: our own text, receive this mime, or nothing), and a
    thin step carries the decision out against the protocol directly. A paste
    is read onto an arena of the clipboard's own, a push per `read`, and is
    one run of bytes (`Arena.BytesSince`), which becomes text
    (`TextFromUtf8`); the arena is made by a frame's first paste and released
    as the next frame begins.
  - **The worker** (`WaylandWorker`): one thread of the platform's, made when
    the window connects and stopped by `Dispose`, for OS work that must not
    block the loop: today, writing our copied text to each client that pastes
    it. The loop hands work over as data through a single-producer queue the
    worker owns (the copied text when it changes, and each `send`'s fd). The
    worker waits on every send in flight with one `poll` and writes to each
    reader, without blocking, when it has room; a reader that never reads
    stalls only its own send. The queue and the lists are fields of the
    worker. A send is a struct node on an arena of the worker's that holds
    only sends, taken from the worker's free list or else pushed, and in
    flight from its `send` to its last byte or its failure. The copied
    text is the worker's once handed over: it is released when a newer one
    has replaced it and no send in flight writes it, so it outlives a newer
    copy exactly as long as its sends do.

  Each of those transformations is tested on data, without a compositor, in
  `tests/wayland-tests`. The EGL and GL bindings are exercised there on a
  surfaceless EGL display, with no window. EGL is this platform's own layer
  (`Egl/`: the bindings, `EglContext` and `EglWindow`), since nothing else
  uses it (#164); the GL layer is handed only its loader, through the
  `GlTarget`. The GL renderer's pixel tests draw on a surfaceless
  `EglContext` too.

#### What crosses its boundaries

- **Out, to core:** `WindowEvent`s for what happened, and the `WindowFrame`
  for what the window is now.

### Text layer

The text layer is a leaf project in bibui found in [bibui-text](../bibui-text/src/).
This layer depends on the native HarfBuzz and FreeType libraries. This layer
currently doesn't do any rendering, but only text measuring.

For the Skia renderer, we still use Skia for rendering, and this misallignment might cause
us issues.

#### Layers

#### What crosses its boundaries

- **In, from core:** calls that take the text layer's state (`Fonts`) and
  plain data (characters, a style, a width).
- **Out, to core:** plain data in return: widths, a text's glyphs
  (`GlyphSpan`), lines (`TextLine`), and the glyph node each glyph is drawn
  from (`GlyphRef`). The text layer never calls core.
- **Out, to a renderer:** a draw list's glyph nodes (`TextLayer.GlyphNodeOf`),
  read only, and a node's raster written into memory the renderer gives
  (`TextLayer.GlyphRasterInto`). The renderer's atlas is its own.   

### Render layer

Builtin to bibui are three renderers, each in its own project:

- [bibui-raster-skia](../bibui-raster-skia/) renders using Skia.
Together with the platform, this can render either on the CPU or OpenGL
- [bibui-raster-managed](../bibui-raster-managed) uses a simple c# rasterizer.
  **Obsolete** (#164): `ManagedRenderer` is marked `[Obsolete]`, and the GL
  renderer (`Bibui.Gl`'s `GlRenderer`) replaces it. It draws each frame
  whole, with no damage tracking, until it is removed; code in this repository
  that still names it (the managed app packages, tests, samples) suppresses
  the warning where it does, with a comment why.
- [bibui-gl](../bibui-gl), the GL layer, draws with OpenGL ES 3.0 itself
(`GlRenderer`), through one broad instanced shader, its text from its own
atlas of the text layer's glyph nodes, its paths by stencil-then-cover into
cells of coverage, from the polygons of core's path geometry (#144).
`Bibui.App.Wayland` draws with it. The GL bindings and the GL renderer are
one layer (#164): it needs only the loader of a context the platform made
current.

#### The GL renderer

- **The GPU frame and the submit** (#164). The renderer is two steps: a
  transformation from the draw list to the frame's GPU work as data
  (`GpuFrame`: the instances of two streams, batches, commands, the frame
  table's rows, uploads and layers), which knows no graphics API and is
  tested with no context, and a thin submit (`GlRenderer`) that carries it
  out with GL. Another graphics API (Metal, Direct3D) writes the submit and
  the shaders again, and nothing else. The frame's lists are structs on
  arenas, popped as the next frame's build starts, so a steady frame
  allocates nothing. The CPU renderer does not use the GPU frame.
- **One rect program.** Shapes (48-byte instances) and glyphs (16-byte
  instances) are drawn by one vertex and fragment shader, a kind per
  instance: rounded rects, borders, shadows in closed form, segments,
  images, lookups, glyph cells and path cells. Clips, transforms, the
  palette and gradient geometry are rows of a per-frame table that instances
  name by index, so a clip or colour change does not break a batch. Paint
  order is kept: an instance joins an earlier batch only if nothing drawn
  since overlaps it.
- **Glyph nodes and the atlas.** The text layer gives a node per glyph drawn
  (`GlyphNode`: strike, glyph id, quarter-pixel phase, hinting), with
  a generation and no pixels; the draw list carries one entry per glyph
  (node, generation, device position, colour), not runs. A renderer's atlas
  cell is derived from the node: the GL renderer's atlas (`GpuAtlas`) has a
  page per raster format, an R8 page of 2048² for coverage and an RGBA8 page
  of 1024² for colour glyphs (emoji), each cut by its own `ShelfPacker`, with
  an entry per node id checked against the node's generation on every glyph,
  and a miss rasterised by `TextLayer.GlyphRasterInto` straight into the
  frame's upload bytes. The pages live only on the GPU: there is no copy on
  the CPU, so recovering from a lost context means rasterising again. New cells side by side
  on a shelf are one upload. A glyph instance names the page it samples, and
  a batch samples one page. Full means evict, never fail; a glyph larger
  than a cell is drawn from a texture of its own.
- **The text policy**, the same for every renderer that draws the text
  layer's rasters: x unhinted, at quarter-pixel phases, with linear advances,
  so what is measured is what is drawn; light (vertical-only) hinting below
  a device scale of 2 and none from 2; stems widened by ⅛ px at 14 device
  px and below, tapering to none at 24 px; no embedded bitmaps. Colour
  glyphs (`GlyphFormat.Color`: CBDT bitmaps scaled from their strike's size,
  COLR layers) are not coverage and the policy does not touch them: they are
  premultiplied RGBA on whole device pixels, drawn in their own colours at
  the text colour's alpha.
- **Colour: sRGB values, linear light for text only.** Every colour is
  sRGB values, straight alpha, premultiplied in the shader. The framebuffer
  stores sRGB values and everything blends in them, as browsers and Skia
  blend: alpha, fades, gradients and layers. Text alone blends in linear
  light, through a coverage correction from its colour's luminance. No sRGB
  framebuffer, surface or texture is used.
- **Paths** (`GpuPaths`) are drawn by stencil-then-cover into a cell of
  coverage, then drawn like a glyph with the op's paint. Polygons come from
  core's path geometry, flattened to a quarter of a device pixel; each is a
  fan, counted into a 4× multisampled stencil. Fans and cells are cached,
  keyed by the path, its flattening scale, stroke and fill rule (rule S4);
  a path larger than a cell, or one the page cannot hold this frame, goes
  through a transient texture.
- **Layers** (`GpuFrameLayers`): a group composited at an alpha, through a
  colour matrix or by a blend mode is drawn into a pooled target and
  composited at its pop; layers whose lifetimes do not overlap share a
  target. Backdrop and image blur are passes of a separable Gaussian on a
  halved copy.

The pattern for a rasterizer is again that it translates the `DrawOp`s from the
`Draw` layer of `bibui-core` to draw calls that makes sense in that layer.
There is no `IRaster` interface, or virtual methods, that is configured to setup
a specific rasterizer. It is pure data flowing from one layer to the next.

This also avoids the pattern often seen with interfaces where `IRaster` ends up
covering just a common subset accross renderers. With a data-first approach,
if there is no natural `DrawOp` on the rasterizer, you must interpret the op
into something the rasterizer has.

#### What crosses its boundaries

- **In, from core:** the frame's `DrawList`, through the loop.
- **In, from the text layer:** the glyph table, read only, and each glyph
  node's raster, written into the renderer's own atlas
  (`TextLayer.GlyphRasterInto`).
- **Out, to the app:** a `TextureHandle` for each texture the app creates on
  the renderer; core carries the handle inside `DrawOp`s without knowing what
  it refers to.
  Otherwise, the final output are the pixels on the window.





## General style

**Few fat data types and functional style programming**
We design each layer around fewer, but fatter data types, and with functions
on those types that look like pure functions. 

Examples are the `runtime.BoxFromId` which has the signature of a pure function 
that gives you a fresh new box from a unique Id. This is just an immediate-mode API
in `bibui-core` or that underneath looks up a box from a cache and returns it.

Similarly, in the [textlayer](../bibui-text/src/TextLayer.cs), LinesFromText is 
an immediate mode API of the text layer that gives you a wrapped lines for 
a piece of text of a certain style. This API also has the signature of a 
pure function with the `ThingFromOtherThing` like naming, and the text layer
uses caching for performance to not recalculate line wrapping.

**Naming** 

As mentioned above, we often use the naming `ThingFromotherthing` to denote
that a function returns `Thing` using `Otherthing` as the main way of producing.
Other arguments may follow. 

**API design**
The layers are designed around an immediate mode API, where the caller
does not hold some "mirror object" to duplicate the state of the layer.
We use caching for performance, and not for correctness, to support an
immediate mode API together with a few fat types the caller holds for
one source of truth.


# Bibui Rules

The numbered rules are in [rules.md](rules.md); this part explains them.

In this section we outline the general goals for bibui.
The idea is to get an overview of what bibui tries to do, and what it shouldn't do.
The hope is that before submitting a change request to bibui, it should be
obvious weather this is a fit for the bibui library, or if it should live in your
own internal app.

## Non-goals

### Any Non UI related API

Bibui will not, and should not, provide any API such as an async layer,
file system layer, network and database layer, or any kind of layers you might
typically also have in an application.

Bibui will provide nice composable primitives that:

1. Contain a curated set of platforms and renderers to work with bibui such as:
   - `bibui-platform-silk`
   - `bibui-raster-skia`
   - `bibui-gl`
2. The `bibui-app` template fro joining together a platform + renderer into one
application loop.
2. Builtin "widget-like" UI components such as buttons, sliders, checkbox,
layouer helpers such as rows and collumns.
3. Building blocks that let you create any platform+renderer or other layers
to wrap bibui.
4. Primitive UI building blocks through `Box` and `Text` to build all of
your UI
5. A composable set of nice-to heave widgets have see 
[bibui-core/src/Runtime](../bibui-core/src/Runtime)

Thise primitives are basic and composable.
Before anything should be added to bibui, consider whether the feature request
are aligned with the goals, or should be application specific rather than UI
related.

### bibui and apps use the same primitives

bibui does nothing an app cannot do. Everything a built-in widget does goes
through the same primitives an app has, so a library author and an app author
can express the same things.

This holds for every layer in bibui. A built-in widget is `Box`es and `Text`,
and an app builds its own widgets from the same two. The text layer is a
primitive the built-in text fields rely on, and an app can build its own text
widget from that text layer and the same boxes. A desktop service such as the
file chooser is a layer too: the app calls it directly, as bibui would, and
builds its own flow on top of it.

So a new widget or feature in bibui has a cost beyond its own code: the
primitives must still cover both the library and every app built on them.
Changes often make the library nicer while making apps harder to write. A
widget that reaches past the primitives gives bibui something apps cannot
have. A convenience added for one app's case grows the API every other app
must learn, for something that app could have written itself. When an app can
solve its problem with the primitives, the solution belongs in the app, and
bibui stays small enough that its primitives keep covering everything.

The same reasoning sets where bibui stops. It covers what a person sees and
does, through primitives an app composes with its own layers (storage, files,
network). Growing those layers inside bibui, or changing bibui to fit one
app's systems, would make bibui nicer for that app and the primitives worse
for the rest.

## Builtin widgets

Bibui contain a set of [built in widgets](../bibui-core/src/Runtime) for common
fast paths for widgets you might want to use.

These widgets should be generic, common, and reusable. It is expected that each
application will create many of its own widget-like bibui code paths for
whatever you application needs. This also includes data structures needed to
manage you widgets.

## Architecture

### Only Downwards Dependent Layer dependencies

There must never be a cycle between a project or layers. A layer knows the
layers below it, and nothing about the layers above. Some places where bibui
already works this way:

- **`bibui-core` → `bibui-text`.** Core measures, shapes and wraps text by
  calling the text layer. `bibui-text` references no bibui project but
  `bibui-stdlib`: it knows nothing of boxes, themes or the runtime, so the
  renderers and any other project can use it as well.
- **Inside core, Imaging is a leaf.** It decodes and encodes pictures
  (`Png`, `RgbaImage`) and uses no other layer in core. The Runtime uses it,
  for example to save a frame as a picture.
- **Inside core, Layout → Public.** The layout solver works on the tree's
  nodes and sizes, and knows nothing of drawing, themes or the runtime that
  calls it.
- **A platform → `bibui-core`.** The Silk platform references core, and core
  references no platform. A platform produces what core reads; core never
  names it.

The last example also shows a type in the wrong place. A platform references
all of `bibui-core` only for the window's vocabulary (`WindowEvent`,
`WindowFrame`, `CursorShape`), which is not UI work. Those types belong to a
cross-platform OS layer of their own, used by both core and the platforms; see
known debt.

### Layers Are Immediate Mode, and No Layer Mirrors Another's State

**Derive from state you already have.** A new feature computes what it needs
from state that already exists, instead of adding a second copy of it, or a
state machine that must be kept in step with the first.

A layer lower in the call stack produces effects from state its caller already
has: the runtime turns the app's values into boxes, the text layer turns
characters into widths and lines, a renderer turns a `DrawList` into pixels.
Such a layer offers an immediate mode API: the caller states what it wants each
time, from its own state, and gets the result.

The anti-pattern is a lower layer that asks its caller to create, update and
destroy objects mirroring state the caller already holds (a widget object per
checkbox whose `Checked` the app must keep in sync with its own `bool`, a
retained text object to update whenever the string changes). Every such mirror
is a second source of truth, and usage code must keep the two in step. bibui's
layers never ask for that.

A layer may still group its own state in one struct or class, such as the text
layer's `Fonts` or the runtime itself. That state is the layer's: its caches,
its interaction state, its buffers. The caller holds the object and passes it
to the calls that need it; calls that need none are plain functions. The
runtime holds the text layer's state and calls
`TextLayer.WidthFromChars(fonts, …)` and `TextLayer.LinesFromText(fonts, …)`;
the text layer keeps its run buffer and wrap cache inside `Fonts`, and never
calls the runtime.

Calls go down. The only way back up is a hook: a delegate the lower layer is
given, so it can reach something it cannot depend on. Hooks:

- are few, and grouped into structs by what belongs together, fatter rather
  than scattered;
- have named delegate types, and are never an interface;
- are made once, as method groups or static lambdas, never a lambda per frame;
- may be null, which means "not available here", and the layer has a defined
  answer for that.

There may be several hook structs, but each one is a bridge between two
layers, so finding these structs finds every bridge.

### Cross Layer Data Flow

bibui-core is platform independent, yet every platform and every renderer must
hook into it. We model these N:1 interactions across project boundaries as data:
core defines one or more data structure, the producing side writes it in its own terms,
and the receiving side interprets it into whatever form it works with. This is
much like passes in a compiler, where each pass hands down a data structure for the
next pass to interpret.

To illustrate this design we will show how we use this architecture deisgn for
handling input, and in the drawing api.

**Input: platform → core**
Silk registers GLFW callbacks for keys, mouse and window
events, and each callback appends a WindowEvent to the window's event list. A
WindowEvent says what the OS reported and nothing more: a MouseDown at (x, y), a
KeyDown marked as a repeat, a KeyChar holding a Rune, each with the modifiers
the OS reported as held at that moment. Once a frame, the list is passed to
runtime.BeginBuild, and the runtime interprets it into BibUiEvents. That's where
the meaning the OS never had gets added: a mouse press gets a click count for
double and triple clicks, all of a frame's moves collapse into one MouseMove,
Cmd on macOS reads as Ctrl, and a key becomes a text-edit intent. Because the
input crosses the project boundary as a plain list, anything that writes the
list can stand in for a platform. BibuiTestServer does exactly that to drive a
real runtime in tests, with no window.

**Drawing: core → renderer**
At the end of a frame, core walks the UiNode tree and
records a DrawList: rects, lines, paths, clips, transforms and glyph runs, each
with a resolved Rgba and Paint. Theme tokens are resolved before an op is
written, so a renderer never sees a theme, a Box or a layout. Each renderer
interprets the same list in its own terms: the Skia renderer turns each op into
SKCanvas calls and caches SKPaints, while the managed renderer rasterises the
ops with its own Canvas and Path types.

Textures cross the same project boundary in the other direction, since only a
renderer can create one. The app calls CreateTexture on the renderer it chose,
and the renderer stores the texture in its own TextureTable and returns an
opaque TextureHandle, which is an id and a generation. Core carries the handle
in the tree and into the DrawOp without knowing what it refers to. The renderer
looks the texture up again when it reads the op, and the generation lets it
notice a handle whose texture has since been released.

In both interactions the layer boundary is a data structure, not an interface
for core to call into. To change what crosses it, you change the data structure,
and every producer and consumer of that structure shows up in the diff.

Two rules follow, at every layer or project boundary.

**One side reports what happened, the other decides what it means.** The
producing side relays what happened or what is wanted, in plain terms, and
stops there. The receiving side interprets it, in one place. A platform reports
a mouse press; the runtime decides it is a double click. Core records a `Rect`
op; the renderer decides how to fill it.

*Anti-pattern:* the producing side interpreting on the receiver's behalf. A
platform that counts clicks, decides which box an event lands on, or picks
which clipboard type the app wants; a recorder that emits Skia-specific ops.
Each copy of the interpretation drifts from the others, and the feature
behaves differently depending on which producer you use.

**Only plain data in the receiver's vocabulary crosses.** What crosses a layer
or project boundary is values the receiving layer already understands:
numbers in its units, its own enums and structs, strings, bytes, handles it
issued. Translating from the producer's own format is the producer's job.

*Anti-pattern:* a type, handle, enum or object that belongs to the producing
side reaching across: an OS handle or protocol object in core, a `UiNode` or a
theme in a renderer, a Skia type in a `DrawOp`. The receiver then depends on
the producer after all, only without a project reference to show it.

Whenever you must make an API where information has to travel accross layer
or project boundaries, it should be defined in terms of what data structure
needs to be passed across and shared.

## Memory and Performance

### Don't Rely on the GC

Bibui tries to either use structs, or reuse class instances through pooling
and free-lists.

Memory is reasoned about by lifetime, not by object. Things that live and die
together are pushed on one arena and freed together; temporary memory comes
from a scratch arena that is popped when its scope ends. Memory passed to
native code comes from an arena too, so a native call allocates nothing.

Data structures are nodes that carry their own links. A node type has its
`Next` (and `Prev` where it needs one), and a list is its first and last node,
not a collection wrapped around the nodes. That makes three things easy to see:
which arena a node lives on, which list it is in, and what happens when it is
freed: it goes on a free list and the next node of its kind reuses it.

The arena, the scratch arena and the few functions intrusive lists and hash
chains need live in `bibui-stdlib`, at the bottom of the layers:

- `Arena` hands out native memory as spans: `Push<T>(count)` returns a
  `Span<T>` to write into, and `PushSlice<T>(count)` an `ArenaSlice<T>` to keep
  in a field and turn back into a span with `arena.Span(slice)`.
  `BytesSince(pos)` is everything pushed since a position, as one slice:
  bytes pushed a piece at a time are contiguous. A native call
  takes the span, or a `ref T`, through `LibraryImport`, which pins nothing
  (the memory never moves) and makes the pointer itself.
- `Scratch` is a `using` scope on the thread's scratch arena.
- Nodes are structs in one span (an arena slice, an array), and their links
  are `int` indices into it. Index 0 is nil: slot 0 is a nil node that is never
  on a list, so `default` is an empty list and nothing checks for null. A node
  type names its links through `ISllNode<T>` / `IDllNode<T>`, and `Sll` and
  `Dll` push, pop, remove and walk; `Sll.NodeFromFreeList` reuses a freed node
  before taking a new slot. These are for memory on an arena and for native
  interop.
- Class nodes are fine when they are `sealed` and reused through a free list.
  Their links are references (`null` for none), as auto-properties named
  through `ISllClassNode<T>` / `IDllClassNode<T>`, so `node.Next.Next` reads
  directly; the same `Sll` and `Dll` functions take them, and
  `Sll.NodeFromFreeList` allocates only when the free list is empty.
- Hash chains find a class node by a 64-bit key that is not where it lives (a
  hash of content, numbers packed into one). The node carries its chain link
  and its key, named through `IHashClassNode<T>` (`HashNext`, `Key`); the
  owner keeps an array of chain heads, a power of two of them, and
  `Hash.Find`, `Hash.Insert` and `Hash.Remove` work over it. There is no table
  type, no tombstone and no second copy of the key, and the chain link is a
  link of its own, so a node can be on its chain, an LRU list and a free list
  at once.

None of it needs `unsafe` from the caller (rule M6).

## Code Style

### Style of Data Structures

In bibui we prefer structs over classes if possible. When you need something
to be a reference type use a class, otherwise rely on structs.

We prefer fatter types, over small one-off types, or interfaces and abstract
types. Consider whether you can get by with one union types and flags and
or a kind modifier. This makes the code, potentially a bit longer, but
easier to reason about:

- There is no hidden virtual functions
- No confusion on where methods gets called
- Easier to read through a larger data type and all things it can be and support

### No Async/Await

Bibui should not use Async/Await anywhere.

This will end up polluting the entire codebase, and promote a style that is
callback based reacting to changes, instead of the immediate mod style - work on
the state of your data whatever it is now.

We determine the imemdiate mode style less error prone, and easier to reason
about since:

1. No duplicate state
2. No "rememer to change this after an update" pattern. You just always do
something over your data.
3. We can much more easily reason about the semantics of memory allocations
and control the GC.

## Platform Integration

Some features need the OS: files dropped on a window, the clipboard by MIME
type, the pointer's shape, the window's title, a file chooser. Each one crosses
between a platform project and `bibui-core`, and each is a chance to break the
rules above. This section is the OS case of the cross-layer rules under
Architecture: data crosses, one side reports and the other interprets, and the
OS is reached through one layer, `OSWindow`. It says how such a feature is
shaped, whatever the OS.

NOTE: `OSWindow` exists with the hooks every platform already had:
`GetClipboardText`, `SetClipboardText`, `SetCursor` and `Wake`,
`GetClipboardTypes` (#190), and `GetDropTypes` and `GetDropText` (#192: a drop
is a paste, see concepts.md). The other hooks below (clipboard data, the
title) are the target, added by the features that need them.

### The two directions

1. **The OS tells bibui something.** It becomes available at BeginFrame:
   `WindowEvent`s for what happened (a key, a drop, focus lost), `WindowFrame`
   fields for what the window is now (its size, scale, refresh rate, focus),
   and the results of OS work started earlier, held on `OSWindow` for a `Get…`
   to read. How a platform gathers them is its own business: on the loop's
   thread today, or on a thread of its own later, without the contract
   changing.
2. **bibui asks or tells the OS something.** Core or the app calls
   `OSWindow`. Every call is one of two kinds:
   - A **`Get…`** returns what the OS holds now: what is on the clipboard, and
     in which types. It changes nothing.
   - A **`Set…`** relays an intent: copy this text, show this pointer shape,
     this is the title. It is a call made when the caller wants the thing, in
     bibui's terms.

   When and how a call reaches the OS is the platform's choice: at once, at the
   end of the frame, or scheduled off the loop, as its OS needs. No caller
   depends on that timing, and no caller keeps what it last sent in order to
   compare. Work that is slow, or needs a person, is started by a `Set…`; its
   result becomes available at a later BeginFrame, as in 1.

### OSWindow

`OSWindow` is the OS layer below the UI: one instance per window, passed to
whoever needs it. Core and the app both call it directly, as any layer calls
the layers below it; there is no global. A platform implements the layer by
filling in `OSWindow`'s hooks once, when it opens its window.

The calls carry intent, and the window layer interprets it. A text field says
"copy this text"; the app says "this is the title"; the platform decides what
that means on its OS: which clipboard formats to offer, which call shows the
title, and when. The OS window's own state (its title, the clipboard) stays in
the platform.

NOTE: today a platform project depends on `bibui-core`, because the window's
vocabulary (`WindowEvent`, `WindowFrame`, `CursorShape`) lives there. Moving
that vocabulary into an OS layer project of its own removes the edge, so the
projects point the way the layers do. See known debt.

```csharp
public struct OSWindow
{
    // Get…: what the OS holds now.
    public GetClipboardTextHook? GetClipboardText;
    public GetClipboardTypesHook? GetClipboardTypes;
    public GetClipboardDataHook? GetClipboardData;
    public GetDragTypesHook? GetDragTypes;   // while a pointer event carries a drag
    public GetDragDataHook? GetDragData;     // after the drop

    // Set…: an intent.
    public SetClipboardTextHook? SetClipboardText;
    public SetTitleHook? SetTitle;
    public SetCursorHook? SetCursor;

    // Any thread, any time: only RequestFrame calls it.
    public WakeHook? Wake;
}

/// <summary>The clipboard's text now; empty when it holds none.</summary>
public delegate string GetClipboardTextHook();
/// <summary>Puts <paramref name="text"/> on the clipboard, in whatever formats this OS offers for text.</summary>
public delegate void SetClipboardTextHook(ReadOnlySpan<char> text);
// … one named delegate type per hook.
```

- Every call is a `Get…` or a `Set…`, so a reader can tell at the call site
  whether it reads the OS or relays an intent. `Wake` is the one exception (see
  below).
- A `Set…` carries intent in bibui's terms, not the OS's format. Copy hands over
  text, and the platform decides which formats and encodings its OS stores it
  as (`text/plain;charset=utf-8` and `UTF8_STRING` on Wayland, `CF_UNICODETEXT`
  on Windows).
- The API is immediate mode. The app calls `SetTitle` with the title it wants,
  as it states a box, and core calls `SetCursor` with the shape the hot box
  asks for. Whether the OS needs every such call, or only a changed one, is
  the platform's to decide, as the one owner of the OS window's state.
- `WindowFrame` stays plain values, handed to `BeginBuild` every frame and
  separate from `OSWindow`. Drawing is handed only `WindowFrame`, so drawing
  can never reach the OS.
- The platform binds method groups once, when it opens the window
  (`SetTitle = window.SetTitle`). Nothing is allocated per call.
- A null hook is one this host cannot do. Without a window every hook is null,
  and core's answer for nothing applies. A test hands the runtime an
  `OSWindow` of fakes, or replaces a single hook.

`OSWindow` is a struct of hooks, not an interface, on purpose. A host fills in
what it can, and a missing hook is visibly null rather than a stub that
pretends or throws. One hook can be replaced without the others. There is no
type for core to test (`is SilkClipboard`), so platform knowledge cannot leak
back into core. And every way from bibui into the OS is a field in one place.

### Wake

A window may sleep between frames, inside its platform's wait for events, and
only the platform can end that wait. Any thread asks for a frame with
`runtime.RequestFrame()`, which is thread-safe and calls `OSWindow.Wake`.
App code calls `RequestFrame`, never `Wake`.

`Wake` is the one hook that may be called from any thread at any time, so the
platform's wake function must be non-blocking and thread-safe.

### Platforms report, core interprets

This is the first cross-layer rule at the OS boundary. Each layer does one
thing: the platform translates what the OS said, core interprets it, and the
app's box asks what happened.

1. **Report in the vocabulary core already has.** When an OS event is a
   variant of something bibui already knows, the platform reports it as that,
   with a mark or a field for what is different. A new `WindowEventKind` is
   only for something no existing kind describes.
2. **Events carry facts, not payloads.** An event says what happened, where
   and when. What the OS holds (content, offers, lists) stays in the platform,
   behind a `Get…` the receiver calls when it wants it.
3. **Interpret with the mechanisms core already has.** Hot, active, claims and
   ask order already decide which box an input belongs to. A feature extends
   them with a flag or a field; it does not add a parallel system beside them.
   This is the layer rule, derive from state you already have, at the OS
   boundary.
4. **The platform decides nothing that depends on the UI.** Which box, whether
   it was a click, which type the app wants: these are core's or the app's.

For example, a file dropped from another application is pointer motion and a
release that carry a drag, a claim, and two `Get…` calls; see "Files dropped
on a box" under Examples.

*Anti-patterns:*

- a platform hit-testing boxes, counting clicks, choosing a type for the app,
  or debouncing and reordering events;
- a new event kind for what is a variant of an existing one;
- an event that carries the OS's content on every occurrence;
- a new interaction system in core beside hot, active and claims.

Each one makes the feature behave differently per host, or makes it stop
composing with the input bibui already handles.

### Only bibui's terms cross the OS boundary

This is the second cross-layer rule at the OS boundary. What crosses between a
platform and core is plain data in core's vocabulary: positions in logical px,
`Key`s, strings, bytes, core's own enums. Translating the OS's formats into
those terms happens in the platform project. (For example, a file manager's
`text/uri-list` becomes plain paths before it reaches core.)

*Anti-pattern:* anything of the OS's reaching core: a native handle, a protocol
object, a platform library's enum or struct, a format core would have to parse
for one OS. Core then knows that OS, without a project reference to show it.

### Things in the UI are claims on boxes

When an integration is about a place in the UI (a drop target, the pointer's
shape over a splitter), a box claims it and asks what happened, as it does for
a press: an `InteractionKinds` flag and fields on `Interaction`. Ask order is
z-order, so the box on top wins without the app routing anything. Only what has
no place in the UI stays a window-wide event or runtime property.

### Hosts differ, so the contract allows less

Not every OS can report or do everything. One host reports a drop without the
drag before it; another holds only text on its clipboard. The contract is
written so a host that can do less does less, never something wrong:

- A hook it cannot provide is null. Missing information is a sentinel, not an
  exception: a position of NaN, an empty type list, an empty read.
- Core's behaviour with the lesser host is defined and tested. A drop with no
  position goes to no box and stays in the frame's events.
- The app-facing API is the same on every host. An app built against it
  compiles and runs everywhere, and does less where the host can.
- A PR says which hosts it covers and what an app sees on the others.

### Desktop services are one project of their own

Features that are not about the window (a file chooser, notifications, opening
a URL) live in one desktop services project, built the way platforms and
renderers are: one API, with a layer for each OS inside the project (a Linux
portal layer, a macOS layer, a Win32 layer), and the OS's layer chosen at
compile time. The app calls the services directly. Core does not know the
project exists.

A service's API is immediate mode. The caller holds the service's state struct
(for a file chooser: the options in; pending, chosen with paths, or cancelled
out), calls it every frame, and reads the status. How a layer waits on the OS
(a thread, D-Bus, a run loop) stays inside it. No `Task` or `await` reaches the
caller.

NOTE: today the Linux file chooser is its own project,
[bibui-platform-portal](../bibui-platform-portal/), with a `Task`-based API. Both
are known debt against this rule: it becomes the Linux layer of the desktop
services project.

### Sorting a feature

Answer these in order. The first "yes" gives the feature's shape.

1. Is it not about the window? → a **desktop service**.
2. Does the OS report it without being asked? → a **`WindowEvent`** for
   something that happened, or a **`WindowFrame` field** for what the window
   is now.
3. Is it about a place in the UI? → also a **claim on a box**.
4. Does bibui need data the OS holds now? → a **`Get…`** on `OSWindow`.
5. Does bibui want something done in the OS? → a **`Set…`** on `OSWindow`.
   A result of that work becomes available at a later BeginFrame.
6. None of these → it is probably not bibui's. Say so in the issue.

A feature can take more than one: a file drop is 2 and 3.

### Examples

Each example names the shape, what crosses, where the meaning lives, what a
host that cannot do it gives, and the wrong shape a PR might reach for.

**Files dropped on a box.**
- *Shape:* pointer input bibui already has (a `MouseMove` and a `MouseUp`
  marked as carrying a drag, and the pointer leaving), a claim
  (`InteractionKinds.Drop`), and two `Get…` calls (`GetDragTypes`,
  `GetDragData`).
- *What crosses:* positions in logical px, the mark that a drag is held, and
  through the `Get…` calls, MIME types and bytes (for files, `text/uri-list`'s content as
  plain paths).
- *Meaning:* core treats the drag as hover and the drop as a release over the
  hot box; the box claiming `Drop` takes it.
- *A host that cannot:* one that reports no drag before the drop sends only
  the release. One that knows no position sends NaN, and the drop goes to no
  box and stays in the frame's events.
- *Wrong shape:* the platform hit-testing boxes itself; a separate drop event
  beside the pointer events; a drag system in core beside hot, active and
  claims; the platform handing core the OS's drag object.

**Paste by type.**
- *Shape:* `Get…` calls, on Ctrl+V: `GetClipboardTypes`, then
  `GetClipboardData`.
- *What crosses:* MIME types as strings, and bytes.
- *Meaning:* the app picks the type it wants from what is offered.
- *A host that cannot:* `GetClipboardTypes` and `GetClipboardData` are null;
  the app sees no types and reads nothing, and text paste works as before.
- *Wrong shape:* an `IClipboard` a platform implements; every type's bytes
  read every frame into the events; the platform choosing the type.

**Copy.**
- *Shape:* a `Set…`: the text field calls `SetClipboardText` when it handles
  Ctrl+C or Ctrl+X.
- *What crosses:* the copied text.
- *Meaning:* the app decides what to copy; the platform decides which formats
  its OS stores it as, and when.
- *A host that cannot:* `SetClipboardText` is null, and nothing is copied.
- *Wrong shape:* core handing over MIME types and encoded bytes, which is the
  OS's format, not the intent; a caller keeping what it last copied to
  compare.

**The window's title.**
- *Shape:* a `Set…`: the app calls `SetTitle` with the title it wants.
- *What crosses:* a string.
- *Meaning:* the app's; the platform only shows it. Core is not involved.
- *A host that cannot:* `SetTitle` is null, and the title is not shown.
- *Wrong shape:* a field on `WindowFrame`, which is what the window reports,
  not what the app asks; a title passed through core; the app keeping the
  last title it set, to compare.

**The pointer's shape.**
- *Shape:* a box asks for a shape (`Box.Cursor`, taken from the cursor
  scope, `BeginCursor`/`EndCursor`, when it is made); at the end of every
  build core calls `SetCursor` with the active box's shape, or else the hot
  box's, or else `Default`.
- *What crosses:* a `CursorShape`.
- *Meaning:* core decides which box's shape wins, as it decides hot and active.
- *A host that cannot:* `SetCursor` is null, and the pointer keeps its shape.
- *Wrong shape:* an app-wide setter that every widget overwrites; the platform
  tracking hover itself; core keeping the last shape it set, to compare.

**Display scale or dark mode changes.**
- *Shape:* `WindowFrame` fields, pulled at BeginFrame.
- *What crosses:* a scale factor, a flag.
- *Meaning:* core rescales or picks the theme.
- *A host that cannot:* reports a scale of 1 and no dark mode.
- *Wrong shape:* a `Get…` polled every frame for what the window reports
  anyway.

**Text input through an input method (IME).**
- *Shape:* a `Set…` (the focused field's caret rectangle), and `WindowEvent`s
  back (composition started, changed, committed).
- *What crosses:* a rectangle in logical px; composed text.
- *Meaning:* core decides which field is composing, as it decides focus.
- *A host that cannot:* sends no composition events, and typing works as
  today.
- *Wrong shape:* the platform inserting committed text into the field itself;
  an `ITextInputClient` the platform calls back into.

**A file chooser.**
- *Shape:* a desktop service.
- *What crosses:* nothing through core. The app holds the chooser's state and
  calls it every frame until it is chosen or cancelled.
- *Meaning:* the app's.
- *A host that cannot:* the service reports it is not available, and the app
  hides the button.
- *Wrong shape:* a `Task` the app awaits; a `Get…` that opens a dialog; a
  call that blocks the loop while the dialog is open.

### Shapes we reject

A reviewer can match a diff against these without reading the design:

- An interface a platform implements. (Hooks are named delegates in a struct.)
- A platform type, handle or enum in a core signature. (Only bibui's terms
  cross.)
- Core keeping an OS object between frames, or a mirror of the OS's state.
  (One source of truth.)
- An `OSWindow` call named neither `Get…` nor `Set…`, other than `Wake`.
- A `Get…` that changes something, or starts work in the OS. (That is a
  `Set…`.)
- A `Set…` that hands over the OS's format (MIME types, encoded bytes) instead
  of bibui's intent. (The window layer interprets.)
- A caller keeping what it last sent to `OSWindow`, to compare. (Immediate
  mode; the platform owns the OS's state.)
- A lambda made per call for a hook. (Hooks are made once.)
- Per-OS branches or `#if` in core. (That is the platform's job.)
- A feature with no defined behaviour when its hook is null. (Hosts differ.)
- `Task` or `await` reaching core or the app. (No async.)
- A platform deciding meaning: hit-testing, counting clicks, choosing a type.
  (Platforms report, core interprets.)

### Testing without a window

Everything bibui needs from the OS goes through `OSWindow`, so bibui runs
without a window. A test hands the runtime an `OSWindow` of its own: its
`Get…` hooks answer with what the test set up, and its `Set…` hooks record what
was asked, so a test can check what bibui asked the OS to do. Together with
`WindowEvent`s for input, a `WindowFrame` the test builds, and the managed
renderer drawing into memory, a whole app runs headless, in tests and in CI.

A platform's own code is tested separately, on its transformations: tests give
them the OS's data and check the bibui data that comes out (rule P14). The thin
steps that carry a decision out against the OS are not covered where running
them would act on the person's session (the Wayland clipboard's copy and
receive); live probes cover what can run without that, such as binding globals
and making and tearing down protocol objects.

### What a PR for an integration shows

- Its shape, by the sorting questions, and that it follows that shape.
- The new data: `WindowEventKind`s, `WindowFrame` fields, hooks, runtime
  properties, `InteractionKinds` flags, and the exact meaning of each,
  including its sentinel and what a null hook gives.
- Tests on both sides, without a real OS: runtime tests that send the
  `WindowEvent`s a host would through a test `OSWindow`, and platform tests
  that give the platform's transformations the OS's data and check the bibui
  data that comes out. A platform has no test seam of its own (rule P14).
- Which hosts are covered, and what an app sees on the others.

## bibui-core

### Purpose

Build a user interface each frame from boxes and text, lay it out, and record
it as a `DrawList`, without knowing which platform shows it or which renderer
draws it.

### Owns

- The UI tree: `UiNode`, `Box` and `Text`, and the components composed from them.
- Layout.
- The meaning of input: `WindowEvent`s in, `BibUiEvent`s out.
- Interaction state across frames: hot, active, focus, retained boxes, animation.
- Themes, and resolving theme tokens to colours and sizes.
- Recording a frame as a `DrawList`.

### Never

- Opens a window or talks to an OS other than through `OSWindow`, the window's
  hooks it is handed. It calls down into `OSWindow`, never into a platform by
  name.
- Calls a renderer, or knows about Skia or OpenGL.
- Holds application state.
- Adds a node type beyond `Box` and `Text`.
- Uses async/await.

### Depends on

`bibui-text`, for measuring, shaping and wrapping text. No other bibui project.

### Immediate mode API and Who State Management

Bibui uses an immediate mode API for building the user interfaces:
At each frame you define the entire UI tree and render it in one immediate
mode pass. The pass describes what should appear on screen this frame.

Allthough this is the API, it doesn't mean that bibui holds now cross-frame
state. In bibui, we for instance recycle all UI nodes, so a steady frame
allocates nothing. We also store cross-frame animation state, hot/active
interaction state like defined by Casey Muratori. bibui also stores the nodes
last frame's positions uch that we can hit test clicks and interactions against
the last known UI tree bounding boxes.

bibui will never, and never should never, hold application specific state:
All state needed to render some UI node or subtree must be passed in, and bibui
expects that you hold you state in whatever fashion makes sense for your application.
This is standard immediate-mode UI practice where the UI library doesn't hold
duplicated application state used only for UI and rendering work.

This also ties in to what you can expect from builtin UI components:
they will expect you to hold the state and pass it in. They should never
retain state.

### Builtin UI Components and Data Structures

Bibui tries to ship with nice to use builtin "Widgets" or "UI components"
found in [bibui-core/src/Runtime](../bibui-core/src/Runtime) with good defaults.
Some of these are basic widget-like components such as

- Slider
- Toggle
- Buttons
- Dialogs, Checkboxes
- and much more

Other components are more complicated such as [TextField](../bibui-core/src/Runtime/TextField.cs)
or the [markdown viewer](../bibui-core/src/Runtime/Markdown.cs).

In all cases, the state is passed into the widgets, and not stored on the widget.
For instance, the `MultiLine` textfield in `TextField.cs` renders a flat `BibuiStr`
on multiple lines, wrapped by newline characters and the outer box width.
The caller is expected to pass in the flat text string (`BibuiStr`) and edit state.
That is, the stateful part of the text is expected to sit with the caller.
What bibui stores in its text layer is line wrapping information - at which character
or word do we wrap lines.

#### What state bibui keeps, and why

State in a bibui app falls into three kinds, and only one of them is the app's.

1. **App state** is owned by the app and passed in every frame: the text in a
   field, a checkbox's value, a slider's position. bibui never holds it.
   A component takes the value to draw and returns what happened; the caller
   updates its own state.
2. **Interaction state** is what bibui must remember across frames for the UI
   to behave: which box is hot, active or focused, retained boxes
   (`runtime.BoxFromId`), where an animation is, and a field's width last frame
   (`TextField.cs` wraps at last frame's width, before this frame's layout).
   This state changes behaviour, so bibui owns it.
3. **Memoised derived data** is the result of a pure function of inputs the
   caller already passes, kept so it isn't computed again. Throwing it away
   changes nothing but time.

The line wrap cache is the third kind. `TextLayer.LinesFromText`
([TextLayer.cs](../bibui-text/src/TextLayer.cs)) answers "what are this text's
lines at this width?", and keeps the answer in a wrap node (`WrapNode`)
([Fonts.cs](../bibui-text/src/Fonts.cs)). The key is a hash of everything that
can move a line break: the characters, the width, the style, the scale and the
wrap mode. A changed input is therefore a different key, never a stale entry,
and nothing has to invalidate the cache. A wrap nobody asks for in 60 frames is
evicted at the end of a frame onto a free list, and the next miss reuses its
array, so once the working set is covered, wrapping allocates nothing.

The cache exists for performance only. Four 2,500-character multi-line fields
cost about 13 µs of build per frame when their wraps are cached, and about
28 µs when every frame misses, as it does while typing (#67). Only the
multi-line fields (`TextField`, `StyledTextField`) use it: a plain `Text` is one
line whatever room it is given, and is never wrapped.

Not every derived value is worth keeping. #61 removed the per-line caches for
width, runs and shape, because hashing a line to look it up cost about as much
as measuring it again. Single-line text is now walked again every frame, with
nothing kept. Wrapping a paragraph costs far more than hashing it, so that
cache stayed.

**The rule:** a cache is allowed when its key covers every input and dropping it
changes nothing but time. A cache that needs invalidating is state, and a PR
that adds one must say why, and preferable shouldn't exists unless followed
by a very strong argument follows.

NOTE: lines handed out by `LinesFromText` are good until the frame ends. Held
past that, they may belong to another text's wrap.

#### Future work

Thiese should move to their own `bibui-widgets` project.

## bibui-text

### Purpose

Answer questions about text: which face sets a character, a text's glyphs
and their pens, how wide a text is, where its grapheme clusters are, where its
lines break at a given width, and what each glyph drawn is: its box, and its
raster when a renderer asks for it.

### Owns

- Fonts and faces (`Fonts`, `FontFace`), and finding them on the system.
- Strikes: a face at a size, with its glyph tables and advances. Each is a
  node (a `sealed` class, `StrikeNode`) found by its font and size on the
  engine's intrusive hash chains (`Hash` in `bibui-stdlib`), freed after 600
  frames unused onto a free list, and reused by the next strike made. A handle
  to one (`FontStrike`, a struct) refers to the node and carries a generation,
  so one kept past that is known to be stale and the strike is made again.
- Shaping: each frame's glyphs, in a buffer emptied every frame, and the shapes
  of grapheme clusters (`ClusterShape` nodes, at most 1,024, the least
  recently used reused), found on hash chains by a hash of their chars and style.
- Glyph nodes: a glyph as it is drawn (strike, glyph id, quarter-pixel phase,
  edges, hinting), with its raster's box and a generation and no pixels. A
  colour glyph sits on whole pixels: its node is at phase 0 for every phase. Each
  is a node (a `sealed` class, `GlyphNode`) found by its key on the engine's
  hash chains, freed after 600 frames unrecorded or with its strike onto a
  free list, and reused by the next glyph made. A draw list names one by a
  `GlyphRef` (a struct: the node's id and generation), since its entries are
  native memory. Once a glyph is recorded in a frame, the rest of that frame
  finds its ref in its strike's glyph slots (a direct table by glyph id and
  phase, on the strike's arena), with no hash and no node touched; a slot is
  good only in the frame it was filled in, so nothing invalidates it.
- The text policy its rasters are made with (#144): no horizontal hinting,
  light hinting below a device scale of 2 and none from 2, stems darkened at
  small sizes for renderers that blend in linear light.
- The line wrap cache (`WrapNode`s on an LRU and a free list, found on
  `Fonts.WrapHeads`' hash chains), a memo with nothing to invalidate.

### Never

- Draws text, or keeps pixels. `GlyphRasterInto` writes one glyph node's
  raster (coverage, or a colour glyph's RGBA) into memory the caller gives, a transformation of the node's data
  as measuring is of chars; the atlases, and drawing, are the renderers'.
- Knows about `UiNode`, themes or anything else in `bibui-core`.
- Keeps state that needs invalidating.

### Depends on

`bibui-stdlib` only. Natively, FreeType and HarfBuzz.

### Text Layer and Text Rendering


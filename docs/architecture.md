# Purpose

This document is meant to detail the architecture of bibui, and help agents
and humans write PRs and feature requests for bibui.

We will go over the different layers of bibui, and in the end we will pose 
the question any human/agent should ask when writing code to see if it fits
within the spirit of bibui.

# Architecture

Bibui has an architecture defined by projects and layers, where a project
exit to group a single or multiple layers together.

Both projects and layers must only point downwards for their dependencies.
At the bottom, we have leaf level projects/layers such as `bibui-gl`
which sets up OpenGL for rendering, but know nothing about bibui apps.
Similarly, bibui-text exists to answer questions about text such as sizing,
fonts, grapheme clusters and more. It also depends on nothing. 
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
For [samples/counter](samples/counter) we specify a simple bibui program in
[samples/counter/program.cs][samples/counter/program.cs] which doesn't depend
on any specific OS platform or renderer. The app only depends on `BibuiRuntime` 
and `BibuiApp`.

`BibuiRuntime` is a fat class with everything you need to build up bibui
user interfaces. A typical app, has one instance to be used everywhere.

`BibuiApp` glues together a platform with a renderer. It is a convenicence
helper for openeing a window, rendering to it, and getting user inputs from
the OS.
In [BibuiApp.cs](bibui-apps/BibuiApp.cs) the class is defined as partial,
and the actual implementation of BibuiApp for each platform gets compiled in
when you choose a platform such as [Silk](bibui-platform-silk) for the window
and inputs and  [Skia + OpenGL](bibui-raster-skia) for rendering.
This way, you can compile the same bibui app to different platforms by changing
the compile target for the platform+renderer, and you won't have compiled in
dependencies for other platforms.

We provide a set of curated platforms + renderers we use, but the layered 
architecture lets you implement your own platform+renderer.
Note also, that you don't need to use `BibuiApp` when building a bibui app.
We provide it as a convenicence interface to give a standardized way to start
and manage a bibui application.

## Bibui Layers and Projects

Bibui consists of a combination of multiple projects and layers within a project.
Each project contains at least one layer to define what the project can do.
A project may also define multiple layers. In either case,
projects and layers are organized hierarchically so that dependencies only point 
downward to projects and layers beneath.
For instance, in the `counter` sample app using Silk+GL, we use at least 4 projects

```
bibui-app -> bibui-core -> bibui-platform-silk
                        -> bibui-rasster-skia
```

All platform and rasters must share the same API, which is what enables us to 
at compile time change out either the platform or raster.
For instance, we may build a macOS cocoa platform, but reuse the Skia raster.

bibui-core sits at the bottom, and knows nothing of how to raster using Skia.
Instead the bibui skia renderer gets access to `bibui-core` and can use the
layers and data structures in that project for rendering.

### Core bibui project

One of the most important top level project is the [core bibui layer](bibui-core/src/). 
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

**Public**
This defines the core data structures of Bibui. This includes the bibui 
[layout nodes](bibui-core/src/Public/LayoutNodes.cs) such as `UiNode` and `Box`
and concrete [builtin components](bibui-core/src/Public/Componentmodels.cs) such as
`Text` for showing text. This part of the codebase could currently use a refactor.
We have a needles inheritance hierarchy where everything inherits from UiNode,
including a UiComponent. We should ideally have just UiNode, or perhaps Box,
and at most one level of inheritance for Text if any.

In short, you can think of the only bibui builtin components as being `Box` or
`Text`. There will not come anything else, and you must compose these to build 
up your interface.

Other cores data structures defined in the `Public` layer are things like strings,
and platform independent events such as `BibUiEvent`.
2
In short this layer defines everything that lets bibui-core be completely independent
of any platform. 

- `
**Layout**
This layer is inspired by [reference to rfleury]() for an auto-layout algorithm 
working on the builtin bibui components.

#### Important data structures

### Platform layer

`bibui-core` by itself is platform independent. For input, the core translates
generic [window events](bibui-core/src/Platform/WindowEvent.cs) into intent 
[BibUiEvent](bibui-core/src/Public/BibUiEvent.cs) which bibui boxes can consume.

This leaves a gap for how OS and platform events get pushed into bibui.
A platform is therefore responsible for translating its own events
into `WindowEvent`s and pass it to the bibui runtime.

Similarly, to relay the size of the OS window, we use the `WindowFrame` struct
which we update each frame.

To build a new platform for bibui-core, you therefore just need to write a
layer that can transform the platform dependent events into bibui-events.
Similarly, you will have to hook an existing bibui renderer into your new
platform or build a new one that fits the platform.

#### Layers

Each platform simply has a single layer that translates platform events into bibui events.
The implementation is different for each platform, and the details don't matter.


#### Important data structures

- WindowEvent
- WindowFrame

### Text layer

The text layer is a leaf project in bibui found in [bibui-text](bibui-text/src/).
This layer depends on the native HarfBuzz and FreeType libraries. This layer
currently doesn't do any rendering, but only text measuring.

For the Skia renderer, we still use Skia for rendering, and this misallignment might cause
us issues. 

#### Layers

#### Important data structures

### Render layer

Builtin to bibui are three different renderers in their own project:

- [bibui-raster-skia](bibui-raster-skia/) renders using Skia. 
Together with the platform, this can render either on the CPU or OpenGL
- [bibui-raster-managed](bibui-raster-managed) uses a simple c# rasterizer

The pattern for a rasterizer is again that it translates the `DrawOp`s from the
`Draw` layer of `bibui-core` to draw calls that makes sense in that layer.
There is no `IRaster` interface, or virtual methods, that is configured to setup
a specific rasterizer. It is pure data flowing from one layer to the next.

This also avoids the pattern often seen with interfaces where `IRaster` ends up
covering just a common subset accross renderers. With a data-first approach,
if there is no natural `DrawOp` on the rasterizer, you must interpret the op
into something the rasterizer has.

#### Important data structures

# Goals

In this section we outline the general goals for bibui.
The idea is to get an overview of what bibui tries to do, and what it shouldn't do.
The hope is that before submitting a change request to bibui, it should be
obvious weather this is a fit for the bibui library, or if it should live in your 
own internal app.

## Non-goals

<!-- What bibui will not do. One line each, pointing to the section with the reason. -->

## Architecture

### Only Downwards Dependent Layer dependencies

There must never be a cycle between a project or layers.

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

Whenever you must make an API where information has to travel accross layer
or project boundaries, it should be defined in terms of what data structure 
needs to be passed across and shared.

## Memory and Performance

### Don't Rely on the GC

Bibui tries to either use structs, or reuse class instances through pooling
and free-lists.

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

- Opens a window or talks to an OS. (It does call back into the platform today,
  through two delegates the app sets: `WakeUp` and `WindowClipboard`.)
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
found in [bibui-core/src/Runtime](bibui-core/src/Runtime) with good defaults. 
Some of these are basic widget-like components such as

- Slider
- Toggle
- Buttons
- Dialogs, Checkboxes
- and much more

Other components are more complicated such as [TextField](bibui-core/src/Runtime/TextField.cs)
or the [markdown viewer](bibui-core/src/Runtime/Markdown.cs).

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
([TextLayer.cs](bibui-text/src/TextLayer.cs)) answers "what are this text's
lines at this width?", and keeps the answer in `Fonts.Wraps`
([Fonts.cs](bibui-text/src/Fonts.cs)). The key is a hash of everything that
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

Answer questions about text: which face sets a character, the glyphs and
advances of a run, how wide a text is, where its grapheme clusters are, and
where its lines break at a given width.

### Owns

- Fonts and faces (`Fonts`, `FontFace`), and finding them on the system.
- Glyph tables and advances for each face and size.
- Shaping: each frame's runs, in a buffer emptied every frame.
- The line wrap cache (`Fonts.Wraps`), a memo with nothing to invalidate.

### Never

- Draws or rasterises text. Glyph masks live in `bibui-glyphs`, drawing in the renderers.
- Knows about `UiNode`, themes or anything else in `bibui-core`.
- Keeps state that needs invalidating.

### Depends on

No bibui project. Natively, FreeType and HarfBuzz.

### Text Layer and Text Rendering

# Considerations when you want to update bibui

## Checklist

<!-- The questions to answer before writing code, and again in the PR description. Each one points to the rule it checks. -->

# Fixes: where bibui and its architecture document disagree

Step 1 of [architecture-plan.md](architecture-plan.md). Each item is either
**fix now** (step 4), or **deferred**: known debt that the architecture
document records, so a reviewer neither copies it nor fixes it on the side of
another change.

Line numbers are as of `main` at f0e8085.

## Code that breaks the document (fix now)

Grouped so each group can be one PR.

### A. The clipboard becomes hooks in `OSWindow`

| # | Today | Where | Rule it breaks | Fix | Breaks API |
|---|---|---|---|---|---|
| A1 | `WindowClipboard` is a tuple of `Func`/`Action` | `BibuiRuntime.Input.cs:47` | Hooks are named delegates in structs | `ClipboardHooks` inside `OSWindow`: `GetData` for paste (text for now), `SetContent` for copy | Yes |
| A2 | `ClipboardGet`/`ClipboardSet` override the window's clipboard a second time | `BibuiRuntime.Input.cs:23-36` | Hooks are few; one bridge, one place | Remove. A test replaces the hook in `runtime.OS` | Yes |
| A3 | Copy calls the clipboard during the build | `TextField.cs:244`, `StyledTextField.cs:215` | Tells run in `EndBuild` | When a copy or cut is handled, the build fills the runtime's `ClipboardContent` (kind `Text`, the text captured into a runtime-owned `BibuiStr`); `EndBuild` calls `SetContent` with it and clears it. The text is captured then, not referenced: a cut deletes the selection in the same step, and the app's text may change later in the build | No |

The `TODO(K)` on `WindowClipboard` ("should be something we get from a window
handle") is closed by this group.

### B. The platform sets `OSWindow` once

| # | Today | Where | Rule it breaks | Fix | Breaks API |
|---|---|---|---|---|---|
| B1 | The window reaches core through separate delegates (`WindowClipboard`, `WakeUp`) | `BibuiRuntime.Input.cs:47`, `BibuiRuntime.cs:151` | The window layer is one hook struct, `OSWindow` | `runtime.OS`, set once when the window is connected; `WindowFrame` and the events stay `BeginBuild`'s arguments | Deprecation of the old delegates |
| B2 | Every window host wires the clipboard and wake-up by hand | the five `bibui-apps/*` packages, `samples/counter-browser` | — | Each platform window builds its `OSWindow` once, binding method groups; the app packages set `runtime.OS = window.OS` | No |
| B3 | Silk, Wayland and browser windows expose `SetCursor` that no build reaches | `SilkWindow`, `WaylandWindow`, `BrowserWindow` | — | Bind it to `WindowHooks.SetCursor` now, so a later cursor feature only adds the build's side | No |

Groups A, B and C land together, or B first.

### C. Wake belongs to the window layer

| # | Today | Where | Rule it breaks | Fix | Breaks API |
|---|---|---|---|---|---|
| C1 | `runtime.WakeUp` is a separate delegate, and nothing says app code must not call it | `BibuiRuntime.cs:145-151` | Wake is a hook of the window layer; app code calls `RequestFrame` | `OSWindow.Window.Wake`, called only by `RequestFrame`; documented as the one hook callable from any thread, in its comment and in `docs/concepts.md` | Deprecation of `WakeUp` |

### D. Desktop services become one project

| # | Today | Where | Rule it breaks | Fix | Breaks API |
|---|---|---|---|---|---|
| D1 | The file chooser is its own project, `bibui-platform-portal` | `bibui-platform-portal/` | Desktop services are one project, with a layer per OS | A `bibui-desktop` project (name to settle), with the portal code as its Linux layer, chosen at compile time | Yes: package renamed |
| D2 | Its API is `Task`-based (`OpenAsync`, `SaveAsync`, `ChooseAsync`, …) | `FileChooser.cs:185-237` | No async; desktop services are immediate mode | A caller-held state struct, called every frame, reporting pending, chosen with paths, or cancelled. The D-Bus wait stays inside the Linux layer | Yes |

### E. Leftovers

| # | Today | Where | Fix |
|---|---|---|---|
| E1 | `bibui-automation/` holds only `bin` and `obj` (not tracked by git) | repository root | Delete it locally |

### F. Interfaces outside core

The rule: an interface may be used for performance or as a type constraint,
for example to specialise a hot loop over structs. An interface may not be
used to say what something *is* or *can do*: no `IDrawable`, `IKeyboard`,
`IInput`, `IClipboard`. Those are hook structs or concrete types.

| # | Interface | Where | Kind | Fix |
|---|---|---|---|---|
| F1 | `ICoverageSink`, `IHairlineSink` | `bibui-raster-managed/src` | Generic constraint over structs: specialises the rasteriser's hot loops, with no virtual calls | **Allowed.** Nothing to fix |
| F2 | `IClipboardWire`, `IBufferAllocator<T>`, `ICursorSink` | `bibui-platform-wayland` | Test seams: production code and fakes in `tests/wayland-tests` | Hook structs with named delegates |
| F3 | `IWaylandFeature`, `IPointerCursorHooks` | `bibui-platform-wayland` | A list of features, and an interface with one implementation | Concrete types; the features as fields of the window |
| F4 | `IPathStroker`, `IMaskBlur` (public) | `bibui-raster-managed/src/Paint.cs:99,114` | Public, one production implementation each (and one test stroker) | A named delegate in a struct, or the concrete type. Breaks `Bibui.Raster.Managed`'s API |

F2 and F3 are one PR (Wayland); F4 is its own (managed rasteriser).

The browser platform's async start-up (`BrowserWindow.OpenAsync`,
`BrowserInterop.LoadAsync`) is not fixed: see deferred item H9.

### I. Paint order follows ask order

Input and painting disagree about what is on top. Input follows **ask order**:
the first box to ask about a point takes it. Painting follows **tree order**:
`Painter` walks the tree in order (`Painter.cs:1-15`), so a later child is
drawn over an earlier one. Because of that, a container must ask after the
controls inside it, and an overlay cannot simply be built where its trigger is:
a dropdown is lifted out into a floating root and linked as the tree's last
child (`BibuiRuntime.DropDowns.cs:213-219`), only so that it is painted on top.

| # | Today | Where | Rule it breaks | Fix | Breaks API |
|---|---|---|---|---|---|
| I1 | Paint order is tree order, input order is ask order | `Painter.cs`, `BibuiRuntime.Interactions.cs` | Derive from state you already have: z-order is decided once, by asking, and painting should follow it rather than keep its own order | Paint in reverse ask order: a box that asked earlier is painted later, so what takes the input is what is seen on top | Pixels may change where a tree relied on tree order |
| I2 | `Select`, `Menu` and `Dialog` are built into floating roots linked last | `BibuiRuntime.DropDowns.cs` | Roots are only for what truly is a root | With I1, a select's list stays in the tree where it is built. A root is kept only for what has no place in the tree | Possibly: `BeginDropDown` returns a box in place |

Open questions for the design, before I1 is built:

- **Boxes that never ask.** Pooled boxes, `Text` and icons have no place in ask
  order. The likely answer: they are painted with the nearest box that asked,
  in tree order beneath it.
- **Clipping.** A list built in place inside a clipping parent, such as a
  scroll view, would be clipped by it. Something must let a box escape its
  ancestors' clip, or such a list remains a root.
- **Content asked earlier in the build.** A box built before the select asks
  before the select's list, so it would take input and be painted over the
  list. Today the open dropdown's rectangle belongs to the dropdown, whoever
  asks first. That rule, or a replacement for it, must also decide paint order,
  or the list must ask before that content.
- **What truly is a root.** Which overlays have no place in the tree at all:
  the tooltip, which follows the pointer and claims nothing; a modal dialog
  over the whole window?

The pixel fixtures show exactly which pictures I1 changes; each change is
either intended or a tree that must ask in a different order.

## The document says something false or unfinished (fix in step 3)

| # | Where in `architecture.md` | Problem | Fix |
|---|---|---|---|
| G1 | "Bibui Layers and Projects", the diagram | Arrows point the wrong way (`bibui-core -> bibui-platform-silk`); "rasster"; the code fence was not closed in an earlier draft | Redraw from the project references: app → core, platform, raster; platform → core |
| G2 | "Architecture", first paragraphs | `bibui-gl` is called a leaf that "knows nothing about bibui apps"; it references `bibui-core` | Name the real leaves (`bibui-text`, `bibui-raster-managed/src`, `bibui-platform-portal`), and say `bibui-gl` uses core's pixel types |
| G3 | "Core bibui project", Draw | "Draw uses no other layers": `Painter` uses `UiNode`, `Box`, `ThemeTokens` and `WindowFrame` | State it as the target, and point to the deferred cycle items |
| G4 | "Core bibui project", the layer list | Lists Draw, Imaging, Layout, Runtime, Theming; leaves out Public (then describes it), `TextEdit` and `Runtime.Platform` | List all of them |
| G5 | "Core bibui project", Public | A stray `2` and `` - ` `` | Remove |
| G6 | "Layout" | `[reference to rfleury]()` is an empty link | Link the source, or remove |
| G7 | Links throughout | Paths are relative to the repository root, but the file is in `docs/`; `bibui-core/src/Platform/WindowEvent.cs` is really `Runtime/Platform/`; `Componentmodels.cs` is `ComponentModels.cs` | Prefix `../`, fix the two paths |
| G8 | "Render layer" | "three different renderers", two listed | List what exists: Skia (CPU and GL), managed |
| G9 | "Only Downwards Dependent Layer dependencies" | "There must never be a cycle": core has three | Keep the rule for new code; add a known debt section listing the cycles (see deferred) |
| G10 | "bibui-core", Never | The `WakeUp`/`WindowClipboard` note | Rewrite after groups A–C: core calls down into `OSWindow`, never into a platform by name |
| G11 | "Builtin widgets" | Ends at `TODO: CONTINUE HERE` and a half sentence | Finish |
| G12 | "Non-goals", "Checklist" | Checklist is a placeholder | Write |
| G13 | "Text layer", "bibui-text" goals | Empty "Layers" and "Important data structures"; empty "Text Layer and Text Rendering" | Write, or remove the headings |
| G14 | (missing) | No known debt section | Add one, from the deferred list below |
| G15 | "Style of Data Structures" | Says bibui prefers no interfaces, without the line between allowed and not | State the rule from group F: interfaces for performance and type constraints only, never to say what something is or can do |

## Deferred: known debt, recorded in the document

None of these breaks the document's spirit (data crosses, nothing mirrors,
calls go down), but each breaks a rule as written. The document lists them, so
a reviewer neither copies them nor fixes them on the side of another change.

| # | Debt | Where | Rule it breaks | Later fix |
|---|---|---|---|---|
| H1 | Draw ⇄ Public cycle | `Painter`, `DrawContext`, paint types | No cycles | Split recording (`Painter`) from the `DrawList` and its paint types |
| H2 | Public ⇄ Theming cycle | `UiColor.Token(Func<ColorTokens,string>)`, `FontSize.In(ThemeTokens)`, `MotionRates.From` | No cycles | Style values as data (`ColorRole`), resolution as Theming's functions |
| H3 | Draw → Runtime.Platform | `Painter.Record` takes `WindowFrame` | Layers point down | Goes away with H1 |
| H4 | `Box.Draw` set to a capturing lambda every frame | `samples/showcase/Charts.cs:20`, `Shell.cs:214`, `Sky.cs:43`, `DemoTexture.cs:70` | Hooks are made once; no garbage per frame | Draw callbacks set up once |
| H5 | `UiNode` inheritance (`UiComponent`, `Text`, …) | `Public/LayoutNodes.cs`, `ComponentModels.cs` | Only `Box` and `Text` | One node type, or `Box` plus `Text` |
| H6 | Every project references all of core for a few types | `bibui-gl`, `bibui-imaging`, the platforms, the rasters | (Layering, not a written rule yet) | Vocabulary projects below core, as in the dependency map proposal |
| H7 | Widgets live in core | `bibui-core/src/Runtime` | (The document's own "Future work") | A `bibui-widgets` project |
| H8 | Skia renders text itself, while measuring is `bibui-text`'s | `bibui-raster-skia` | (Named in the document as a risk) | Decide whether Skia draws `bibui-text`'s glyphs |
| H9 | The browser platform is largely vibe-coded, with little review; it uses async at start-up (`OpenAsync`, `LoadAsync`) | `bibui-platform-browser` | No async; and it has not been held to the rest of the document | Not planned. Treat the browser platform as outside the document's guarantees until it is reviewed |
| H10 | Platform projects depend on `bibui-core`, though logically the window layer is below the UI | every `bibui-platform-*` | Layers point down | Move the window's vocabulary (`WindowEvent`, `WindowFrame`, `CursorShape`, `OSWindow`) below core, with H6 |

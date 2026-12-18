# Changelog

All notable changes to bibui are recorded here. The format is based on
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/). bibui does not
follow Semantic Versioning for now: a minor release may change or remove
public API, marked **Breaking** below ([versioning](docs/versioning.md)).

## [Unreleased]

### Added

- **`Bibui.Commands`: an app's model and the commands that change it.** A `[NodeSet]`
  declares the app's kinds of node as records; each kind gets a typed id whose zero value is
  no node, and a table of rows, read with `RowFromId` and written whole with `Modify`. A
  command is a record in a `[CommandSet]`; a `Model` applies them in the order pushed, as the
  only writer of the tree, and logs a generation per change. The built-in `node.set` (a field
  set to the value of an expression) goes through the same model and wire.
  Values are read through a small expression language (`Expr`) over the model and the symbols
  the app adds for its layers, and seen through lenses. cmdgen, a build step
  the package brings, writes the typed ids, tables, wire names, push methods, an `OpInfo`
  per command, and the app's `Context`: the environment a command runs in, a field per value a
  command declares it reads (`[Context.DependsOn<PanelId>]`: a node, or any type, such as a
  layer's key), kept on the model's stack and
  queued with each command (`Model<Context>`), never sent: the app sets it from its tree.
  A command is one line, its name and its arguments, a simple value or an expression each
  (`CmdText`), sent, logged and sent again as written; `ModelText` reads the model as text. See `packaging/readme/Bibui.Commands.md`.

- **`samples/board`: an app built on Bibui.Commands.** (It drew through Bibui.Views, which is gone: how an
  app draws its model is the app's own code; it does not build until it has its own.) Cases shown as cards on
  a board, and panels that show any node through a lens: a case opened as its vessel tree, a
  query typed into a panel. Its own lenses (the board, the tree), an app data layer (a
  segmentation cache as a `[Place]`), and a `TestSession`, so `bibui-port` reads and drives
  its model.

- **`Bibui.Automation`: a test port for a running app.** `TestPort.Open(runtime, options)`
  makes a Unix socket only the user can reach (`$XDG_RUNTIME_DIR/bibui/<name>-<pid>.sock`)
  and one thread that reads it; the app calls `port.TryPullCmd` at the top of each
  frame and `port.AnswerCmds` at its end, so everything else happens on its loop.
  A client sends one JSON line per request: `test.tree` (the UI tree the last frame
  laid out, each box with its claims by name), `test.ops`, `test.events` (input, as a window reports
  it), `test.screenshot` (written by the app, with a renderer of its choosing) and
  the app's own commands; events and commands are answered once the app has
  settled. An app that does not reference the package ships none of it. See
  `packaging/readme/Bibui.Automation.md`.

- **`test.ops`: what an app can be asked to do,** an entry per command with its wire name,
  label, description, arguments and whether it only reads: the shape of an MCP tool. It
  replaces `test.state` and `test.schema`; a client reads what the app answers, not its
  runtime. A command can answer with a result (`TestPort.ResultCmd`).

- **`TestSession`: a test port with the per-frame work done, and the model answered.** For an
  app with a Bibui.Commands model: events into the frame, screenshots, the agent cursor, and
  `model.get`, `model.log`, `model.schema` and `model.text` answered from the model. A
  command's answer says what it changed. `bibui-port` gains `get` (`--outline`), `log`,
  `schema` and `text`, and `cmd` sends an argument the command takes as text or an
  expression as written.

- **`bibui-port`: the test port from a shell.** `tools/bibui-port`, a
  command-line client published with Native AOT: one native file that starts in
  milliseconds, for scripts and agents. It finds the app's socket, prints the
  tree as an outline (`tree`, `find`), clicks a node by id once it holds still
  and is scrolled into view (`click add`), and sends the app's commands
  (`cmd counter.set Value=10`), `ops` and `screenshot`. The
  gallery's page walk, `samples/component-gallery/test_all_pages.sh`, is a
  shell script on it.
- **`AgentCursor`: what an agent driving the app does, drawn for a person
  watching.** `AgentCursor.FromWindowEvents` folds the agent's pointer from the
  events it sends; `AgentCursorUi.Build(runtime, cursor, size)` draws an arrow
  there with a tag naming the agent and a ring on each click, gliding, fading in
  while `TestPort.HasClient` and out a while after, and says when it has shown
  what the agent did. `bibui-port move` moves the pointer without a click. The
  gallery draws it when started with its test port.
- **`runtime.IsAnimating`**: whether the frame just built left anything moving
  (an eased value, a hover fade, an `Animate`, a transition, a drawing's own
  animation). The runtime asked itself this every frame to request the next;
  now it keeps the answer.
- **Driving an app, further.** `test.screenshot` takes an `id` for one node's
  rect, which the app passes on as `cmd.Region` to
  `FramePixels.Png(runtime, draw, region)`. `bibui-port` gets `type`, `key`
  (modifiers, `--repeat`), `drag`, `hover`, `scroll`, `click --right/--middle`,
  and `screenshot --id`. While a button is held the agent
  cursor follows the pointer at once, so a drag reads as one.
- **Drag and drop as a paste** (#192): a box that claims
  `InteractionKinds.Paste` takes a paste as `Interaction.Pasted`: Ctrl+V
  while it has focus, and a drop from another app while it is hot. While
  such a drag is over the window (`runtime.Dragging`), only boxes that claim
  `Paste` go hot. A drop is an `Edit` with `Paste` and `Source =
  DataSource.Drop`; its `PasteData` is its `text/uri-list`, else its text,
  and `MimeTypesFromEvent` gives its types (`OSWindow.GetDropTypes`).
  `UriList.PathsFromText` (in `Bibui.Stdlib`) makes a URI list local paths. New window events
  `DragEnter`, `DragLeave` and `Drop` carry no position: the drag's motion is
  the pointer's. The Wayland host relays the whole drag; the Silk host only
  the drop, with its paths as a URI list; the browser host none.
  The component gallery's Drop page shows a PNG dropped or pasted on one box.
- **Where a paste comes from, and the types it offers** (#190): a paste
  now says it is one with `BibUiEvent.Source`, a `DataSource` that is
  `Clipboard` for a paste the runtime made from Ctrl+V and `None`, the zero
  value, for every other event. `OSWindow.GetClipboardTypes`
  (`GetClipboardTypesHook`) lists the MIME types the clipboard offers now,
  in its owner's order, and `BibUiEvent.MimeTypesFromEvent(os, ev)` gives
  an event's: the clipboard's for a paste, empty for anything else or on a
  host that cannot list them. An app that takes pictures sees `image/png`
  among them and reads it by its own means. The Wayland host
  lists the selection's types, or the text types it offers its own copy as;
  the Silk host lists `text/plain;charset=utf-8` while the clipboard holds
  text; the browser host lists none (the hook is null). bibui reads no
  data other than text.
- **Undo and redo in the text fields** (#177): `BibUiEventKind.Undo`
  (Ctrl+Z) and `BibUiEventKind.Redo` (Ctrl+Shift+Z, Ctrl+Y; Super reads as
  Ctrl), key-downs both; before, these keys arrived as `Press`. A focused
  text field that edits takes them (they are in `SingleLineEvents` and
  `MultiLineEvents`); read-only and unfocused fields leave them to the app.
  The history is the app's to allow, with two numbers on `TextEditState`:
  `UndoMaxBlocks` and `UndoBlockSize` (16 and 64 KB: 1 MB). With 0 blocks,
  the zero value, or no edit yet, undo and redo change nothing. Typed
  characters merge into one step per word; a run of Backspace or Delete is
  one step; a paste, a cut, a selection replaced and any edit after a caret
  move are steps of their own. The history lives in blocks, each an arena
  with an undo and a redo stack, made as the edits need them; past
  `UndoMaxBlocks` the oldest block goes with the oldest steps. A history
  lasts one editing session: a field clears it, releasing its blocks, when
  it loses focus, and the app calls `TextEditState.ClearUndo(edit)` when it
  changes the text itself or drops a focused edit state. Evicted blocks wait
  for `TextEditState.ReleaseUndo(edit)`, which the fields call once their
  ops are applied. `TextOp.FromStateAndEvent` now keeps the history, so the
  op it returns is expected to be applied. New: `TextOp.FromUndoRecord`,
  `TextUndo` (`UndoBlockFor`, `UndoRecordFromEditState`,
  `UpdateUndoRecord`), `UndoBlock`, `UndoRecord`, `UndoKind` and
  `TextEditState.ZeroEditState()`. The component gallery's live text fields
  have undo.
- **Colour glyphs on the GL renderer** (#174). Emoji (CBDT bitmaps, as Noto
  Color Emoji has) and COLRv0 glyphs are drawn in their own colours by
  `GlRenderer`, at the text's size and on its line, as Skia draws them.
  Before, the GL renderer drew an emoji as nothing (a bitmap face's glyph
  loaded empty) or a COLR glyph as grey coverage in the text colour. The text
  layer gives a colour glyph as `GlyphFormat.Color`: four bytes a pixel, RGBA,
  premultiplied, scaled from a bitmap strike's fixed size, on whole device
  pixels, untouched by the text policy, one node (and one atlas cell) for
  every quarter-pixel phase. The GL atlas keeps them on a page of their own
  (RGBA8). A glyph that is not in colour draws as before. The obsolete
  managed renderer draws no colour glyphs.
- **The pointer's shape** (#178): `Box.Cursor` (`CursorShape`), and a
  cursor scope, `runtime.BeginCursor(shape)`/`EndCursor()` or
  `using (runtime.Cursor(shape))`, from which a box takes its `Cursor` when
  it is made (`Default` with none begun; set afterwards, it overrides the
  scope). At the end of every build the runtime calls `OS.SetCursor` with the
  active box's shape, or else the hot box's, or else `Default`, so a drag
  keeps its box's shape until the release. The text fields, styled and
  Markdown editor fields included, show an I-beam (`CursorShape.Text`) when
  they take events; buttons and everything else stay `Default`. See
  [the pointer's shape](docs/concepts.md#the-pointers-shape).
- **`Bibui.Stdlib`**, a package of its own: the arena (`Arena`, `ArenaSlice<T>`,
  and `Arena.BytesSince`, the bytes pushed since a position as one slice),
  the thread's scratch arena (`Scratch`), and the functions intrusive lists
  need (`Sll`, `Dll`, over struct nodes linked by index and sealed class nodes
  linked by reference). It depends on nothing. `Bibui.Platform.Wayland` now
  depends on it, so an app on the Wayland window gets it with that package.
- **Intrusive hash chains** in `Bibui.Stdlib` (`Hash`, `IHashClassNode<T>`):
  find a sealed class node by a 64-bit key over chain heads the caller owns.
- **`ShelfPacker`** in `Bibui.Stdlib`: an atlas page's cells as data, in
  shelves of size classes; a full page evicts the least recently used, never fails.
- **Glyph nodes** in `Bibui.Text` (#144): `GlyphNode`, `GlyphRef`, `GlyphBox`,
  `GlyphFormat`, read through `TextLayer.GlyphNodeOf`, `GlyphBoxOf`,
  `StrikeOfGlyph` and `FaceOfGlyph`, rasterised by `TextLayer.GlyphRasterInto`.
- `Canvas.DrawA8` (`Bibui.Raster.Managed`) takes a mask whose rows are a
  stride apart.
- `FT.LOAD_TARGET_LIGHT` and `FT.FT_Outline_EmboldenXY` in the FreeType binding.
- **`runtime.StyleRunsFromRanges` and `StyleRunRoomFromRanges`:** the
  `StyleRun`s a `StyledTextField` breaks and measures its text with, from its
  `TextStyleRange`s, public. An app can lay out, count or measure the field's
  lines as the field does, with `TextLayer.LinesFromText`, for example to size
  the field to its lines.
- **`Bibui.Platform.Portal`**, a package of its own: the desktop's own file
  chooser through xdg-desktop-portal's `org.freedesktop.portal.FileChooser`,
  for any bibui window. `FileChooser.OpenAsync(new FileChooserOptions { Title,
  Multiple, Directory, Filters, … })` returns the chosen files or folders as
  local paths, or null when the person cancelled or there is no portal;
  `FileChooser.SaveAsync(new SaveFileOptions { Title, CurrentName,
  CurrentFolder, CurrentFile, Filters, … })` returns where to save a file.
  `ChooseAsync` and `ChooseSaveAsync` say which (`FileChooserOutcome`) and why
  (`Reason`). It holds no thread while the dialog is open, and without a
  session bus or a portal it comes back `Unavailable` rather than throwing.
  `FileChooser.VersionAsync()` asks the portal's version without opening a
  dialog. It speaks D-Bus over the session bus socket itself, with no
  dependency and no reflection, so it publishes with Native AOT. The dialog is
  unparented: exporting a Wayland window's handle (xdg-foreign) is still to
  come.
- **`Bibui.Imaging`**, a package of its own: JPEG and WebP decode, to the same
  straight 8-bit `RgbaImage` as `Png.Decode`, through the system's libraries,
  which are loaded the first time a picture of their kind is decoded. It
  depends on `Bibui.Core` only, links nothing, and `Bibui` includes it.
  - `Jpeg.Decode`, through libjpeg-turbo (`libturbojpeg.so.0`): baseline and
    progressive, every subsampling, grey and Adobe CMYK, turned upright by the
    EXIF orientation (a portrait phone photo comes back portrait).
  - `WebP.Decode`, through libwebp (`libwebp.so.7`): lossy, lossless and either
    with alpha. An animated WebP is refused.
  - Each throws its own `JpegException` or `WebPException` (a `FormatException`,
    as `PngException` is), and `DllNotFoundException` when its library is not
    installed; `Jpeg.IsAvailable` and `WebP.IsAvailable` ask first.
  - **`Images.Decode(bytes)`**: PNG, JPEG or WebP, told apart by the first bytes
    (`Images.FormatOf`, `ImageFormat`), or null for anything it cannot decode:
    an unknown format, a corrupt or truncated file, a missing library. It never
    throws for what is in the bytes. `Images.DecodeFile(path)` is null as well
    for a file that cannot be read. See [Pictures](docs/concepts.md#pictures).
- **`GlRenderer`** in `Bibui.Gl` (#144, #164): draws a `DrawList` with
  OpenGL ES 3.0 (or GL 3.3 core) on a `GlTarget`, with no Skia: shapes,
  gradients, textures, text from a glyph atlas, paths by stencil-then-cover,
  every blend mode, colour matrices, opacity layers, and backdrop and image
  blur. It blends in sRGB values; text alone blends in linear light. See
  [the render layer](docs/architecture.md#render-layer).
- **Path geometry in core** (`PathGeometry`, `Bibui.Core.Draw`, #164): a
  path and a stroke as polygons (flatten, dash, outline, hairlines), which
  both renderers draw paths from.
- `GlFunctions` gains `GL_ZERO` and `GL_ONE_MINUS_SRC_COLOR`.
- **`EglContext`** in `Bibui.Platform.Wayland` (#164): an EGL display, config,
  OpenGL ES 3.0 context and window surface, also usable with no window.
- **`keepLineBreaks`** on `runtime.Markdown`, `MarkdownEditor` and
  `MarkdownDocument.Parse`: every line break in a paragraph breaks the line,
  as in mail and chat, rather than only one after two spaces or a backslash.
  Off by default, as CommonMark has it.

### Changed

- **A paste reads text only when text is offered** (#190). The runtime
  reads the clipboard's text into `PasteData` only when the offered types
  include text (`text/plain`, with or without parameters, `UTF8_STRING`,
  `TEXT` or `STRING`), or when the host cannot list types
  (`GetClipboardTypes` null), as before. Otherwise `PasteData` is null. A
  focused text field still takes every paste: Ctrl+V pastes into what has
  focus, and with no text it changes nothing.
- **The GL atlas keeps no copy of its pages on the CPU** (#174): a new glyph
  is rasterised straight into the frame's upload bytes, and new cells side by
  side on a shelf are one upload. That saves 4 MiB for the coverage page and
  4 MiB for the colour page. Recovering from a lost GL context (not handled
  yet) will mean rasterising the glyphs again, not uploading a copy.
- **Breaking: paint order matches ask order** (#183). The painter draws
  siblings last to first, still a parent before its children, so of two
  overlapping siblings the one built first, which takes the pointer, is drawn
  on top. Where siblings overlap, build the one on top first: a floating card
  or a close mark before what it covers. Pixels change where siblings' ink
  overlaps. The built-in components that layer siblings build the top one
  first: `Slider` its thumb, the text fields their caret, Markdown its
  underlines and strike lines.
- **`Select`, `Popover` and `Menu.BeginBelow` are local overlays** (#183):
  the open list or panel is a floating box under its trigger or anchor
  (`BoxFromId(id, parent: anchor)`), not a dropdown root, so it moves with its
  anchor without lagging a frame, works inside a `Dialog`, and is cut by the
  clips the anchor is built in. A `Popover` or menu is begun right after its
  anchor, before the content it covers. Their open state is still
  `OpenDropDown`'s, dismissed by a press as before, but having no root, one
  no longer built is not closed for it. `BeginDropDown` is for root overlays
  only; roots and the tooltip are now linked as the tree's first children
  rather than its last.
- `docs/versioning.md`: bibui does not follow semantic versioning for now. A
  minor release may change or remove public API, as 1.1.0 and 1.2.0 did;
  each such change is marked **Breaking** in the changelog, with what to use
  instead. A patch release still never changes the public API.
- **An unbalanced scope throws only in a debug build** (#178): a `Begin` left
  open when the build returns, an `End` with nothing to end, and `EndBuild`
  with a `BeginParent` still open. A release build empties the stacks or
  ignores the `End`, and goes on. An `End` of the wrong `Begin` and `EndBuild`
  without its `BeginBuild` still throw in every build.
- The managed renderer draws paths, dashed lines and dashed borders from core's
  path geometry (#164); path pixels change along their edges.
- **Hairlines on both renderers are the one-pixel band** (#164): a stroke a
  device pixel wide or thinner covers its exact share of each pixel, at any
  angle; diagonal hairlines on the managed renderer are no longer lighter.
- `GlFunctions.FromTarget` also loads what the GL renderer draws with, and
  fails on a context without it, naming the function.
- **Breaking: `runtime.Icon` and `runtime.Spinner` return a `Box`** (#179):
  each is a keyless box that draws itself in its `Draw`, so the node tree is
  `UiNode` ← `Box` and `Text` only. The colours that were set on the returned
  node are arguments now: `runtime.Icon(name, size, color)` for
  `runtime.Icon(name, size).Color = color`, and
  `runtime.Spinner(diameter, strokeWidth, color, trackColor)`. `Text` derives
  from `UiNode`. A still frame draws as before. A turning spinner's arc is now
  one cached path turned by a transform, so a turning frame allocates nothing;
  its edge pixels differ slightly from before.
- **Breaking: `Icon.IsKnown` is `Icons.IsKnown`** (#179).
- `DrawContext.DrawIcon` is public (#179): what `runtime.Icon` draws, for a box
  of the app's own.
- **Breaking: `FontStrike` is a struct handle** (`Bibui.Text`, #144): a strike
  unused for 600 frames is freed, and a stale handle makes it again when asked.
  `default(FontStrike)` is no strike. `Bibui.Text` now depends on `Bibui.Stdlib`.
- **Breaking: `GlyphStep.Slot` is removed** (`Bibui.Text`).
- **Breaking: the Wayland window presents through EGL and OpenGL**, always;
  its `wl_shm` buffers are gone. `WaylandWindow.Open` makes an EGL display on
  the compositor's connection, an OpenGL ES 3.0 context and a window
  surface on a `wl_egl_window`, and checks once that EGL is 1.5 with
  `EGL_KHR_platform_wayland` and OpenGL ES, failing there with a message
  that says what is missing. `window.Gl` (a `GlTarget`) is the window's GL
  framebuffer, current on the loop's thread from `Open` on and sized when the
  window's size or scale changes; `EndDraw` swaps, and a failed swap is
  thrown by the next `GetEvents`. The swap interval is 0 and frames are still paced
  on the compositor's frame callbacks, so a hidden window still answers the
  compositor's pings.
- **Breaking: the Wayland window draws only when there is a reason and it is
  ready**: every swap has had its `wl_surface.frame` callback, or a configure
  waits to be acked. `GetEvents(wait: false)` dispatches until then, with no
  time limit, answering pings and gathering input. A hidden window draws
  nothing (it used to draw 10 frames a second), and requests made while hidden
  become one frame when it is shown. `WaylandHostOptions.FrameWait` is
  removed. `BibuiApp` never hands its `Frame` to the Wayland window: a
  configure asks the loop for a frame. Silk's loop is unchanged. `window.Cpu` and `WaylandHostOptions.Buffers` are
  removed: a renderer that draws on the CPU draws into a `GlCpuFramebuffer`
  on `window.Gl` (`new ManagedRenderer(shown.Cpu)`). The window needs
  `libwayland-egl` and `libEGL` at run time, and `WaylandWindow.IsSupported`
  is false without them. It no longer uses Skia anywhere.
- **Breaking: one Wayland app package, `Bibui.App.Wayland`**
  (`-p:App=Wayland`), replaces `Bibui.App.WaylandManaged` and
  `Bibui.App.WaylandSkiaCpu`: the managed rasterizer draws the frame on the
  CPU and the window shows it through EGL as one GL texture. No Wayland
  package uses Skia. It publishes with Native AOT as before.
- **Breaking: `Bibui.App.Wayland` draws with the GL renderer** (#144) on the
  GPU, on an OpenGL ES 3.0 context through EGL. Pixels change. Its test-server
  screenshots are drawn by a managed renderer. `Bibui.App.WaylandGl` is gone:
  build with `-p:App=Wayland`.
- **Breaking: `Bibui.Gl` has its own GL bindings** and no longer depends on
  `Silk.NET.OpenGL`. They are written by hand from Khronos'
  `GL/glcorearb.h`, at a named commit, for only the functions bibui calls,
  one line each, and loaded once through the platform's loader:
  `GlTarget.GetProcAddress` is now the address of a native
  `void* (const char*)` (`eglGetProcAddress` on Wayland, `glfwGetProcAddress`
  on Silk) rather than a `Func<string, nint>`. `GlTextures` takes the loaded
  table (`GlFunctions.FromTarget(target)`) instead of Silk's `GL`, and
  `GlTextures.InternalFormat` returns the GL enum as a `uint`.
  `GlFunctions.ProcAddress` asks the same loader for any other function, as
  `SkiaGlRenderer` does for Skia's `GRGlInterface`. `GlCpuFramebuffer`'s
  memory is one native arena per size instead of a pinned managed array.
  `Bibui.Gl` now depends on `Bibui.Stdlib`.
- **Breaking:** the window reaches the runtime through one struct of hooks,
  **`OSWindow`** (`Bibui.Core.Runtime.Platform`): `GetClipboardText`,
  `SetClipboardText`, `SetCursor` and `Wake`, each a named delegate type. Each
  platform window (`SilkWindow`, `WaylandWindow`, `BrowserWindow`) builds its
  own once, as `window.OS`, and the app hands it over in one line:
  `runtime.OS = window.OS`. The `Bibui.App` packages do this for you. A hook a
  host cannot provide is null: a runtime with no window copies nothing, pastes
  nothing and wakes nothing. A test sets its own hooks
  (`runtime.OS.SetClipboardText = …`). `SetCursor` is bound on every platform
  but not yet called by core.
- **Breaking:** `SilkWindow`, `WaylandWindow` and `BrowserWindow`:
  `GetClipboardText()` returns an empty string, not null, when the clipboard
  holds no text, and `SetClipboardText` takes a `ReadOnlySpan<char>` (a
  string still converts).
- **Breaking:** `BibUiEvent.FromKey(key, ctrl, shift)` takes no clipboard. On
  Ctrl+V it only decides the key is a paste (`TextActionFlags.Paste`, with no
  `PasteData`); the caller that holds the clipboard reads it and calls
  `ev.Paste(text)`, as the runtime does with `OS.GetClipboardText`. A caller
  that passed a clipboard as the fourth argument now does that itself.
- `Bibui.Platform.Wayland` inside, with no change to its public API or to what
  a window does: its parts (input, clipboard, scale and cursor) are fields of
  the window rather than features behind an interface, and it has no
  interfaces left but the generated bindings' type constraint. The memory it
  hands to native code comes from `Bibui.Stdlib`'s arenas instead of an
  allocation per call, and a steady frame allocates no managed memory in the
  platform (a closure per frame and one per buffer release are gone).
  Another client pasting text we copied is served by one worker thread per
  window, which writes to every reader without blocking, rather than by a
  thread per paste; a reader that never reads still stalls only its own
  paste, for up to 5 seconds. The buffers, outputs and offers native code
  names are structs on an arena, so no `GCHandle` is made per object.
- **Breaking:** the Wayland window needs a compositor that offers `wl_seat`
  version 5 or later (`wl_pointer.frame`, from 2016). With an older one,
  `WaylandWindow.Open` throws an exception that says so, rather than reporting
  pointer events one at a time.

- **Breaking: the draw list carries one entry per glyph, and no runs**
  (#144): a `Glyphs` op is a range of `DrawList.GlyphEntries`; `DrawList.Fonts`
  names their `Fonts`. Text under a rotation or a skew is not drawn.
- The draw list's arrays live on arenas, popped each frame (#144).
- The managed renderer draws text from an atlas of glyph nodes (#144), and no
  longer draws colour bitmap glyphs (CBDT emoji).
- **Text is drawn by #144's text policy** (#112): unhinted x at quarter
  pixels, light hinting below a device scale of 2, stem darkening at small
  sizes, linear blending. Text pixels change on the managed renderer; layout
  and measured widths do not. The Skia renderers keep Skia's text.
- **`MarkdownEditor`: Enter goes on with a list or quote.** On a list item it
  begins the next item with the same markers (a number one up, a task box
  empty, in the same quote and indent); on a quoted line, the next with `>`.
  On one with nothing after its markers, it takes them away and ends the list
  or quote. Shift+Enter is a plain line break.

### Deprecated

- **`ManagedRenderer` is obsolete** (`Bibui.Raster.Managed.Backend`, #164);
  use `Bibui.Gl`'s `GlRenderer`.

### Removed

- **Breaking: the node types `Icon`, `Spinner` and `UiComponent`** (#179),
  with `Icon.Name`, `Icon.Size`, `Icon.Color`, `Spinner.Size`,
  `Spinner.Diameter`, `Spinner.StrokeWidth`, `Spinner.Color` and
  `Spinner.TrackColor`. A tree walk that looked for an `Icon` node finds a
  `Box`; an unknown icon name is caught by `Icons.IsKnown` before the call, or
  by the throw a debug build makes.
- **Breaking:** `RunHandle` (`Bibui.Text`).
- **Breaking:** the managed renderer's damage tracking
  (`ManagedRenderer.DamageTracking`, `LastRepaint`, `LastFullRepaintReason`,
  `BIBUI_DAMAGE`): it draws each frame whole.
- **Breaking:** `DrawList.Glyphs` and `DrawList.FaceAt`.
- **Breaking: the `Bibui.Glyphs` package is retired** (`GlyphMasks`,
  `GlyphMask`, `PlacedGlyph`, `MaskGamma`); a glyph's coverage is
  `TextLayer.GlyphRasterInto`.
- **Breaking:** the `coverageMap` parameter of `Canvas.DrawA8`.
- **Breaking: subpixel (LCD) text** (#92): `TextAntialias`,
  `Fonts.UseTextAntialias`, `DrawList.TextAntialias` and
  `Canvas.DrawSubpixel`, with `GlyphFormat.Subpixel`, `GlyphNode.Antialias`,
  `FT.LOAD_TARGET_LCD`, `FT.RENDER_MODE_LCD` and the gallery's `--subpixel`.
  Text is greyscale everywhere: the text policy (light hinting, stem
  darkening, linear light) keeps thin stems solid, which is what subpixel
  text was added for. Greyscale pixels are unchanged.
- **Breaking:** `runtime.WakeUp`. The window's `Wake` is `runtime.OS.Wake`,
  which `runtime.RequestFrame()` calls; app code keeps calling
  `RequestFrame`, never `Wake`.
- **Breaking:** `runtime.WindowClipboard`, and `runtime.ClipboardGet` and
  `ClipboardSet`, which overrode it a second time. Hand the runtime the
  window's `OSWindow` (`runtime.OS = window.OS`); copy from app code with
  `runtime.OS.SetClipboardText?.Invoke(text)`, and replace a clipboard hook in
  a test with `runtime.OS.GetClipboardText = …` or
  `runtime.OS.SetClipboardText = …`.
  Removed without a deprecated release first.

### Fixed

- `TextField`, `StyledTextField`: Ctrl+X put the text after the cut on the
  clipboard, not the text it cut. The selection is now copied before it is
  deleted.
- **A floating share is a share of its parent's final size.** A floating
  child (`.At(x, y)`) sized `Size.Fill` or `Size.Pct` took its share of the
  parent before the constraints shrank the parent, and kept it: in a 600 px
  column of `[content: Size.Fill][status bar: Size.Px(28f)]`, the content is
  572 px tall but an overlay floating over it with `Size.Fill` stayed 600 px
  and ran over the status bar. The share is now taken again of the parent's
  size once its own parent has constrained it, along the layout axis and
  across it. Children in the flow are unchanged.

## [1.2.0] - 2026-11-11

Text in more than one style, and Markdown edited in place. The text layer
measures and breaks a text in runs of their own style, and
`StyledTextField` is a multi-line field over it, with ranges in a colour or a
weight; `MarkdownEditor` renders a document and shows the block being edited
as its source. Inter's italics are embedded, and emphasis is set in them.
Subpixel text can be asked for on an RGB panel, and glyph masks moved out of
the text layer into a package of their own (`Bibui.Glyphs`). This release
changes and removes public API; each change below says what to use instead.

### Added

- **Subpixel text:** `fonts.UseTextAntialias(TextAntialias.Subpixel)` draws
  text with one coverage per colour stripe of an RGB-striped panel, which
  keeps thin stems solid on a ~110–140 dpi screen; `Grayscale` stays the
  default, and right for any other display. It is the text layer's, and every
  renderer reads it from the frame's draw list (`DrawList.TextAntialias`).
  Layout is unchanged, and grayscale pixels too. Skia draws it with subpixel
  edging on surfaces made with an RGB geometry; the managed rasterizer from
  subpixel masks (`GlyphMasks.PlacedFromGlyphs(..., TextAntialias.Subpixel)`)
  blended per channel (`Canvas.DrawSubpixel`). Over pixels that are not opaque, both draw it
  grayscale. It costs about twice as much to draw on the CPU renderers. The
  gallery takes `--subpixel`.
- **`Bibui.Glyphs`**, a package of its own: glyphs as coverage masks, for a
  rasterizer that draws text itself. `GlyphMasks.PlacedFromGlyphs` renders
  glyphs with FreeType on first use, keeps them in the caller's cache (a
  dictionary by strike, then by glyph and quarter-pixel phase), and places a
  run's glyphs in device pixels by Skia's rule; `MaskGamma` is the table to blend them with. The managed
  rasterizer draws its text with it, from a cache of its own.
- `Font.FtFace`, `FontStrike.Activate()` and the FreeType binding (`FT`,
  `Bibui.Text.FreeType.Native`) are public: what a rasterizer loads a strike's
  glyphs through.

- Page Up and Page Down, without Ctrl or Alt, in a multi-line field: a page
  of lines, the lines in sight less one, at the caret's column, the view
  moving with it; Shift selects. `TextActionFlags.PageScan` marks the move as
  a page.
- **A text in more than one style, in the text layer:** `StyleRun` (a style
  from a start on), and `TextLayer.LinesFromText`, `LineFromText` and
  `WidthFromChars` over runs, beside the ones over one style. A word is
  measured in the runs it lies in, a space in its run, and a cluster whole,
  in the run it starts in; styled lines are kept with the others. Text in one
  style is measured as before.

- **`runtime.StyledTextField`:** a multi-line field with `TextStyleRange`s,
  ranges of its text in a colour or a `FontWeight` of their own, for syntax
  in an editor, sorted and not overlapping. Lines, the caret and the pointer
  follow each range's face; the field's edits shift the caller's ranges in
  place. `StyledTextState` is what it keeps between frames, the caller's.

- **Markdown source spans:** `MarkdownBlock.SourceStart` and `SourceEnd`, the
  lines of the source each block came from, markers included.

- **Italics:** `FontWeight.Italic` and `FontWeight.BoldItalic`, beside
  `Regular` and `Bold`, set a text in its family's italic:
  `runtime.Text(text, weight: FontWeight.Italic)`, or
  `runtime.BeginFontFace(weight: FontWeight.BoldItalic)`. Inter Italic and
  Inter SemiBold Italic are embedded beside the upright faces, opened the
  first time italic text is asked for. `FontRegistry.Register(family, files…)`
  and `RegisterFromEmbeddedResource(family, assembly, names…)` register a
  family's files in one call, each at the weight and slant it says it is (its
  OS/2 table); `IsRegistered(family)` says whether any is. A family with no
  italic is set upright in its own face. `Bibui.Text`, and so a Native AOT app
  or a browser download, grows by about 840 KB.

- **`MarkdownEditor`:** a Markdown document rendered, with the block being
  edited shown as its source in a `StyledTextField` in its place, its markers
  dimmed, code in the accent colour, strong and emphasis in their faces. A
  press edits a block; edits, joins and ticked tasks go into the caller's
  `BibuiStr`. The caller keeps a `MarkdownEditState`, and setting it opens a
  block.

- `MarkdownHighlight.RangesFromSource(text, ref ranges)`: a Markdown source's
  syntax as `StyledTextField` ranges, the editor's colouring for any field.

### Changed

- `RowScrollList`, `ScrollList`: a list not laid out yet is built as tall as
  the window, no longer a fixed 4096 px. It decides only how many rows are
  built, never where the list may scroll to.
- `ScrollList` takes, for a row measured by building it, a lower bound of its
  height until it is known (one line of its text, say), where its docs said
  the exact height. A lower bound never stops the list short of the view's
  bottom; a guess above the row's height does, and leaves a gap under the last
  row while the list scrolls.
- **Breaking:** rendering glyphs into masks is no longer the text layer's.
  `FontStrike.GetMask`, `PlaceGlyph` and `Place` are gone, and `GlyphMask`,
  `PlacedGlyph` and `MaskGamma` moved from `Bibui.Text.FreeType` to
  `Bibui.Glyphs`: use `GlyphMasks.PlacedFromGlyphs(cache, strike, ...)` with
  a cache of your own. `TextColor` is gone; `MaskGamma.Table(r, g, b)`
  takes the colour. Pixels are unchanged.

- Page Up and Page Down without Ctrl or Alt are `Navigate` events with
  `TextActionFlags.PageScan`, as Up and Down are `Navigate`; they were
  `Press`. A handler that filters on `Kind == Press` no longer sees them,
  focused field or not; filter on `IsKeyDown`, as the docs ask. A focused
  multi-line field takes them; a single-line field leaves them to the app.

- A text field without focus, single-line or multi-line, keeps its selection
  in sight in a dimmer blue (half the alpha), with no caret; it hid it. A field
  that keeps a selection after losing focus, to another field or on Enter or
  Escape, now shows it.

- The Markdown viewer sets emphasis in italic, and strong emphasis inside it
  in the semibold italic; both were in the upright face. Italic is narrower
  than upright, so a paragraph with emphasis can break into lines
  differently.

- A family registered with `FontRegistry` is set in its file nearest the
  weight asked for, the heavier on a tie; a weight it has no file for was set
  in Inter. A family whose only file is a 400 is now set in it where the theme
  asks for 600, not in Inter SemiBold.

- **Breaking:** `Bibui.Testing` is `Nodes`: `Nodes.FindById(root, id)` finds a
  node under a root you hand it, and `Nodes.Centre(node)` is where a person
  would click it. `BibuiPage` is gone: a test runs the app's loop itself —
  `BeginBuild` with the window events a mouse and keyboard would send, the
  build, `EndBuild` — and reads the tree the app built into. The package no
  longer depends on `Bibui.Raster.Skia`.
- **Breaking:** `BibuiRuntime.FindById` and `DispatchClick` are gone. Find a
  node with `Nodes.FindById` under the app's own root; click it with a press
  and a release at its centre, as a window would send them.
- **Breaking:** `BIBUI_PROFILE` prints nothing: time the build, the renderer's
  `Draw` and the window's `EndDraw` in the app's own loop.
- `test.tree` has the runtime's root at the top, a box the window's size with
  no id, also when the app built one node.
- `runtime.FontOf(text)`: the font a text is set in, in the frame's theme,
  so measuring its content in it is the width layout gave it.
- The gallery's layout check measures a text in its own weight: a bold label
  was measured as regular, and could be cut without being reported.

### Removed

- **Breaking:** a font file's weight given by hand: `FontRegistry.Register(family,
  weight, bytes)`, `RegisterFromEmbeddedResource(family, weight, assembly,
  resourceName)` and `IsRegistered(family, weight)`; and `TextEngine.Register`,
  `Resolve` and `Strike(family, weight, sizePx)`, which nothing in bibui used.
  Register a family's files with `Register(family, files…)` or
  `RegisterFromEmbeddedResource(family, assembly, names…)`; each file's weight
  and slant are read from the file. `IsRegistered(family)` takes the family
  alone. A TrueType collection (`.ttc`) or a WOFF/WOFF2 file, which only the
  numbered `Register` took, can no longer be registered. Removed without a
  deprecated release first.

- **Breaking: the test server is gone; `TestPort` replaces it.** `BibuiTestServer`,
  `BIBUI_TEST_SERVER` and `BIBUI_TEST_SERVER_OUT`, `WorkflowClient`,
  `BibuiAppOptions.TestServer` and `TestServerPort`, and `BibuiApp.TestServer`.
  A `BibuiApp` opens no port: an app that wants one references `Bibui.Automation`
  and opens a `TestPort`. The samples open one with `BIBUI_TEST_PORT=1`, and the
  gallery's page walk is `samples/component-gallery/test_all_pages.sh`.
- **Breaking: the test server no longer records video.** `start_recording` and
  `stop_recording` are gone from `BibuiTestServer`, and `StartRecording` and
  `StopRecording` from `WorkflowClient`. Encoding video is not the test
  server's job: an app that wants a recording takes screenshots, or captures
  its window with a tool of its own.

### Fixed

- `RowScrollList`, `ScrollList`: a list built again, not laid out yet (shown
  again after being hidden, as a page gone back to), keeps the scroll point
  it is given. Its first frame clamped the point to a height it had not
  measured, so a list scrolled near its end lost its place.
- `EllipsisTextField` cuts a line too wide for its box after the last whole
  word that fits beside the "…", or the last whole letter when not even the
  first word does, and puts the "…" right after it. It clipped the line at the
  box's edge, through a letter, with the "…" at the far end.
- `ScrollList`: the wheel up at the top, or past it, no longer moves what is
  shown down. The first row jumped down by each notch and eased back, a
  flicker for as long as the wheel turned.

## [1.1.0] - 2026-11-06

The window separated from the runtime, text on a layer of its own, and focus
kept by the runtime. A window opens, frames and presents without knowing the
runtime, and the app's loop is `while (app.WaitForFrame()) Frame();`. Text is
walked into runs once and wrapped from them, emoji included, in a package of
its own (`Bibui.Text`). A text field takes focus on a press and gives it up on
Enter or Escape, with no focus state in the app. Lists of rows build only
those in sight (`RowScrollList`, `ScrollList`). This release changes and
removes public API; each change below says what to use instead.

### Added

- **RowScrollList** (`runtime.BeginRowScrollList`, `EndRowScrollList`): the
  list of rows of one pitch, building only those in sight, by rows or by
  pixels (`ScrollBy`). It eases.
- **ScrollList** (`runtime.BeginScrollList(id, ref scroll, count)`, a loop of
  `ScrollRows.Next`, `EndScrollList`): rows of their own heights, by pixels.
  It holds no heights; the loop hands each in as the list reaches the row, so
  the wheel moves exactly through rows of any height. It eases.
- `runtime.Scrollbar(id, ref scroll, count, first, last)`, a bar for either.

- **`WindowFrame`** (`Bibui.Core.Runtime.Platform`): what a window is as a
  frame starts, its framebuffer size in physical pixels, its scale and its
  display's refresh rate. `runtime.BeginBuild(window, events)` lays the frame
  out on it; every window has `window.Frame`, and a headless caller makes its
  own. `runtime.Window` is the last frame's. `WindowFrame.PhysicalSize` and
  `LogicalSize` are the rounding rule `SurfaceOptions` had.
- `runtime.SleepUntilNextFrame()`: the runtime paces the loop, to one frame at
  the window's refresh rate since the last frame started.
- **`SilkGl`** (`Bibui.Platform.Silk`): the Silk window's OpenGL route.
  `SilkGl.Options` opens the window with a GL 3.3 core context,
  `SilkGl.Target(window)` is the `GlTarget` a renderer draws into, and
  `SilkGl.BeginDraw`/`EndDraw` bracket the drawing.
- `window.GetEvents(wait)` on the Silk and Wayland windows: wait until
  something happens, or take what is queued. `window.RefreshRate` on every
  window, read each frame: a screen switched to another rate, or a window moved
  to another screen, has it on the next frame. The browser measures it from
  `requestAnimationFrame`.
- `BibuiApp.WaitForFrame()`, `Present()` and `Frame`: the app owns the loop
  (`while (app.WaitForFrame()) Frame();`), and `app.Frame` is the frame the
  window calls where the loop cannot run, during a resize.
- `BibuiAppOptions.MinWidth` and `MinHeight`: the smallest size a Wayland
  compositor may give the window of a `Bibui.App.Wayland*` package.
- `BibuiPage.Window` and `BibuiPage.DefaultWindow`: a page builds every frame
  on a window, 800 × 600 at 1× and 60 Hz unless given, so a run is
  deterministic.
- **`Bibui.Text`**, a package of its own: bibui's text layer (fonts and faces
  on FreeType and HarfBuzz, measuring, a text's runs, line breaking, the
  built-in Inter), which `Bibui.Core` depends on and lays text out with. It
  knows nothing of nodes, themes or platforms.

- `TextLayer.ScanCluster`, `ScanWord` and `ScanLine` (`Bibui.Text`): from an
  index, across the cluster, word or line next to it in the direction of a
  sign, as the text is drawn (`ScanCluster` also gives the cluster's width).
  Each is for a scan done once, a key press or a click.
- `TextLayer.WidthFromChars` (`Bibui.Text`): how wide a text is in a style, the
  width layout gives it, without laying it out.
- `TextLayer.LinesFromText` (`Bibui.Text`): a text's lines at a width, kept
  and found again by the text and its settings, as a span of `TextLine`s.
  `TextLayer.LineFromText` breaks one line, from a line's start, unkept.
- **Focus** is the runtime's: one box at a time, by id. A box claiming
  `InteractionKinds.Keyboard` takes it with a left press, from the next frame,
  and keeps it while it is built and no press lands elsewhere.
  `Interaction.Focused` and `FocusGained` report it; `Submitted` and
  `Cancelled` report an edit a component ended (a text field on Enter and
  Escape). `runtime.Focus(id)` gives it from code (`""` to none), and
  `runtime.IsFocused(id)` reads it before a box is built.

### Changed

- **Breaking:** `TextField`, `MultilineTextField` and `EllipsisTextField` take
  no `focused` argument. A field that takes events claims the keyboard and has
  focus as the runtime gives it. Escape ends its edit, as `Cancelled`, and so
  does Enter on a single line, as `Submitted`, which the field eats; it was
  left to the caller. An app drops the focus it kept for a field, and passes
  `runtime.IsFocused(id)` to `InputStyle` for the outline.
- A tooltip with an anchor sits with its left edge at the anchor's middle,
  above it, or below it when there is no room above in the window. It was
  centred above it, which needed its text measured before layout.
- `DrawContext.DrawText` draws a text as layout draws a `Text`, from the runs
  `TextLayer` walks it into: an emoji in the emoji face.
- **Breaking:** `TextLine` is a value, `TextLine(Start, End, Next)`: `Next` is
  where the line after it starts, and the last line is the one that ends at
  the text's end. It was a class linked to the lines before and after it.
  An empty text is one empty line, and spaces with no text after them on
  their line are that line's. Emoji are measured in the emoji face, and
  `TextWrap.Characters` breaks between clusters rather than code points.
- **Breaking:** `TextOp.FromStateAndEvent(fonts, font, str, state, ev, buf)`
  takes the fonts and the font the text is set in: a move by a character or a
  word crosses the clusters the text is drawn as (👍🏽, 🇩🇰, 1️⃣, a letter and its
  accent). Pass `runtime.Fonts` and `runtime.FontInScope()`.
- Markdown measures its words, list numbers and underlines by the widths they
  are drawn at, so an emoji is measured in the emoji face, and a word too wide
  for its line is cut by them: a run of emoji fills the line.
- **Breaking:** the text types are in namespace `Bibui.Text` (package
  `Bibui.Text`): `Fonts`, `Font`, `FontFace`, `FontRegistry`, `TextLine`,
  `TextWrap`, `TextMetrics`; and `Bibui.Core.FreeType` is `Bibui.Text.FreeType`.
  Code that names one adds `using Bibui.Text;`. `runtime.Text(...)`, the
  components and `runtime.Fonts` are where they were.

- The gallery's ScrollList page shows both lists; the showcase's target queue
  is a RowScrollList.
- Text finds its face by the theme's slot and its size by the face's id, so
  measuring and drawing a line no longer hash a family's name: a frame of 256
  lines records about a third faster.
- Text is walked from per-character tables each frame instead of looked up in
  caches keyed by a hash of its chars, and a text layout walked is drawn from
  that walk: a frame of 256 lines records about a third faster again, and a
  line that changes costs no more than one that doesn't.
- The Skia renderers keep each glyph run's text blob across frames instead of
  building a new one per run per frame, so Skia reuses its own work for text
  it has drawn before: on the GPU a frame of 256 lines draws in about half the
  time, and a frame allocates about 20 KB less.
- **Breaking:** `Font` holds the `Face` it is set in instead of `Family` and
  `Weight`, and has no public constructor. Get one from
  `runtime.FontInScope()`: a font is always one the theme provides.
- **Breaking:** `DrawContext.FontMetrics` takes a `Font` instead of a size,
  family and weight.

- **Breaking:** the windows no longer know the runtime. `SilkWindow.Open`,
  `WaylandWindow.Open` and `BrowserWindow.OpenAsync` take no runtime, and the
  app wires the window to it: `runtime.WakeUp = window.Wake`, and the
  clipboard to `window.GetClipboardText`/`SetClipboardText`. Each frame the
  loop hands the runtime `window.Frame` and the window's events. A loop that
  called `SilkWindow.BeginFrame(window, runtime)` and `EndFrame` now waits with
  `window.GetEvents(wait)` and paces with `runtime.SleepUntilNextFrame()`;
  docs/app-packages.md ("Writing the loop yourself") shows the loop.
- **Breaking:** `SilkWindow` opens with no graphics API (`SilkWindow.DefaultOptions`):
  open it with `SilkGl.Options(...)` for OpenGL. `window.Gl` is
  `SilkGl.Target(window)`, and `SilkWindow.BeginDraw`/`EndDraw` are
  `SilkGl.BeginDraw(window, gl)`/`EndDraw(window)`. Input is wired as the
  window opens.
- **Breaking:** `runtime.Dt` is one frame at the window's refresh rate,
  `1 / runtime.TargetHz`, never measured, and is read-only, as is `TargetHz`:
  both come from the `WindowFrame`. A dropped frame steps animations by one
  frame all the same.
- **Breaking:** `WaylandWindow.GetEvents(wait: false)` waits for the
  compositor's frame callback, which paces the loop (`window.PacesFrames`); a
  configure, a new size or scale calls `window.OnRefresh`.
- **Breaking:** `BrowserWindow.Run(window, frameOwed, frame)` takes whether a
  frame is owed instead of the runtime, and the frame takes its owed frame
  (`runtime.ConsumeFrame()`).
- **Breaking:** `BibuiApp`'s loop is `while (app.WaitForFrame()) Frame();`, the
  frame building on `app.Window.Frame` and ending with `app.Present()`, where it
  was `BeginFrame`/`EndFrame`.
- **Breaking:** `BibuiPage.Launch` and `From` take a `WindowFrame` where they
  took `SurfaceOptions`.

### Removed

- **Breaking:** what only the old text path used, in `Bibui.Text.FreeType`:
  `ShapeOptions`, `ShapingMode` and `FontFeature` (`FontStrike.Shape` shapes
  with HarfBuzz and the font's default features); `PixelTarget`, `PixelClip`,
  `PixelOrder` and `MaskBlend`; `TextEngine.Strikes`, `ClearMasks` and
  `Metrics`; `FontStrike.CachedMaskCount`, `ClearMasks` and
  `Place(GlyphRun, …)`; `GlyphRun.Clusters`, `Width` and `GetPositions`; and
  `TextColor.FromArgb` and `FromRgb`. And `TextOp.MaxLookBehind`.
- **Breaking:** `Fonts.Wrap`. Use `TextLayer.LinesFromText`.
- **Breaking:** `Fonts.Measure` and `Fonts.OffsetAt`, `FontStrike.Measure`, and
  `TextEngine.Measure`, `DrawText`, `DrawRun` and `DrawGlyphs`: text measured
  or drawn off the path layout uses. Measure with `TextLayer.WidthFromChars`,
  find an offset with `TextLayer.ScanCluster`, and draw with
  `DrawContext.DrawText`.
- **Breaking:** `TextOp.WordScan` and `TextOp.ScanTextElement`. Use
  `TextLayer.ScanWord` and `ScanCluster`.
- **Breaking:** the pitch overloads `BeginScrollList(id, ref scroll, pitch,
  count)`, `EndScrollList(ref scroll)` and `Scrollbar(id, scroll, count,
  viewRows)`, `ScrollPt.First`, `Last`, `ViewRows` and `Target(idx, px,
  pitch)`. Use RowScrollList, the same list. `ScrollPt.Off` is now pixels.
  Removed without a deprecated release first, so the next release is a major
  one.
- **Breaking:** `Fonts.Face(family, weight)`, and `DrawContext.LineBox` and
  `BlockHeight`, which took a family's name. Use `Fonts.LineHeight(font)` with
  a font from `runtime.FontInScope()`.
- **Breaking:** `SurfaceOptions`, `runtime.Surface`, `runtime.ResizeSurface`
  and `runtime.BeginBuild(events)`: a frame is built on a `WindowFrame`
  (`runtime.BeginBuild(window, events)`). The rounding rule is
  `WindowFrame.PhysicalSize`/`LogicalSize`.
- **Breaking:** `SilkWindow.BeginFrame`, `EndFrame`, `BeginDraw`, `EndDraw`
  and `Gl`, `WaylandWindow.BeginFrame` and `EndFrame`, and `BibuiApp.BeginFrame`
  and `EndFrame`. The loop is the app's (above).
- `BIBUI_ALWAYS_RENDER`, which made the Silk and Wayland windows draw every
  frame.


## [1.0.0] - 2026-10-21

The first stable release, and the start of the full semantic-versioning
promise (docs/versioning.md). The core package is `Bibui.Core`; `Bibui` is
all of bibui in one reference; layout is said with a few fast paths over the
primitives, with a Begin and End for every scope; and bibui runs in the
browser.

### Added

- **`Bibui`: all of bibui in one reference.** The package `Bibui` is now a
  package of dependencies only: `Bibui.App.SilkSkiaGl` (so `BibuiApp` opens a
  Silk window drawn by Skia on the GPU), `Bibui.Core`, both windows
  (`Bibui.Platform.Silk`, `Bibui.Platform.Wayland`), the browser host, both
  renderers (`Bibui.Raster.Skia`, `Bibui.Raster.Managed.Backend`), `Bibui.Gl`
  and `Bibui.Testing`, each at exactly its own version. An app that wants the
  fewest dependencies, or another window or renderer, references the one
  `Bibui.App` package it runs on instead; an app that referenced `Bibui` for the
  core alone references `Bibui.Core`.
- **bibui in the browser: `Bibui.Platform.Browser`.** `BrowserWindow` is a
  window on a `<canvas>` in a .NET WebAssembly app
  (`Microsoft.NET.Sdk.WebAssembly`, no Blazor), with `window.Events` and a
  `Cpu` target that `ManagedRenderer` (or `SkiaCpuRenderer`) draws into.
  `BrowserWindow.OpenAsync(runtime, "canvas-id")` opens one, by element id or
  on a canvas element; a page may not block, so `BrowserWindow.Run(window,
  runtime, frame)` hands the frame's body to the browser, which calls it on
  `requestAnimationFrame` when the window has input, owes frames or was
  resized, and its canvas is in view. Several windows share one loop. Frames
  are drawn at the canvas's size in device pixels, with devicePixelRatio as
  the scale. Pointer, wheel, keys (by physical key, with the typed
  character), copy and paste, and the cursor. The package carries FreeType
  and HarfBuzz built for the browser and links them into the app; it needs
  the `wasm-tools` workload. Dead keys, IME and on-screen keyboards do not
  type yet. See [bibui in the browser](docs/browser.md) and
  `samples/counter-browser`.
- **Key repeat for every key.** The Wayland, Silk and browser windows report a held
  key's down again with `BibUiEvent.Repeat` set (`WindowEvent.KeyRepeat` for
  hosts and tests), not only its text, so arrows, Backspace and Page Down
  repeat in an app's own handling too.

### Changed

- **Layout is said with a few fast paths over the primitives (breaking).**
  `Arrange` and the sized rows and columns (`RowFit`, `RowFillX`, `ColumnFill`,
  `ColumnPx`, …), `Spring` and `Centred` are gone. In their place:
  - `Row()` and `Column()` are as large as their children on any axis no size
    is pushed for, and `.Sized(x, y)` sets the axes it is given:
    `Row().Sized(Size.Fill, runtime.Em(2.5f))` is a toolbar.
  - `Size.Fit`, `Size.Fill`, `Size.Pct`, `Size.Px` and `Size.Text` name the
    sizes, and `runtime.Em(n)` is `n` times the font size in scope.
  - `Gap(px)` and `Spacer(size)` space along the parent's axis;
    `Spacer(Size.Fill)` is a spring.
  - `BeginCenter` centres along the parent's axis, `BeginCenterAcross` across
    it (handing back the cell it makes), `BeginCenterX`/`BeginCenterY` choose
    between them by the parent's axis, and `BeginCenterXY` centres both ways.
  - Every scope has a `Begin`/`End` pair (`BeginParent(box)`/`EndParent(box)`,
    `BeginAxis`, `BeginSizeX`, `BeginFontSize`, `BeginFontFace`, the centres),
    and the scope form, named without `Begin` (`Parent(box)`, `Center()`,
    `FontFace(...)`, …), is the `Begin` handing back a scope whose `Dispose`
    is the `End`. `PushParent`, `PushFontSize` and the other `Push…` names
    are gone.
  - `.At(x, y)` floats a node; `Styled`, `Padded` and `Clipped` are the
    node's fields, set as such.
  - `Text` and `TextFromId` take a `weight`, as they take a `family`: one bold
    text is `Text(title, weight: FontWeight.Bold)`, with no face begun.
- **`DrawFlags.Unclipped`.** A box's `Draw` callback is clipped to the box;
  with this flag on its style, its ink may reach past it (a glow, a highlight
  around a word), cut only by a box that claims `Clip`. Layout and
  hit-testing still take the box's rect.
- **Only the frame's ground is in the theme's background.** A tooltip's text
  and the active tab are drawn in `Surface`, not `Background`, so a theme
  whose background is transparent (`#00000000`) gives a transparent frame for
  a host to compose over its own content, and both still show. With bibui's
  own themes, where the two are the same colour, nothing changes.
- **The core package is `Bibui.Core` (breaking).** The package `Bibui` is
  now `Bibui.Core`, built from `bibui-core/` into the assembly
  `Bibui.Core`, and its namespaces moved under it: `Bibui` is
  `Bibui.Core`, and `Bibui.Runtime`, `Bibui.Draw`, `Bibui.Theming`,
  `Bibui.FreeType`, `Bibui.Imaging` and `Bibui.TextEdit` are
  `Bibui.Core.Runtime`, `Bibui.Core.Draw` and so on. Replace a
  `PackageReference` to `Bibui` with `Bibui.Core`, and `using Bibui…;`
  with `using Bibui.Core…;`. The embedded fonts and themes are named
  `Bibui.Core.Assets.*`. The other packages keep their names.

### Fixed

- **FreeType on 32-bit processes.** The FreeType struct offsets bibui reads
  were laid out for 64-bit (LP64) only, so on a 32-bit process, wasm32 among
  them, glyph metrics and the face's glyph count were read from the wrong
  fields. They are now chosen by pointer size. Nothing changes on 64-bit.

## [0.10.1] - 2026-10-19

Frame pacing: windows draw at the display's refresh rate, and animation
keeps its length in real time.

### Changed

- **Windows set `TargetHz` to the display's refresh rate.** The Wayland
  window takes it from the current mode of the outputs its surface is on;
  the Silk window from the monitor GLFW reports, when it opens and when it
  moves, and paces its loop to it. It was always 60.
- **The window measures `Dt` (breaking only if you relied on
  `Dt == 1 / TargetHz`).** `Dt` is now a property the window sets in its
  `BeginFrame`, before the build: the time since the last frame started. A
  frame that follows a wait for input is one frame at `TargetHz`, so a
  window woken after a long idle does not jump. Without a window (headless,
  tests) it stays 1/60 unless set, so runs are deterministic. Setting
  `TargetHz` no longer changes the animation step; set `Dt` instead.

### Fixed

- **A hidden Silk window no longer hangs.** `VSync = false` never reached
  the GL context, so on Wayland `SwapBuffers` waited for frame callbacks a
  hidden window never gets, and Hyprland showed its not-responding dialog.
  The window now sets the swap interval to 0.
- **Animations in the Wayland packages ran twice as fast on a 120 Hz
  display**, because the window drew 120 frames a second while `Dt` was
  1/60.

## [0.10.0] - 2026-10-19

bibui 0.10: the app owns its loop and its renderer. A frame is built, laid
out and recorded into a `DrawList`, and the renderer the app chose draws it;
the `Bibui.App` packages put a window and a renderer behind two calls. Most
entries below break code written for 0.9: each says what to use instead,
and `samples/counter` is the whole of a loop.

### Changed

- **The app owns its loop (breaking).** A frame is
  `runtime.BeginBuild()`, the app's build, `runtime.EndBuild()`, then the
  app's renderer drawing `runtime.DrawList`, all inside a loop the app writes
  between the window's `BeginFrame` and `EndFrame`. `samples/counter` is the
  whole of it:
  ```csharp
  using var window = SilkWindow.Open(runtime, new("App", 800, 600));
  using var skia = new SkiaGlRenderer(window.Gl);
  while (SilkWindow.BeginFrame(window, runtime))
  {
      runtime.BeginBuild(window.Events); Build(); runtime.EndBuild();
      SilkWindow.BeginDraw(window);
      skia.Draw(runtime.DrawList);
      SilkWindow.EndDraw(window);
      SilkWindow.EndFrame(window, runtime);
  }
  ```
  - `BibuiWindow` (`Create`, `WithSilk`, `WithWayland`, `WithHost`, `Run`),
    `IPlatformHost`, `ISkiaGpuPlatformHost`, `SilkPlatformHost` and
    `WaylandPlatformHost` are gone. A window is `SilkWindow` (Bibui.Platform.Silk)
    or `WaylandWindow` (Bibui.Platform.Wayland): `Open`, then `BeginFrame`
    (waits for a frame to be wanted, with what the keyboard and mouse did in
    `window.Events`) and `EndFrame` (presents). The loop hands the events to
    `runtime.BeginBuild`.
  - Renderers are bound to a window's target when they are made:
    `new SkiaGlRenderer(window.Gl)` draws onto its GL framebuffer, and
    `new SkiaCpuRenderer(window.Cpu)` or `new ManagedRenderer(window.Cpu)` into
    its CPU pixels, which the window presents. `SkiaGlRenderer.ForGl` gives null
    where GL is unusable, so an app can fall back to the CPU target; nothing
    falls back for it. Bibui.Platform.Silk no longer references SkiaSharp.
  - `runtime.Mount`, `MountStateful` and `SetState<T>` are gone. The runtime
    owns the frame's root: what is built with nothing pushed lands under it,
    sized to `runtime.Surface`. State is the app's own fields; a handler
    writes one and the next frame builds from it.
  - `SilkWindow.OnRefresh` is called while a window is being resized (where
    GLFW blocks the loop); set it to draw a frame.
  - `WindowFrameProfile` and `BIBUI_PROFILE_FRAMES` are gone: time the blocks
    of the loop that interest you.
  - `BibuiTestServer` builds no frames of its own: its commands wait for the
    app's loop to run them (`runtime.FrameCount`).
  - `BibuiPage.Launch` takes a build, and `BibuiPage.From(runtime, build)` the
    function that builds a frame's tree; `page.Frame()` runs one.

- **One thread owns frames and input: the app's loop (breaking).**
  - A frame's input goes in with the frame: `runtime.BeginBuild(window.Events)`
    turns what the keyboard and mouse did into the frame's events, and empties
    the list. `BeginFrame` no longer applies input, and `WindowInput` is gone.
  - Every `WindowEvent` carries the modifiers held when it happened, stamped by
    the platform from the OS's state at that moment; the runtime keeps no
    record of them. `SilkWindow.HeldModifiers` is gone.
  - `runtime.UnconsumedEvents` gives the events themselves:
    `foreach (var ev in runtime.UnconsumedEvents) if (...) ev.Eat();`.
    `BibUiEventHandle` is gone; `Eat`, `Consumed` and `Next` are on
    `BibUiEvent`. Events come from a pool the end of each frame empties, so
    input allocates nothing per frame; an event lives until `EndBuild`.
  - The app steps its `BibuiTestServer` from its loop:
    `runtime.BeginBuild(server?.Step(window.Events) ?? window.Events)`.
    `Step` runs the command in hand a frame at a time and, while one runs,
    gives the frame's keyboard and mouse events in place of the window's. A click is
    a move, a press and a release, each in a frame of its own; `press` with
    `ctrl` presses Ctrl around the key. Commands, screenshots and recordings
    all run on the loop's thread.
  - `runtime.FrameLock` and the runtime's internal locks are gone. The runtime
    is the loop's: only `RequestFrame` (and `WakeUp`), `FramesRequested` and
    `FrameCount` are safe from other threads.
  - `runtime.DispatchFill` is gone (`BibuiPage.Fill` does the same);
    `runtime.DispatchClick` says whether it clicked anything.

- **Renderers draw the `DrawList`; the runtime holds no backend (breaking).**
  `runtime.EndBuild()` builds, lays out and records a frame into
  `runtime.DrawList`, and the loop owner draws it with the renderer it chose:
  `SkiaGlRenderer` or `SkiaCpuRenderer` (Bibui.Raster.Skia) on the GPU, onto an `SKSurface` or into CPU memory,
  or `ManagedRenderer` (Bibui.Raster.Managed.Backend) into CPU memory.
  `RasterPixels` describes memory the caller owns, and `DrawToPixels` is a
  renderer's `Draw` handed to code that only has pixels to fill.
  - `IRasterBackend`, `IRasterCanvas`, `IRasterSurface`, `RasterPath`,
    `SkiaRasterBackend` and `ManagedRasterBackend` are gone, and with them
    `WithSkia()`, `WithManagedRasterizer()`, `WithRaster(backend)`,
    `runtime.Raster` and `DrawContext.Backend`. `BibuiRuntime.Create()` is all
    a runtime needs.
  - `runtime.Render()`, `runtime.RenderTo()`, `BibuiRenderer.Render`,
    `BibuiRenderer.RenderTo`, `RenderOutput`, `LastOutput` and `CapturePixels`
    are gone. A PNG is a frame drawn into a CPU buffer and encoded with
    `Bibui.Imaging.Png`: `FramePixels.Png(runtime, draw)` does both, and
    `FramePixels.Bgra` gives the pixels. `BibuiRenderer` is gone: the runtime
    lays out and records its frames itself.
  - The draw layer is `Bibui.Draw` (`DrawList`, `VectorPath`, textures, paint
    values). `Bibui.Renderer` is gone: `AnimKey`, `ResourceCache` and
    `FontRegistry` are in `Bibui`.
  - Textures are made on the renderer: `skia.CreateTexture(...)` or
    `managed.CreateTexture(...)`, as before on the backends.
  - `BibuiTestServer.StartIfEnabled(runtime, port, draw)` draws its screenshots
    and recordings with the function it is given.
  - The managed renderer's damage tracking compares one frame's `DrawList` with
    the last before anything is drawn, and redraws only the changed rects from
    the list, instead of recording canvas calls; pixels are unchanged.
  - `Bibui.Testing`'s `BibuiPage` draws `Screenshot()` with Skia on the CPU, or
    with the function `BibuiPage.From(runtime, draw)` is given. `IBibuiPage`
    is gone.

- **A frame is recorded into a `DrawList`, then drawn (breaking).** After
  layout, the painter and every custom draw record their draws, in tree
  order, into the runtime's `DrawList` (`runtime.DrawList`), and the
  renderer then executes it onto the surface: build → layout → draw ops →
  render. Pixels are unchanged.
  - A `DrawOp` is a fixed-size value with no references; points, glyphs, path
    verbs and gradient colours live in the list's payload, and kept paths and
    faces are named by index. The list is reused from frame to frame.
  - `DrawContext` records instead of drawing, and is primitives only, in
    physical px: `DrawRect(rect, radius)` (a plain rect at radius 0),
    `DrawPath`, `DrawLine`, `DrawPoints`, `DrawTexture` and `DrawText`, each in
    the current paint or a `Paint` of its own; `PushClip`, `PushTransform`
    (translations and scales are transforms; `PushTranslation` and `PushScale`
    are gone), `PushOpacity` and `PushPaint`, each with its pop. What a draw
    becomes in the list is the core's to decide, and a renderer may draw an op
    however it likes.
  - `Paint` is the look of a draw: fill and/or stroke colour, stroke width,
    cap, join, dash, gradient (`RasterShader`), blur (a soft shadow), sampling
    and antialiasing. It replaces `ctx.Paint`, `ctx.Fill`, `ctx.Stroke`,
    `ctx.LinearGradient` and `ctx.RadialGradient` (use `RasterShader.Linear`
    and `RasterShader.Radial`) and `DrawRoundRect`'s fill and stroke paints.
  - Shapes composed of primitives are usage code, in `DrawShapes`:
    `DrawRRect`, `DrawShadow`, `DrawEdge`, `DrawCheckMark`, `DrawArc`,
    `DrawPolyline`, `DrawFilledPath`, `DrawFilledPathGradient` and
    `DrawRRectGradient`, as extension methods written against the public
    `DrawContext` alone, in logical px and `Rgba` (their hex-string overloads
    and `DrawVerticalLine` are gone). `DrawIcon` and `BlurBackdrop` are the
    painter's own.
  - `DrawContext.Canvas` is gone, and with it `SkiaCustomDraw`: a custom draw
    uses `DrawContext`, which every backend can execute.
  - Paths are bibui's own `VectorPath` (verbs and arguments, `AddPath` under a
    transform), not a backend's. `ctx.Path(key, build)` builds and keeps one;
    `ctx.DrawPath` draws it, or copies any other path into the list.
    `IPathBuilder` is gone.

- **A `Box.Draw` callback is handed its box, and draws in the box's space,
  clipped to it (breaking).** `DrawCallback` is `(Box box, DrawContext ctx)`:
  the box is there for its `HotT`, `ActiveT` and key. (0,0) is the box's
  top-left, `ctx.Rect` and `ctx.Logical` start at (0,0), and nothing a callback
  draws leaves its box. A clip, transform or opacity it leaves pushed is popped
  after it, and a pop past its own does nothing. Code that offset its draws by
  `ctx.Rect`/`ctx.Logical` is unchanged; a callback that drew at surface
  coordinates subtracts the box's position, and one that drew across its own
  edges (a stroke centred on the edge, a ring around an end point) insets.

- **The draw layer knows textures, never images (breaking).** An app gets an
  image's pixels into memory its own way (`Bibui.Imaging.Png`, a video
  decoder, its own code) and makes a texture on the renderer it chose.
  - The renderers have `CreateTexture(format, kind,
    width, height, pixels, rowBytes)`, `UpdateTexture` and `ReleaseTexture`,
    which return and take a `TextureHandle`. The app owns the texture. A released handle, or
    `TextureHandle.None`, draws nothing.
  - `DrawContext.DrawTexture` replaces `DrawImage` and `DrawPixels`.
    `RasterImage` and `DrawContext.DrawBitmap` are gone: for a video frame,
    update one texture every frame and draw it.
  - Images are not decoded or encoded by a renderer: frame PNGs are encoded by
    `Bibui.Imaging.Png`, and the managed backend's own PNG codec is gone.
  - The component gallery's Texture page shows both: a texture made once, and
    one whose pixels change every frame.

- **Textures have a format and a kind (breaking).**
  `CreateTexture(format, kind, width, height, pixels, rowBytes = 0)` replaces
  `CreateTexture(rgba, width, height)`, and `UpdateTexture(texture, pixels,
  rowBytes = 0)` takes the whole texture at the size and format it was made
  with.
  - Formats: `RGBA8` and `BGRA8` (straight alpha), `R8`, `RG8`
    and `A8`. Each draws with a default look: R8 grey, A8 white coverage, RG8
    as red and green.
  - Kinds: a `Static` texture is made once; an update to it is ignored. A
    `Stream` texture is overwritten in place: on `SkiaGlRenderer` it is one GL
    texture each update is uploaded into, wrapped by one `SKImage` for its
    life, where an update used to make a new image and a new GPU texture.
  - `rowBytes` takes padded rows, as a video decoder's are.
  - A texture no longer changes size: release it and make another.

- **Skia is two renderers, and GL is a layer of its own (breaking).**
  `SkiaRenderer` is `SkiaGlRenderer` (a window's GL context: `new
  SkiaGlRenderer(window.Gl)`, `SkiaGlRenderer.ForGl`) and `SkiaCpuRenderer`
  (memory: `new SkiaCpuRenderer()`, `new SkiaCpuRenderer(window.Cpu)`).
  - The new package `Bibui.Gl` holds `GlTarget` (moved from `Bibui.Draw` to
    `Bibui.Gl`) and `GlTextures`, the GL texture calls, through
    Silk.NET.OpenGL. `Bibui.Platform.Silk` makes the `GlTarget`;
    `SkiaGlRenderer` makes its textures with `GlTextures` and wraps each once
    for Skia. Neither references the other.
  - Drawing into a window is bracketed: `BeginDraw(window)` readies it (a
    Silk window's GL context current; a Wayland window's free `wl_shm` buffer
    in `window.Cpu`), the renderer draws, `EndDraw(window)` puts it on screen
    (a swap; a commit). `EndFrame` only paces the loop. `GlCpuFramebuffer`
    has the same pair, inside the Silk window's.
  - A Silk window has no `window.Cpu`: it shows only what is drawn into its GL
    framebuffer (`window.Gl`). A CPU renderer on a
    Silk window draws into `GlCpuFramebuffer(window.Gl).Cpu` (`Bibui.Gl`),
    whose `BeginDraw()` sizes the memory and `EndDraw()` uploads it into a BGRA8
    texture and blits it onto the framebuffer: no shaders. Reading
    `window.Cpu` used to switch on an upload every frame, over whatever a GPU
    renderer had drawn.
  - Every renderer has the same `CreateTexture`, `UpdateTexture`,
    `ReleaseTexture` and `Draw(DrawList)`, so an app can name its renderer in
    one place (`global using Renderer = ...`) and swap it there.

- **Text is measured and shaped by bibui's own FreeType and HarfBuzz; a raster
  backend only draws glyphs (breaking).** Layout comes out the same whichever
  backend draws, and what is drawn is what was measured.
  - `Bibui.Text.FreeType` is folded into `Bibui`, as the namespace
    `Bibui.FreeType`, and the package is gone. `Bibui` now loads the system
    FreeType and HarfBuzz (`libfreetype6`, `libharfbuzz0b`) in every
    configuration.
  - The canvas's only text call is `DrawGlyphs(face, sizePx, glyphs,
    positions, x, baselineY, color)`. `IRasterCanvas.DrawText` and
    `DrawGlyphRun`, `IRasterBackend.ShapeText`, `RasterFont` and `ShapedRun`
    are gone.
  - `DrawContext.DrawText(text, x, top, font, color)` draws one line of text as
    a `Text` node is drawn: shaped by `Fonts`, with fallback runs, at a
    physical position. Use it rather than drawing glyphs by hand.
  - `FontFace` replaces `RasterTypeface`. `Fonts.Face(family, weight)` and
    `DrawContext.Fonts` give a draw that hands a raster canvas glyphs its face.
  - `IRasterBackend` loses `LoadTypeface`, `MatchFamily`, `MatchCharacter`,
    `DefaultTypeface`, `MeasureText` and `GetMetrics`. A backend makes its own
    face from `FontFace.FontFile` (Skia) or draws from `FontFace.FreeType`'s
    glyph masks (the managed rasterizer, which no longer has an engine of its
    own).
  - Installed fonts are no longer looked up, and there is no fallback per
    character yet. A family registered with `FontRegistry` is used, any other
    gets the built-in Inter, and a character Inter lacks draws as its missing
    glyph. Text no longer depends on the machine.

- **SkiaSharp 4.153.1** (from 2.88.8) for `Bibui.Raster.Skia`.
  - Images are drawn with Skia's sampling options; `FilterQuality` maps to
    them as Skia mapped its old filter qualities (None nearest, Low linear,
    Medium linear with mipmaps, High Mitchell cubic).
  - Text is drawn with an `SKFont` (subpixel, grayscale, full hinting), and
    native paths are made with `SKPathBuilder`. A path a frame carries in its
    payload is cached by its content, so one drawn the same way every frame is
    built once.
  - The fixture suites' pixels are unchanged. 2.88's CPU runtime effects
    crashed on recent CPUs; 4.x runs them.
  - **Slower gradients on the CPU (`SkiaCpuRenderer`).** Skia dropped the
    code generator (SkVM) its CPU gradients ran on: a full-window 1440×900
    linear gradient takes about 35 ms a frame instead of 1.2 ms, a radial one
    about 27 ms instead of 14 ms (measured on a Ryzen AI 9 365). On the GPU
    (`SkiaGlRenderer`) and with `ManagedRenderer` nothing changes: on the
    CPU, prefer `ManagedRenderer` for gradient-heavy screens.

### Added

- **`Bibui.App` packages: a bibui app in one package.** Five packages, one per
  window and renderer: `Bibui.App.SilkSkiaGl` (Silk, Skia on the GPU),
  `Bibui.App.SilkSkiaCpu`, `Bibui.App.SilkManaged` (Silk, drawn on the CPU and
  shown through the GL framebuffer), `Bibui.App.WaylandManaged` and
  `Bibui.App.WaylandSkiaCpu`. Each brings bibui, its window and its renderer,
  and has the same `BibuiApp`, so changing the package changes how an app is
  drawn and nothing in its code:
  ```csharp
  using var app = BibuiApp.Open(runtime, new("App", 800, 600));
  while (app.BeginFrame())
  {
      runtime.BeginBuild(app.Events);
      Build();
      runtime.EndBuild();
      app.EndFrame();      // draw, present, pace
  }
  ```
  - `app.Renderer` is the renderer, for textures; `app.Window` the window.
  - The test server starts with `new BibuiAppOptions { TestServer = true }` or
    `BIBUI_TEST_SERVER=1`; otherwise it is off. On the CPU packages its
    screenshots are drawn by the app's own renderer, textures included.
  - The window and renderer packages stay usable on their own, for a loop an
    app writes itself.
  - Each depends on exactly the `Bibui`, window and renderer versions it was
    built with.

- **ScrollList: rows of one height, of which only those in sight are built.**
  `runtime.BeginScrollList(id, ref scroll, pitch, count)` fills the parent in
  scope with a view and a bar and pushes the view; build rows `scroll.First` up
  to `scroll.Last`, then `runtime.EndScrollList(ref scroll)` pops it. The list
  scrolls by rows: the `ScrollPt` the caller keeps is all it needs between
  frames, the target row and the pixels into it, how far the list is still
  shown from there (eased to 0 at `Rates.Follow`), and the rows in sight. The
  wheel moves it by pixels, the thumb drags by rows from where it was pressed,
  and the track pages by the rows in view. `scroll.Target(idx, px, pitch)`
  moves it from the caller's side, keeping what is shown. The bar is also
  `runtime.Scrollbar(id, scroll, count, viewRows)`, for a list built the same
  way. A gallery page shows 100,000 rows.

- **One rate per kind of motion, and everything eases by it (breaking).**
  `runtime.Rates` holds this frame's rates for exponential approach, computed
  once as the build begins from the theme's motion speeds: `Hover` (hot and
  pressed boxes), `Follow` (a view's scroll offset, the caret), `Toggle` (a
  switch's knob, a panel opening) and `Default` (anything else). Every rate is
  1 under reduced motion or `MotionEasing.None`, so no caller checks for it.
  `runtime.Rate(speed)` gives one for a speed of your own, the same way.
  - `Ease.Exponential(current, target, rate)` (`float`, `Vector2`, `Vector4`),
    `Ease.Rate(speed, dt)` and `Ease.Spring(ref current, ref velocity, target,
    spring, dt)` are the steps as pure functions; the runtime's hover, press,
    scrolling, `Animate`, transitions and `DrawContext.Animate` all step
    through them.
  - `runtime.Animate(id, property, target, rate)` and
    `DrawContext.Animate(key, target, rate)` take a rate where they took a
    speed: `runtime.Rates.Toggle`, `runtime.Rate(18f)`, or 1 for a value driven
    directly (it was `float.PositiveInfinity`). With none, `Rates.Default`;
    `DrawContext.Animate`'s default was a speed of 12, and is now the theme's
    default, 20.
  - `MotionTokens.Caret` is `MotionTokens.Follow`, and view scrolling eases at
    it rather than at `Hover`. A theme file's `"caret"` is still read as
    `"follow"`.

- **Groups: blend modes and colour matrices.** `ctx.PushBlendMode(mode)`
  draws until `PopBlendMode` into a layer and composites it onto what is
  under it with the mode: `SrcOver`, `Multiply`, `Plus`, `Screen`, `Overlay`
  or `Src`, Skia's formulas on premultiplied colour. `ctx.PushColorMatrix(m)`
  composites its layer through a 4×5 matrix, row by row, on straight colour
  in 0..1 with the fifth column a translation in 0..1. `PushOpacity` is
  shorthand for a matrix that only scales alpha. A renderer makes no layer
  for `SrcOver` or the identity, and draws an alpha-only matrix as the
  opacity layer it drew before, so existing pixels do not move.
  - On the list, `DrawOpKind.PushOpacity` and `DrawOp.Alpha` are gone (breaking
    for a renderer of your own): the ops are `PushBlendMode` (`DrawOp.Blend`)
    and `PushColorMatrix` (20 floats in the payload). `ColorMatrices.IsIdentity`
    and `IsOpacity` say when a matrix needs no layer, or only an alpha.
  - With damage tracking, a `Src` layer, or a matrix that adds alpha, writes
    all of its clip: a partial repaint holds it to the repainted rect.

- **A texture can be drawn through a lookup table.**
  `ctx.DrawTexture(texture, dest, paint, new TextureLookup(table, TextureChannel.R))`:
  each pixel's raw channel (as stored: R8's R, A8's A, RG8's R and G,
  RGBA8's straight channels) picks the table's entry, a 1-D colormap from one
  channel or a 2-D table from two. A channel the format lacks reads 0. The
  source is filtered by the paint; the table is read exactly. A lookup drawn
  again allocates nothing, on every renderer.

### Removed

- `runtime.OnUnhandledKey`. It fired as a key arrived, before any field
  could take it, so it also reported text typed into a field. Read
  `runtime.UnconsumedEvents` while building instead: what a component took is
  marked eaten.

### Fixed

- A typed character above U+FFFF (an emoji, from Compose or an xkb layout)
  reaches a text field whole. On the Wayland window it was sent as two halves
  and the first one threw; on the Silk window it was cut to 16 bits and typed
  the wrong character. `WindowEvent.Text` takes a `Rune`, and a text field
  ignores a code point that is no character instead of throwing.

## [0.9.3] - 2026-10-15

bibui 0.9, the first public release: a frame model of build, layout and
paint, the library split into packages by what they depend on, and a second
route to the screen with no native drawing dependency. The entries below are
the changes since the private, callback-based versions bibui was used as
before it was published.

### Changed

- **Runtimes and windows are made with `Create`, and the backend and host are
  always chosen (breaking).**
  `BibuiWindow.Create(BibuiRuntime.Create().WithSkia()).WithSilk().Run(title: "App")`.
  - `BibuiRuntime` and `BibuiWindow` have no public constructors. Instead of
    `new BibuiRuntime(backend)`, write `BibuiRuntime.Create()` followed by
    `.WithSkia()` (Bibui.Raster.Skia), `.WithManagedRasterizer()`
    (Bibui.Raster.Managed.Backend) or `.WithRaster(backend)`, before the
    runtime first draws or measures. Instead of `new BibuiWindow(runtime, host)`,
    write `BibuiWindow.Create(runtime)` followed by `.WithSilk()`
    (Bibui.Platform.Silk), `.WithWayland(options)` (Bibui.Platform.Wayland) or
    `.WithHost(host)`.
  - There is no default backend: `new BibuiRuntime()`, `new BibuiRenderer()`
    and `RasterBackends` are gone, and Bibui.Raster.Skia no longer registers
    itself. Nothing is loaded by name, so nothing warns under trimming or AOT.
    A runtime with no backend throws when it first draws, and a window with no
    host throws when it runs, each saying what to call.
- **Components are called on the runtime (breaking).** Every component named
  by an id is an extension method on `BibuiRuntime`, and its static function
  is gone: `runtime.Button(id, "Save")` for `Button.Build(runtime, id, "Save")`.
  - `runtime.Button`, `Checkbox`, `Switch`, `Toggle`, `Slider`, `RadioGroup`,
    `ToggleGroup`, `Tabs`, `Expander`, `Scrollbar` and `Markdown` replace
    their `Build`; `runtime.MenuItem` replaces `Menu.Item`, `runtime.SelectItem`
    replaces `Select.Item`, and `runtime.TextField`, `MultilineTextField` and
    `EllipsisTextField` replace `TextField.SingleLine`, `Multiline` and
    `Ellipsis`.
  - The types `Button`, `Checkbox`, `Switch`, `Toggle`, `RadioGroup` and
    `ToggleGroup` are gone (the methods live on `ButtonExtensions` and so on).
    `Slider`, `Tabs`, `Expander`, `Scrollbar`, `Markdown`, `Menu`, `Select` and
    `TextField` keep their constants and other members.
  - Like any box the runtime builds, a component is linked under the parent
    in scope, so building it inside `using (runtime.PushParent(column))` puts
    it in the column. Layout (`Arrange`), the keyless leaves and the scopes
    (`Dialog`, `Popover`, `Menu.Begin`, `Select.Begin`) keep their spelling.

- **Text is UTF-16, not UTF-8 (since 0.9.1, breaking).** bibui now holds,
  measures and draws .NET's own chars, so a `string` goes straight in:
  `runtime.Text("Party 🎉")`, `Button.Build(runtime, "b", "Save")`.
  - `runtime.Text`/`TextFromId` and every component's label take a
    `ReadOnlySpan<char>` (was `ReadOnlyMemory<byte>` or `BibuiStr`). The text
    is copied into the node, so it may change as soon as the call returns.
    An optional label is empty, not null, for none.
  - `TabOption`, `ToggleOption` and `RadioOption` take a `string` label;
    `KeyboardShortcut.Build` takes its keys as strings.
  - `BibuiStr` is a `char` buffer for text the user edits (a `TextField`'s
    buffer, a Markdown source). `FromStrLit` takes chars, and `ToString()`
    gives the text.
  - `TextField`'s placeholder is a `ReadOnlySpan<char>`. Caret, selection and
    wrapped-line offsets count chars, and the caret, Backspace and a click
    move by text element, so 👍🏽 or 👨‍👩‍👧 is never split
    (`TextOp.ScanTextElement`, was `ScanCodePoint`).
  - `Fonts.Measure`/`OffsetAt`/`Wrap`, `MarkdownDocument` (`Parse`, `Text`,
    `TextOf`, `CodeOf`), `BibUiEvent.PasteData` (a `string`) and the raster
    backends' `MeasureText`/`ShapeText`/`DrawText` take or give chars. The
    backends' `string` and UTF-8 overloads are one `ReadOnlySpan<char>`
    overload each.
  - To migrate: drop `"…"u8`, `Encoding.UTF8.GetBytes(…)` and
    `BibuiStr.FromStrLit(…)` around labels and texts, and pass the string.
- **A frame is build, layout, paint.** Application code describes the frame
  through the runtime (`runtime.Box()`, `runtime.BoxFromId(id, claims)`,
  `runtime.Text`, `runtime.Icon`, `runtime.PushParent`); the layout solver
  sizes and places the whole tree; the painter draws it. Every node states
  its size on each axis (pixels, text, a share of the parent, or the sum of
  its children); there are no implicit sizes, margins or alignment. Spacing
  is a gap node and centring is springs.
- **Interactions are asked for, not called back.** A box claims what it takes
  (`InteractionKinds`) and the holder asks with
  `runtime.InteractionsFor(box)`. Asking consumes, so the order boxes ask in
  is their z-order. Overlays (menu, popover, select, dialog) open with
  `runtime.OpenDropDown(id, anchor)`, are built with
  `runtime.BeginDropDown(id)` and drawn last, and close on a press that a box
  outside them and their anchor takes, or that nothing takes. A dropdown's
  rect is its own over whatever is drawn under it, so a select in a dialog
  picks its rows.
- **Components are functions.** `Button.Build`, `Switch.Build`,
  `Slider.Build`, `Dialog.Begin` and the rest compose boxes and return what
  happened (`BibuiWidget`). They own no state, and colours are theme tokens
  resolved at paint time.
- **Text is UTF-8 throughout** (`BibuiStr`, `ReadOnlySpan<byte>`), from
  measuring and wrapping to drawing.
- **Font size and face come from a stack.** `runtime.PushFontSize(size)` and
  `runtime.PushFontFace(family, weight)` scope a size, family and weight for
  the texts built inside them. `runtime.Text` takes an optional size and
  family. `Text.Bold` is replaced by `Text.Weight` (`FontWeight`).
- **Clipping is a claim.** A box clips its content only when it claims
  `InteractionKinds.Clip` (`Arrange.Clipped()`), which also cuts presses to
  the box.
- **The package split.** bibui core references no SkiaSharp: drawing goes
  through `IRasterBackend`. The packages are `Bibui` (nodes, layout, painter,
  text, theming, and the runtime: the frame loop, interactions, components
  and `BibuiWindow`), `Bibui.Testing`, `Bibui.Raster.Skia`,
  `Bibui.Platform.Silk`, `Bibui.Platform.Wayland`, `Bibui.Raster.Managed`,
  `Bibui.Raster.Managed.Backend` and `Bibui.Text.FreeType`. Referencing `Bibui.Raster.Skia` makes Skia the default backend for
  `new BibuiRenderer()` and `new BibuiRuntime()`.
- **`BibuiWindow` takes its platform host.** `new BibuiWindow(runtime)` is
  now `new BibuiWindow(runtime, new SilkPlatformHost())` (GLFW + OpenGL, in
  `Bibui.Platform.Silk`) or `new WaylandPlatformHost()`. `Bibui.Key` and
  `Bibui.MouseButton` are bibui's own types.
- **Skia-specific API moved to the Skia packages.** `Box.CustomDraw` is now
  `Draw = SkiaCustomDraw.Of(...)` in `Bibui.Raster.Skia`;
  `renderer.RenderTo(SKSurface, ...)` and `SkiaSurface` live there too.
- **Drawing types are named for what they are:** `SkiaContext` is
  `DrawContext`, `SkiaDraw` is `DrawCallback`, `SkiaKey` is `CacheKey`.
- **The runtime is part of `Bibui`.** `BibuiRuntime`, `BibuiWindow`, the
  platform-host seam and the components moved from the `Bibui.Runtime`
  package into `Bibui`; reference `Bibui` alone.
- **Theme types are `Bibui.Theming`**, merged into `Bibui` from the former
  `Bibui.Contracts` package.
- **Theme colours come in two layers:** `ColorRamp`s (eleven steps, 50–950)
  and roles that name either a colour or a ramp step (`"accent-600"`).
  `ColorTokens` and `ThemeTokens` are records. A bare `new ColorTokens()`
  now gives the default ramps' roles instead of placeholder greys.
- **Managed raster modes are named in bibui's terms:**
  `Antialiasing.SkiaCompatible` is `Antialiasing.BaselineCompatible`,
  `ShapeOptions.SkiaCompatibleFeatures` is `BaselineCompatibleFeatures`, and
  `ShapeOptions.HarfBuzzSkiaCompatible` is `HarfBuzzBaselineCompatible`.
  `SkiaMaskBlur` is `GaussianMaskBlur`.
- `Switch.Build` takes its height in pixels (24 by default) and scales every
  part from it; its size constants are gone.
- `TextField.SingleLine`, `Ellipsis`, `Multiline` and `Rows` take the font
  size and face in scope instead of a `fontSize` argument.
- The unknown-theme error lists the themes under "Registered:".
- Every library is checked for Native AOT by the compiler; the test server
  serializes JSON through source-generated contexts.
- `BibuiTestServer` is opt-in: `BibuiTestServer.StartIfEnabled` starts one
  only with `BIBUI_TEST_SERVER=1`, and the samples start it no other way.
  Every request carries a per-server token, which the server writes to a
  user-only file (`TokenFilePath`) and `WorkflowClient` reads; `screenshot`
  and `start_recording` take paths relative to the server's output directory
  (`BIBUI_TEST_SERVER_OUT`). The constructor takes that directory.

### Added

- `runtime.Column()` and `runtime.Row()`: a pooled box along Y or X, linked
  under the parent in scope; push it to build into it:
  `var column = runtime.ColumnFit(); using (runtime.PushParent(column)) { ... }`.
  The bare forms are sized like `Box()`, by the sizes pushed; the sized forms
  set the box's own: `ColumnFit`/`RowFit` (children), `ColumnFillX`/`RowFillX`,
  `ColumnFillY`/`RowFillY`, `ColumnFill`/`RowFill` (parent), `ColumnWidth(px)`,
  `RowHeight(px)`, `RowFillX(height)` and `ColumnPx`/`RowPx`; an axis a form
  does not name fits its children. They return the box, so `Padded`, `Styled`
  and the other helpers chain on it.

- `runtime.Spring()`, and the `runtime.Centred()` scope: a spring before what
  is built inside and one after it, along the parent in scope, from the
  runtime's pool. Centred across a row:
  `using (runtime.PushParent(runtime.RowFillX())) using (runtime.Centred()) { ... }`.
- `Arrange.Column`, `Arrange.Row`, `Arrange.CentredX`, `Arrange.CentredY` and
  `Arrange.Centred` are obsolete: they allocate a box a frame and move nodes
  the runtime has already linked. Push a `runtime` row or column instead, and
  centre with `runtime.Centred()`. They still work; the repository's own call sites build with
  CS0618 warnings until they are moved over. `Arrange`'s size helpers
  (`FillX`, `Px`, `Padded`, ...) and `Space`/`Spring`/`Gap` are unchanged.

- `Icons.Register(name, svgPathData)`: an app adds icons of its own at
  start-up, drawn by `runtime.Icon` and known to `Icon.IsKnown` like the
  built-in Lucide set (24×24 viewBox, stroke 2, round caps and joins). The
  path is checked when it is registered; a built-in name, or the same name
  with other path data, throws. `Icons.Names` lists every icon, built-in and
  registered.
- Custom drawing on any box: `Box.Draw` is settable, so a retained box
  (`BoxFromId`) can draw as well as be asked about, and it is cleared with
  the rest of the build state when the box is acquired again.
  `DrawContext.Theme` and `DrawContext.Resolve(UiColor)` resolve theme tokens
  at paint, so a callback follows the theme the frame is painted in.
- Motion: `runtime.Animate` with a `Transition` — timed along an `Easing`
  (cubic-bezier, CSS and Material presets) or on a `Spring` that keeps its
  velocity across targets, with a delay — for floats and `Vector2`;
  `runtime.AnimateColor`, crossfading in Oklab (`ColorMix`); `Presence` and
  `PresenceList` for things that stay drawn while they leave, with
  `PresenceStyle` and `CollapseBox`; paint-time transforms on `Style`
  (`Translate`, `Scale`, `Rotate`, `TransformOrigin`) that the pointer test
  follows; `SetTheme(theme, transition)` crossfades; and
  `runtime.ReducedMotion` (`BIBUI_REDUCED_MOTION=1`). Hover and press now
  blend in Oklab.
- `Bibui.Platform.Wayland`: a window host on raw Wayland (xdg-shell,
  wl_shm buffers, frame-callback pacing, fractional scale, cursor shapes,
  clipboard, key repeat), with no GLFW or OpenGL.
- `Bibui.Raster.Managed` and `Bibui.Raster.Managed.Backend`: a deterministic
  managed CPU rasterizer behind `IRasterBackend`, with
  `Bibui.Text.FreeType` for text on the system FreeType and HarfBuzz. With
  the Wayland host, an app publishes with Native AOT as one file with no
  SkiaSharp.
- A managed PNG encoder and decoder.
- Damage tracking in the managed rasterizer
  (`ManagedRasterBackend.DamageTracking`), which rasterises only what changed
  and leaves every layer above it drawing whole frames.
- `ThemeRegistry`: one table of theme names, open to themes registered from
  outside bibui.
- Themes as JSON files with `extends` (`ThemeFile`,
  `ThemeRegistry.RegisterFile`). The built-in themes (`bibui-dark`,
  `bibui-light`, `neutral-dark`, `default-dark`, `default-light`) are files
  read through the same loader.
- bibui's own look: `bibui-dark` (the default) and `bibui-light`, warm
  graphite neutrals with a petrol-teal accent and status colours that meet
  WCAG AA in both modes.
- `Theme.FromSeed(accent, neutral, radius, density, mode)`: a whole theme
  from a few seeds, with ramps drawn in OKLCH and text roles checked for
  contrast (`Theme.Contrast`).
- Theme tokens for elevation, borders, the focus ring, density and motion.
- `TextField.Multiline(..., TextWrap wrap)`: wrap by words or by characters.
- A Markdown viewer component.

### Removed

- `SceneNode`, the hit tester, `Row`/`Column`/`Stack`/`Grid`, the `Child`
  slot, box callbacks, `Bibui.Button` and the per-component renderers.
- `Style.FontSize`, `Style.ClipContent`, `Style.Scale` and letter spacing.
- `GetDrawOps`, the YAML specs, the render manifest, and the browser parity
  pipeline.
- The `Bibui.Contracts` and `Bibui.Runtime` packages (merged into `Bibui`).

[Unreleased]: https://github.com/Navisurg/bibui/compare/v1.2.0...HEAD
[1.2.0]: https://github.com/Navisurg/bibui/compare/v1.1.0...v1.2.0
[1.1.0]: https://github.com/Navisurg/bibui/compare/v1.0.0...v1.1.0
[1.0.0]: https://github.com/Navisurg/bibui/compare/v0.10.1...v1.0.0
[0.10.1]: https://github.com/Navisurg/bibui/compare/v0.10.0...v0.10.1
[0.10.0]: https://github.com/Navisurg/bibui/compare/v0.9.3...v0.10.0
[0.9.3]: https://github.com/Navisurg/bibui/releases/tag/v0.9.3

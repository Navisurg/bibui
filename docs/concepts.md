# Concepts

This page explains how bibui works: what happens in a frame, how boxes are
sized, how a box finds out it was clicked, and how components, text, hosts and
renderers fit around that. Read it after [Getting started](getting-started.md)
and before writing your first component. For each component's API, see
[Components](components/). For colours and themes, see [Theming](theming.md).

The samples on this page assume these usings:

```csharp
using Bibui.Core;
using Bibui.Core.Runtime;
using Bibui.Core.Theming;
```

## The frame: build, layout, paint

Every frame runs three passes, one after the other, and they never mix:

```
build (your code)  ──►  layout (the solver)  ──►  paint (the painter)
```

1. **Build.** Your build function runs and describes the whole UI as a tree of
   nodes: boxes, texts, icons. It also *asks* boxes what happened to them since
   the last frame (see [Claims and asks](#claims-and-asks)). It positions
   nothing. Each node only says how large it wants to be.
2. **Layout.** The solver turns those sizes into a rectangle for every node in
   the tree, all at once, before anything is drawn.
3. **Paint.** The painter walks the laid-out tree in order and records draw
   commands into a `DrawList`: fills, borders, shadows, text. It lays nothing
   out and writes nothing back to a node. A renderer draws the list afterwards.

There is no retained widget tree to patch. The build function describes the
whole frame every time. Most nodes come from pools and cost no allocation (see
[Retained and pooled boxes](#retained-and-pooled-boxes)).

A whole frame, drawn headless to a PNG with Skia (`Bibui.Raster.Skia`):

```csharp
var runtime = BibuiRuntime.Create();
const string hello = "Hello, bibui";
const string ok = "OK";

runtime.BeginBuild(new WindowFrame(320, 160, 1f, 60f));   // a 320 × 160 px window at 1×, 60 Hz
var page = runtime.BeginParent(runtime.Column().Sized(Size.Fill, Size.Fill));
page.Style.Padding = EdgeInsets.All(24f);
runtime.Text(hello);
runtime.Gap(12f);
runtime.Button("ok", ok);
runtime.EndParent(page);
runtime.EndBuild();

using var skia = new SkiaCpuRenderer();
File.WriteAllBytes("hello.png", FramePixels.Png(runtime, skia.Draw));
```

This one also needs `using Bibui.Raster.Skia;` and `using Bibui.Core.Runtime.Platform;`.

`BeginBuild(window)` opens a frame and `EndBuild()` closes it. The frame is laid
out on `window`, a `WindowFrame`: the framebuffer's size in physical pixels,
its scale (physical pixels per logical pixel; layout is in logical pixels) and
the display's refresh rate. A window hands the runtime one each frame
(`window.Frame`); a headless caller makes its own. What is built between
them is the frame: the runtime owns its root, and what is built with no parent
begun lands under it. `EndBuild()` lays the tree
out and records it into `runtime.DrawList`, and draws nothing. The app's state
is its own fields: the build reads them, a click writes them, and the next
frame sees the change. `FramePixels.Png` has the renderer you name draw the
list into a new buffer and encodes it (`FramePixels.Bgra` gives the raw
pixels). There is no screenshot method on the runtime. In a window, the app's
own loop runs the same frame each time there is one to draw (input arrived, or
something asked for a frame) and has its renderer draw it (see
[Hosts and renderers](#hosts-and-renderers)).
Every frame starts cleared to the theme's `Background`, so the root needs no
background of its own.

Two timing rules follow from the three passes:

- **Asks test last frame's rectangles.** Layout runs after the build, so while
  the build runs, a box only knows where it was drawn last frame. A box's first
  frame is therefore not interactive. A root overlay placed under its
  trigger's rectangle follows the trigger one frame late; a local overlay,
  floating in the trigger, moves with it.
- **Eased values step at the end of the frame.** `HotT`, `ActiveT` and
  `runtime.Animate` read the value the previous frame settled on, so a build
  that runs twice for the same input gets the same answer both times.

## Boxes and sizes

A node says its size on each axis as a `SemanticSize`, that is, by what the
size depends on:

| Size | Short name | Depends on |
|---|---|---|
| `SemanticSize.Pixels(n)` | `Size.Px(n)` | nothing: exactly *n* logical pixels |
| `SemanticSize.Text()` | `Size.Text` (what `runtime.Text` sets) | what the node holds: a text's measured line |
| `SemanticSize.ParentPct(f)` | `Size.Fill`, `Size.Pct(f)` | the parent: a share of the space inside its padding |
| `SemanticSize.ChildrenSum()` | `Size.Fit` (what `Row` and `Column` start with) | the children: summed along the layout axis, the largest across it, plus padding |

`node.Sized(x, y)` sets a node's size on the axes it is given, leaves an axis
it is not given as it was, and hands the node back, so the size is said where
the node is made. `runtime.Em(n)` is *n* times the font size in scope, in
pixels, taken when it is called: a row height or a gap that follows the text.

A box lays out its children along its `ChildLayoutAxis`: `LayoutAxis.X` for a
row, `LayoutAxis.Y` for a column. `runtime.Row()` and `runtime.Column()` make
one, and what is built between `BeginParent` and `EndParent` is laid out in it
(see [the parent in scope](#retained-and-pooled-boxes)):

```csharp
var toolbar = runtime.BeginParent(runtime.Row().Sized(Size.Fill, Size.Px(40f)));   // as wide as the parent, 40 px tall
runtime.Text(title);
runtime.Spacer(Size.Fill);                          // takes the room left, pushing what follows to the end
runtime.Button("save", save);
runtime.Gap(8f);                                    // a fixed 8 px gap
runtime.Button("close", close);
runtime.EndParent(toolbar);
```

How the solver uses those sizes:

- **Fills share the room.** Along the layout axis, a fill starts at its full
  share of the parent. If the children then overflow, each gives up space in
  proportion to its *strictness*: a fill gives up all it needs to, and pixels,
  text and children-sized nodes give up nothing. In a 400 px row, `Size.Fill`
  next to `Size.Px(100f)` ends up 300 px wide. `Size.Pct(1f)` next to
  `Size.Pct(2f)` splits the row one third to two thirds. Every `SemanticSize` factory takes an
  optional `strictness` from 0 (gives up everything) to 1 (never shrinks).
- **Across the layout axis**, a child larger than its parent is cut to the
  parent.
- **Floating nodes** (`.At(x, y)`) are out of the flow. They sit at that offset
  from the parent's top-left corner, and the parent's size does not count them.
  A floating `Size.Fill` or `Size.Pct` is a share of the parent's final size,
  after the parent has given up room to its siblings or been cut to its own
  parent.
  A floating box's percent of its parent is taken from the parent's final
  size, after constraints.
- **The root** is always the size of the window (`WindowFrame`, in logical pixels), whatever it asks for. Its
  children can fill it.

### No default size, no answer for a ring

The solver is deliberately small. Per axis (X first, so a text's height is
measured at the width it will actually have), it works out:

1. the sizes that depend on nothing;
2. the sizes that depend on the parent, top-down;
3. the sizes that depend on the children, bottom-up;
4. the constraints: shrinking what overflows;
5. the positions.

It has **no default size**. A node that says no size on an axis throws a
`LayoutException` that names the node and its nearest ancestor with an id. A
default would turn a forgotten size into a layout that is almost right. The
exception tells you where the problem is.

It has **no answer for a ring**. Suppose a node takes a share of its parent,
and the parent is sized by its children. Then the child depends on the parent
and the parent depends on the child. Several rules have been tried for this
case (count the content, take a share of the nearest sized ancestor, a second
pass). Each one made one layout work and made the next surprising. So a ring
throws, and the layout code has to say what it meant.

### The usual mistakes

When a layout throws, collapses to zero or looks wrong, the cause is almost
always the code that built it, not the solver.

**A fill inside a parent sized by its children.** The row below is as wide as
its children, and the rule inside it wants a share of the row's width:

```csharp
var row = runtime.BeginParent(runtime.Row());
runtime.Text(title);
runtime.Box().Sized(Size.Fill, Size.Px(1f));
runtime.EndParent(row);
// LayoutException: Unsolvable layout ring along X: Box > Box > Box (beside "Title") takes a share
// of its parent, and the parent is sized by its children. Give the parent a size along X (pixels,
// or a share of a sized ancestor), or size this node by its content.
```

Fix it by giving the parent a size, here a share of a parent that has one, or
by giving the child a size of its own:

```csharp
var row = runtime.BeginParent(runtime.Row().Sized(Size.Fill));
```

**Centring in a row whose height comes from what it centres.**
`BeginCenterAcross` builds a cell that fills the row's height. If the row is
sized by its children, that is a ring on Y:

```csharp
var item = runtime.BeginParent(runtime.Row());
runtime.Icon("check");
runtime.Gap(8f);
runtime.BeginCenterAcross();
runtime.Text(title);
runtime.EndCenterAcross();
runtime.EndParent(item);                            // ring on Y
```

Give the row a height, and the spacers have something to share:

```csharp
var item = runtime.BeginParent(runtime.Row().Sized(y: Size.Px(32f)));
```

**A box with no size, or a size on the wrong axis.** `runtime.Box()` has no
size of its own. Setting `SizeX` twice where one of them should have been
`SizeY` leaves Y unsaid:

```csharp
Box swatch = runtime.Box();
swatch.SizeX = SemanticSize.Pixels(16f);
swatch.SizeX = SemanticSize.Pixels(16f);     // meant SizeY: "No size along Y for Box > Box."
```

`swatch.Sized(Size.Px(16f), Size.Px(16f))` says both at once. To give every box
in a block the same size, `runtime.BeginSizeX(...)` / `runtime.BeginSizeY(...)`
set the size of the boxes acquired until the matching `EndSizeX()` /
`EndSizeY()`.

**A scroll area that does not scroll.** Children that run past a box are cut
to it unless the box allows overflow along that axis (`AllowOverflowY = true`).
A box that should scroll allows overflow and claims the wheel
(`InteractionKinds.ViewScrollY | InteractionKinds.ClampY`), and the solver
offsets its children by its `ViewOffset`.

## Retained and pooled boxes

There are two ways to get a box, and the difference is identity.

`runtime.Box()` gives a **pooled** box. It has no name. The *n*-th call in a
frame gets the *n*-th box from a pool, and the pool rewinds when the frame
ends. It is cleared each time, claims nothing and allocates nothing. Use it for
a group, a pill or a spacer: anything nothing will ask about.

`runtime.BoxFromId(id, claims)` gives a **retained** box: the same instance
every frame, for as long as something keeps asking for it. Each call clears
everything the build sets (style, children, size, claims, draw callback) so
that "not set this frame" can be expressed. A few things carry over from the frame before:

- `Rect` and `Extent`, where it was drawn last frame, which is what an ask tests;
- `HotT` and `ActiveT`, how hovered and how pressed it is, eased over frames;
- `ViewOffset` and `TargetViewOffset`, for a box that scrolls.

A retained box nobody asks for is dropped after 60 frames. There is nothing to
register or release. Two `BoxFromId` calls with the same id in one frame return
the *same* box, so give siblings distinct ids (`"row-" + item.Id`, not
`"row"`).

`runtime.Text`, `runtime.Icon` and `runtime.Gap` are pooled like `Box()`.
`runtime.TextFromId(id, ...)` is the retained form of a text.

Pooled or retained, a node built through the runtime is linked under the
**parent in scope**: the box most recently begun with `BeginParent` and not yet
ended. When none is, it is the frame's root:

```csharp
Box card = runtime.BoxFromId("card", InteractionKinds.LeftPress);
card.ChildLayoutAxis = LayoutAxis.Y;
card.Sized(Size.Px(240f), Size.Px(120f));
card.Style.Padding = EdgeInsets.All(12f);
card.Style.BackgroundColor = UiColor.SurfaceRaised;

runtime.BeginParent(card);
runtime.Text(title);                                       // linked under card
runtime.Gap(4f);                                           // 4 px along card's axis
runtime.Text(subtitle, ComponentSize.Sm, TextColor.Secondary);
runtime.EndParent(card);
```

`EndParent` names the box it ends, so an End that pairs with the wrong Begin
throws instead of ending another box's.

For the common case, a column or row, `runtime.Column()` and `runtime.Row()`
make a pooled box with its axis set, linked under the parent in scope like
any other; begin it as the parent to build into it. On an axis no
`BeginSizeX` / `BeginSizeY` is in force for, they are as large as their
children (`Size.Fit`), so a row of buttons needs nothing more. `.Sized` says
the rest:

| Box | Width | Height |
|---|---|---|
| `runtime.Row()` | children | children |
| `runtime.Row().Sized(Size.Fill)` | parent | children |
| `runtime.Column().Sized(y: Size.Fill)` | children | parent |
| `runtime.Column().Sized(Size.Fill, Size.Fill)` | parent | parent |
| `runtime.Column().Sized(Size.Px(240f))` | pixels | children |
| `runtime.Row().Sized(Size.Fill, runtime.Em(2.5f))` | parent | two and a half lines of the font in scope |
| `runtime.Row().Sized(Size.Px(w), Size.Px(h))` | pixels | pixels |

Built with no parent begun, the page lands under the frame's root:

```csharp
var page = runtime.BeginParent(runtime.Column().Sized(Size.Fill));
page.Style.Padding = EdgeInsets.All(24f);
runtime.Text(title);
var actions = runtime.BeginParent(runtime.Row());
if (runtime.Button("ok", "OK").Clicked) Save();
runtime.Gap(8f);
if (runtime.Button("cancel", "Cancel", ghost: true).Clicked) Close();
runtime.EndParent(actions);
runtime.EndParent(page);
```

`runtime.Gap(px)` is a fixed gap along the parent in scope, and
`runtime.Spacer(size)` a spacer of any size along it and nothing across it.
`Spacer(Size.Fill)` is a spring: it takes the room its siblings leave, pushing
what follows to the far end, and gives it up first when they do not fit.

Centring is two springs, one either side of what is centred:

- `BeginCenter()` … `EndCenter()` centres **along** the parent's axis (left to
  right in a row). It makes no box: the springs are the parent's own children,
  so the parent's size along its axis must be known, not taken from its
  children.
- `BeginCenterAcross()` … `EndCenterAcross()` centres **across** it (top to
  bottom in a row). It makes a cell as large as the parent across and as its
  content along, with the springs inside, so the parent's size across its axis
  must be known. It hands the cell back, a box like any other.
- `BeginCenterX()` / `BeginCenterY()` name the screen axis instead, and choose
  between the two by the parent's axis: in a row, X is along and Y across.

- `BeginCenterXY()` … `EndCenterXY()` centres both ways, so the parent's size
  on both axes must be known. An empty state in the middle of a panel:

```csharp
var panel = runtime.BeginParent(runtime.Column().Sized(Size.Fill, Size.Fill));
runtime.BeginCenterXY();
runtime.Text(empty);
runtime.EndCenterXY();
runtime.EndParent(panel);
```

It is the centre along the parent's axis and then the one across it, in that
order. Begun the other way round, by hand, the second centres in the first's
cell, which is only as large as its content across, and that is a ring.

**Build each node where it goes.** A node is linked under the parent in
scope when it is built, so the build reads in the order of the tree:

```csharp
var row = runtime.BeginParent(runtime.Row().Sized(Size.Fill, Size.Px(40f)));
if (runtime.Button("decrement", "−").Clicked) state.Counter--;
runtime.Text(state.Counter.ToString());
if (runtime.Button("increment", "+").Clicked) state.Counter++;
runtime.EndParent(row);
```

A click on the `+` is answered when its button is built, after the count was
drawn: the count shows it on the next frame, which every pointer event asks
for. Don't build a control early and move it into place so that what comes
before it sees the click in the same frame; that buys one frame and makes the
build order differ from the tree.

A node has one parent, and pushing it somewhere else
(`UiNode.PushIntoParent(parent, node)`) **moves** it: it is taken out of the
parent it was linked under and appended to the new one. That is for a node
that has to be somewhere the build cannot reach in order, not for reordering
a build. Pushing a node into the parent it is already in moves it to the end.
Pushing a node into one of its own descendants throws.

Every `Begin…` has its `End…`: `BeginParent`/`EndParent`, `BeginAxis`,
`BeginSizeX`/`Y`, `BeginFontSize`, `BeginFontFace`, `BeginCursor` and the
centres. Each has a scope form named without the `Begin` (`Parent(box)`,
`Axis`, `SizeX`, `SizeY`, `FontSize`, `FontFace`, `Cursor`, `Center`,
`CenterAcross`, `CenterX`, `CenterY`, `CenterXY`): the `Begin` handing back
a scope whose `Dispose` is the `End`, for a build that would rather say it
with `using`:

```csharp
using (runtime.Parent(card))
using (runtime.CenterXY())
    runtime.Text(empty);
```

A scope hands back the scope, not the cell a centre makes; take the cell from
`BeginCenterAcross` or `BeginCenterXY`. When the build returns, the runtime
empties every stack, so a scope left open never links next frame's boxes
under this frame's parent. An unbalanced scope, a `Begin` still open there or
an `End` with nothing to end, throws in a debug build; a release build empties
the stacks or ignores the `End`, and goes on. An `End` of the wrong `Begin`
(`EndParent` of another box, `EndCenter` of a `BeginCenterAcross`) and
`EndBuild` without its `BeginBuild` throw in every build.

## Claims and asks

bibui has no event callbacks and no hit-test pass. A box says what it takes
when it is acquired (its *claims*), and the build function asks the box it
holds what happened:

```csharp
Box track = runtime.BoxFromId("volume", InteractionKinds.LeftPress);
Interaction i = runtime.InteractionsFor(track);

if (i.Clicked) muted = !muted;                    // pressed on it and released on it
if (i.Dragging) volume = Math.Clamp((i.X - track.Rect.X) / track.Extent.X, 0f, 1f);
```

The claims are `InteractionKinds` flags:

| Claim | Takes |
|---|---|
| `LeftPress`, `RightPress`, `MiddlePress` (`Press` for all three) | that button's press, its release, and the drag in between. A box that takes a press can be hovered, so `Hovering` and `HotT` come with it. There is no separate hover claim. |
| `ViewScrollX`, `ViewScrollY` (`ViewScroll`) | the wheel, which moves the box's `TargetViewOffset` |
| `Scroll` | the wheel, reported in `ScrollX`/`ScrollY` and moving nothing (for a zoom, say) |
| `ClampX`, `ClampY` (`Clamp`) | nothing; keeps the view offset inside the content |
| `Clip` | nothing; children are drawn, and pressed, only inside the box |
| `Disabled` | nothing, and swallows presses (below) |
| `None` | nothing: the box is not asking to be interacted with |

`Interaction` reports `Hovering`, `Pressed`, `Released`, `Clicked`,
`Dragging` with `DragStartX/Y` and `DragDeltaX/Y`, the right- and
middle-button equivalents, `ScrollX/Y`, the pointer's `X`/`Y` and the
`Modifiers` held. Act on `Clicked` rather than `Pressed`: someone who presses,
slides off and lets go has changed their mind.

**`Disabled` is a claim, not the absence of one.** A control that must be there
but takes nothing claims `InteractionKinds.Disabled`. It reports nothing *and*
swallows the press, so the press does not fall through to the panel beneath. A
box that claims `None` takes nothing and blocks nothing.

### Ask order is z-order

An ask tests the pointer against the rectangle the box was drawn at last
frame, and **asking consumes**. The first box to ask about a point gets the
event, and boxes that ask after it get nothing there. **Paint order follows
it**: the painter draws a parent before its children, and siblings last to
first, so of two siblings the one built first is drawn on top, where it took
the pointer. Nothing is recorded to keep the two orders together; building in
the right order is all it takes. Two rules follow:

- **A container that claims an area asks after the controls inside it.**
  Otherwise the container takes their presses. Being their parent draws it
  under them, but does not give way to them by itself.
- **What lies on top is built first**: an overlay, a floating card, a close
  mark in a panel's corner is built before the siblings it covers, so it asks
  before them and is drawn over them.

This works because *acquiring*, *asking* and *describing* are three separate
steps, and only asking has an order that matters:

```csharp
var panel = runtime.BoxFromId("panel", InteractionKinds.LeftPress);   // acquire
var knob  = runtime.BoxFromId("knob",  InteractionKinds.LeftPress);

Interaction onKnob  = runtime.InteractionsFor(knob);    // ask, innermost first
Interaction onPanel = runtime.InteractionsFor(panel);   // then the container

panel.Sized(Size.Px(200f), Size.Px(200f));             // describe, in any order, afterwards
knob.Sized(Size.Px(20f), Size.Px(20f)).At(onKnob.Dragging ? onKnob.X - panel.Rect.X : 90f, 90f);
UiNode.PushIntoParent(panel, knob);
```

An ask needs no geometry, because it tests last frame's rectangle. So you can
acquire a whole subtree with its claims, ask in whatever order the z-order
needs, and only then lay it out using the state the asks produced. A canvas of
draggable cards works this way: the card contents ask, then the cards, then the
background, and every card is positioned afterwards from where the drags left
it.

`InteractionsFor` takes the box rather than its name so this cannot go wrong
by accident. The only way to hold a box is `BoxFromId`, which clears it and
sets its claims in the same call, so holding a box proves it was described
this frame.

### The pointer's shape

A box's `Cursor` (`CursorShape`) is the pointer's shape over it. At the end
of every build the runtime takes the active box's (the one holding the left
button, else the right, else the middle), or else the hot box's, or else
`Default`, and hands it to `runtime.OS.SetCursor`. So a drag that leaves its
box keeps the box's shape until the release. Only a box that claims a press
can be hot or active, so only such a box's shape shows.

A box takes its `Cursor` from the cursor scope when it is made:
`BeginCursor(shape)` … `EndCursor()`, or `using (runtime.Cursor(shape))`.
Nested scopes stack, and the innermost wins; with none begun, a box takes
`Default`. Setting `Cursor` on a box after it is made overrides the scope:

```csharp
using (runtime.Cursor(CursorShape.ResizeHorizontal))
{
    var splitter = runtime.BoxFromId("splitter", InteractionKinds.LeftPress);
    runtime.InteractionsFor(splitter);
}
var link = runtime.BoxFromId("link", InteractionKinds.LeftPress);
link.Cursor = CursorShape.Pointer;
```

The text fields build inside a `Text` scope; buttons stay `Default`. The
runtime keeps no last shape to compare: it calls `SetCursor` every build, and
the platform skips repeats. With no hook (no window, or a host that cannot),
the pointer keeps its shape.

### Dropdowns are the exception

A dropdown is open from `runtime.OpenDropDown(id, anchor)` until
`runtime.CloseDropDown(id)` or a press dismisses it. The anchor is the node it
belongs to, its trigger usually. An overlay is one of two kinds:

- **A local overlay** is a floating box in the tree, anchored where it
  belongs: acquired under its trigger (`runtime.BoxFromId(id, parent:
  trigger)`), floating, placed from the trigger's corner. Built right after its
  anchor, it is asked before what is built after it and drawn over it. The
  order matters on purpose: that is the whole mechanism. It is cut by the
  clips its anchor is built in, and as a floating box it adds nothing to its
  parent's size, so an open `Select` does not grow the list it is in.
  `Select`, `Popover` and `Menu.BeginBelow` are local overlays.
- **A root overlay** must cover content built before it, or escape the tree:
  modal dialogs and drawers (`Dialog`), context menus (`Menu.Begin`), the
  tooltip, popups that flip above their trigger, a toast. While it is open,
  `runtime.BeginDropDown(id)` returns a floating root to build it into, and
  null when it is not. When the build returns, the runtime links it as the
  first child of the tree, so it is painted over everything; you place it in
  window coordinates.

The line, for now: **in place when it covers only what is built after it; a
root otherwise.** Menus are likely two kinds, a context menu (a root) and a
menu local to its parent; `Menu` does not split them yet.

While a root is open, **the rectangle it was drawn at last frame belongs to
it**. A box that is not inside it gets no pointer event and no hover there,
whenever it asks. That is why a root wins even over content built before it.
A local overlay needs none of this: the tree's order already puts it over
what comes after it. In both, its rows ask as usual. The overlay should ask
after them, to take what they left, so that a press on its padding stops
there:

```csharp
SelectScope select = Select.Begin(runtime, "fruit", current);
if (select.Open)
{
    foreach (var (id, label) in fruits)
        if (runtime.SelectItem(id, label, selected: id == chosen).Clicked) { chosen = id; select.Close(); }
}
select.End();
```

`Select.Begin` and `End` do all of this: the trigger's click opens the list or
closes it, and they acquire the list under the trigger, make it the parent in
scope for the rows, and ask for the list last.

Whether a box is inside a dropdown root is decided **when it asks**, by walking
its parents. So a control in a dropdown root (a `Dialog`, say, or a context
`Menu`) must already be linked under it at the moment it asks. Both forms
work there:

- **Built in place** is always right: build under the dropdown, or under a box
  begun inside it, and every control is linked there as it is built.
- **Built first and moved** would work too, because a component asks inside
  its `Build`, while it is still linked under the parent in scope. Don't:
  build it in place (see *Build each node where it goes*).

What that rules out is asking a box while it is linked **outside** the
dropdown, for example acquiring a box with `BoxFromId` while a parent outside
the dropdown is in scope, then calling `InteractionsFor` before it is pushed
in: at that moment the box is outside the dropdown, and inside the dropdown's
rectangle it gets nothing. Push it in first, or acquire it under the dropdown.
`runtime.OpenToolTip()` is a root too, linked first, before the dropdown roots,
but it claims nothing and covers nothing: the pointer goes through a tooltip.

A press dismisses an open dropdown, local or root, in two ways, both in the
runtime:

- **A box takes it** that is not under the dropdown's root or its anchor. The
  runtime closes the dropdown in `InteractionsFor`, as the box takes the press,
  so the press still reaches the box. Under is the same walk up the parents as
  above, so the trigger's own press leaves the dropdown to the trigger.
- **Nothing takes it.** After the build, a press no box took closes every open
  dropdown but those opened during the build, which came after it.

What is said last in a frame stands. The box that took the press closed the
dropdown before its caller read what it reported, so a caller that opens the
dropdown on that press opens it again: a right press on another row closes a
context menu and opens it there. A dropdown opened in every frame it is built
is never dismissed, which is how `Dialog` stays up. A root that is not begun in
a frame, and not opened in it, closes.

Escape is a key, not a press, so the runtime does not close dropdowns on it.
`Menu` eats an Escape no one has eaten and closes itself; any other dropdown
leaves Escape to the app.

### Keys

Keys are not claimed or asked for. They are the frame's events, read from
`runtime.UnconsumedEvents`, and whoever handles one eats it so nothing after
it sees it. A focused text field eats the keys it takes; what is left is the
app's.

**Focus** is the runtime's: one box at a time, by id. A box that claims
`InteractionKinds.Keyboard` (a text field that takes events) takes it with a
left press, from the next frame; `Interaction.Focused` says so, the same for
every ask in a frame, and `FocusGained` marks the first frame of it. The box
keeps it while it is built and no press lands elsewhere: a press on another
such box moves it, a press anywhere else ends it, and so does the box not being
built. A component that ends an edit itself gives it up: a text field on
Escape (`Cancelled`) and, on a single line, Enter (`Submitted`).
`runtime.Focus(id)` gives it from code, `""` to none, and `runtime.IsFocused(id)`
reads it before the box is built, for a look such as an input's outline.

The window translates each key down into an intent for the text fields, so
its `Kind` depends on the key: `Navigate` for the arrows, Home and End, Page
Up and Page Down without Ctrl or Alt (and Ctrl+A), `Submit` for Enter, `Edit` for Backspace, Delete, Ctrl+X and Ctrl+V,
`Copy` for Ctrl+C, and `Press` for everything else. A shortcut handler
filters on **`BibUiEvent.IsKeyDown`**, true for all of them, and then reads
`Key`; filtering on `Press` alone never sees ↑, ↓ or Enter.

A key held down repeats at the rate the system asks for: the window sends its
key down again, with **`BibUiEvent.Repeat`** set, and for a printable key the
`Text` again. Every key repeats, so what a held key should do is the app's to
decide: a list moves while ↓ is held, a field deletes while Backspace is, and
a shortcut that should act once skips `ev.Repeat`. (A window that reports
repeats itself, as tests do, sends `WindowEvent.KeyRepeat(key)`.)

A printable key arrives twice: the key down, and a `Text` event with the
character it typed, which is not a key down. A key that gives a field the
keyboard must eat both, or the field, focused by the time the `Text` is read,
types it. The key down comes first in the same frame's events:

```csharp
bool focusedNow = false;
foreach (var ev in runtime.UnconsumedEvents)
{
    if (ev is { Kind: BibUiEventKind.Text, Char: '/' } && focusedNow) { ev.Eat(); continue; }
    if (!ev.IsKeyDown || runtime.IsFocused("search")) continue;
    switch (ev.Key)
    {
        case Key.Slash: runtime.Focus("search"); focusedNow = true; ev.Eat(); break;
        case Key.Down:  MoveSelection(+1); ev.Eat(); break;
        case Key.Enter: Open(); ev.Eat(); break;
    }
}
```

## Hot, active and animation

A retained box that claims a press carries two eased values:

- **`HotT`** goes towards 1 while the pointer is over the box and towards 0
  when it leaves. It moves at `theme.Motion.Hover`.
- **`ActiveT`** jumps to 1 on a press, because a press that fades in under the
  finger feels slow, and eases back to 0 on release.

Both are written only by an ask. A box that claims nothing, or never calls
`InteractionsFor`, stays cold however long the pointer rests on it. Reading
`HotT` is how a component opts in to a hover look:

```csharp
Box chip = runtime.BoxFromId("chip", InteractionKinds.LeftPress);
runtime.InteractionsFor(chip);
chip.Sized(Size.Px(80f), Size.Px(28f));
chip.Style.CornerRadius = 14f;
chip.Style.BackgroundColor = UiColor.Accent.WithAlpha(0.15f + 0.25f * chip.HotT - 0.1f * chip.ActiveT);
```

The `Style` treatments do the same without arithmetic. `HoverBackgroundColor`
and `DrawFlags.HotEffects` / `ActiveEffects` are blended by `HotT` and
`ActiveT` when the box is painted.

For anything else that should glide, `runtime.Animate(id, property, target)`
returns where the value has got to on its way to `target`:

```csharp
float open = runtime.Animate("sidebar", "width", sidebarOpen ? 1f : 0f);
Box sidebar = runtime.Box().Sized(Size.Px(48f + 192f * open), Size.Fill);
```

- The first time a value is asked for, it starts at its target, so a screen
  does not slide into place on the frame it first appears.
- Speed is in halvings per second: the value closes half of the remaining gap
  every `1/speed` seconds, at any frame rate. It defaults to
  `theme.Motion.Default`, and a theme with `Motion.Easing = MotionEasing.None`
  (reduced motion) makes every value arrive in one step.
- While anything is still moving, the runtime keeps asking for frames, and
  the loop keeps drawing them, one a refresh of the window's display: each
  steps animations by `runtime.Dt`, one frame at that refresh rate. When
  everything has arrived, the loop goes idle.
- A value nobody asks for in a frame stops moving, and is forgotten soon after.

### Transitions, presence and transforms

Exponential approach suits a hover. For motion with a start and an end, give
`Animate` a `Transition`:

```csharp
// A fixed time along a named curve; a spring that keeps its speed when retargeted.
float slide = runtime.Animate("view", "x", target, Transition.Timed(0.22f, Easing.Emphasized));
Vector2 bar = runtime.Animate("selection", "at", new Vector2(0f, row * 32f), Transition.OnSpring(Spring.Snappy));

// A colour crossfaded in Oklab (a theme token follows a theme swap).
UiColor bg = runtime.AnimateColor(id, "bg", selected ? UiColor.Accent : UiColor.SurfaceRaised);
```

`Easing` has the CSS and Material curves (`EaseOut`, `Standard`,
`Emphasized`, …) or any `cubic-bezier`; `Spring.FromResponse(seconds,
dampingRatio)` makes a spring by feel. `Transition.Delay` holds a value still
before it moves, counted again from every new target.

Something that has to stay on screen while it leaves asks `Presence` every
frame, present or not, and builds while it is `Mounted`:

```csharp
var palette = runtime.Presence("palette", state.PaletteOpen);
if (palette.Mounted)
{
    Box panel = BuildPalette();
    PresenceStyle.FadeDown(16f).ApplyTo(panel.Style, palette.Progress);
}
```

`PresenceList` does the same for the rows of a list: removed rows stay, in
place and with their item, while they collapse, and added rows can stagger in.
`CollapseBox` gives a row the height its presence says:

```csharp
foreach (var row in runtime.PresenceList("inbox", messages, m => m.Id, stagger: 0.02f))
{
    Box holder = runtime.CollapseBox("row-" + row.Key, row.Progress).Sized(Size.Fill);
    runtime.BeginParent(holder);
    BuildRow(row.Item, interactive: !row.Exiting);
    runtime.EndParent(holder);
}
```

`Style.Translate`, `Scale`, `Rotate` and `TransformOrigin` move a node and
its subtree when it is painted, not when it is laid out, so nothing around it
moves; the pointer finds it where it is drawn. `runtime.SetTheme(theme,
transition)` crossfades every colour from the old theme to the new one.

`runtime.ReducedMotion` (or `BIBUI_REDUCED_MOTION=1`) makes all of it, hover
and the renderer's own eased values included, arrive in one step.

If your own state changes outside a build (a timer, a network reply), call
`runtime.RequestFrame()`. It is safe from any thread, and it wakes a window
that is waiting for input, through the `Wake` hook of the window's `OSWindow`.
Call `RequestFrame`, never `Wake` itself: `Wake` is the one `OSWindow` hook
that may be called from any thread, and only `RequestFrame` calls it.

`runtime.OS` is that `OSWindow`: the window's OS layer, its clipboard, pointer
shape and wake as hooks the platform filled in when it opened the window
(`runtime.OS = window.OS`, which a `Bibui.App` package does for you). Your
code may call it too, to copy text from a button
(`runtime.OS.SetClipboardText?.Invoke(text)`). A hook a host cannot provide is
null, and a runtime with no window has none.

A paste is an `Edit` event with the `Paste` flag, and its `Source` is
`DataSource.Clipboard`. It goes to what has focus: a focused text field takes
it, and inserts the text when text was offered. A paste nothing takes reaches
the app, which asks what was offered and fetches what it wants itself:

```csharp
foreach (var ev in runtime.UnconsumedEvents)
{
    if (ev.Kind != BibUiEventKind.Edit || (ev.Flags & TextActionFlags.Paste) == 0) continue;
    ReadOnlySpan<string> types = BibUiEvent.MimeTypesFromEvent(runtime.OS, ev);
    if (types.Contains("image/png")) { AttachPastedPicture(); ev.Eat(); }
}
```

A box that takes data claims `InteractionKinds.Paste` instead, and gets the
paste as `Interaction.Pasted`: Ctrl+V while it has focus, and a drop from
another app while it is hot. A drop is the same paste with `Source` set to
`DataSource.Drop`; its `PasteData` is the `text/uri-list` when one is offered
(`UriList.PathsFromText` makes it paths), else its text. While such a drag is
over the window, `runtime.Dragging` is true and only boxes that claim `Paste`
go hot, so a box under the drag can show whether it takes what is offered:

```csharp
Box box = runtime.BoxFromId("drop", InteractionKinds.Keyboard | InteractionKinds.Paste);
Interaction i = runtime.InteractionsFor(box);
bool target = i.Hovering && runtime.Dragging;   // light up, from OS.GetDropTypes
if (i.Pasted.Source != DataSource.None) Attach(UriList.PathsFromText(i.Pasted.PasteData));
```

## Components are functions

A component is a plain static function. It composes boxes and returns a
`BibuiWidget`: the node to place, plus the `Interaction` the caller acts on.
There is no component base class, no renderer per component, and no callback:

```csharp
public static class Chip
{
    public static BibuiWidget Build(BibuiRuntime runtime, string id, ReadOnlySpan<char> label, bool selected)
    {
        Box chip = runtime.BoxFromId(id, InteractionKinds.LeftPress);
        Interaction interaction = runtime.InteractionsFor(chip);

        chip.ChildLayoutAxis = LayoutAxis.X;
        chip.SizeX = chip.SizeY = SemanticSize.ChildrenSum();
        chip.Style.Padding = EdgeInsets.Symmetric(horizontal: 12f, vertical: runtime.Theme.Density.Of(4f));
        chip.Style.CornerRadius = runtime.Theme.Radii.Full;
        chip.Style.BorderWidth = runtime.Theme.Borders.Width;
        chip.Style.BorderColor = selected ? UiColor.Accent : UiColor.Border;
        chip.Style.BackgroundColor = selected ? UiColor.Accent.WithAlpha(0.15f) : (UiColor?)null;
        chip.Style.HoverBackgroundColor = UiColor.SurfaceRaisedHover;

        runtime.BeginParent(chip);
        runtime.Text(label, ComponentSize.Sm, selected ? TextColor.Accent : TextColor.Primary);
        runtime.EndParent(chip);

        return new BibuiWidget(chip, interaction);
    }
}
```

The rules that make components compose:

- **The component owns no state and does not write the caller's.** It takes
  the value to draw and reports what happened. The caller applies it to its own
  state:

  ```csharp
  var chip = Chip.Build(runtime, "only-unread", onlyUnreadLabel, onlyUnread);
  if (chip.Clicked) onlyUnread = !onlyUnread;
  ```

  Anything that has to survive between frames lives on a retained box (`HotT`,
  `ActiveT`, `Rect`) or in `runtime.Animate`, not in the component.
- **Take the value to draw, not the state to interpret.** A `bool` can only
  put a switch's knob at one end. Where a component animates, it eases the
  value itself (as `Switch` does with `runtime.Animate`) or takes an eased
  0..1 from the caller.
- **No theme parameter.** Colours are tokens such as `UiColor.Accent`, resolved
  against the live theme when the frame is painted. Numbers the build needs
  (border widths, density, motion speeds) are read from `runtime.Theme`. See
  [Theming](theming.md).
- **Claim at the door.** Pass the claims to `BoxFromId`, and pass
  `InteractionKinds.Disabled` (not `None`) when the component is disabled.

`BibuiWidget` converts to `UiNode` wherever a node is expected.

`Button`, `Switch`, `Checkbox`, `Slider`, `Select` and the rest of the built-in
components are written exactly this way. Their source is the best reference
for writing your own.

## Text is UTF-16

bibui holds, measures and draws text as .NET's own chars (UTF-16). UTF-8 only
appears where bytes leave or enter the process: the clipboard, the Wayland
protocol and files.

- `runtime.Text(ReadOnlySpan<char> text, ...)` shows a text, and a component
  label is a `ReadOnlySpan<char>`. A `string` converts to it, so
  `runtime.Text("Save")` and `runtime.Button("save", "Save")` just work.
- The text is **copied** into the node, so it may change as soon as the call
  returns. A literal costs nothing, since literals are made once. To show a
  number without making a string each frame, format it into a stack buffer:
  `Span<char> buf = stackalloc char[16]; count.TryFormat(buf, out int n); runtime.Text(buf[..n]);`
- A `BibuiStr` is a growable char buffer for text the user edits: a text
  field edits one in place, with a `TextEditState` for the caret and
  selection. Both belong to the caller.
- Offsets into text (a caret, a selection, a wrapped line's range) count chars.
  A character such as 👍🏽 can be several chars; the caret steps over it whole.

```csharp
static class Labels
{
    public const string Save = "Save";
    public const string Cancel = "Cancel";
}
```

Use `runtime.BeginFontSize(...)` … `EndFontSize()` and
`runtime.BeginFontFace(...)` … `EndFontFace()` to set the size, family and
weight for every text built between them.

## Painting

The painter draws the laid-out tree depth first, a parent before its children
and siblings last to first, so a child is drawn over its parent and an earlier
sibling over a later one: the order boxes ask in (see *Ask order is
z-order*). Dropdown roots and the tooltip are linked first, so they are drawn
last. For each box it draws the
shadow, background, border and children, clipped where the box claims `Clip`.
It resolves colour tokens against the current theme as it goes.

The painter only reads nodes. It never sizes or moves one, and it writes
nothing back for the next frame. So the picture is a pure function of the tree
and the theme. Given the same tree, theme, window size and scale, a
frame is the same image, byte for byte, every time.

### Custom drawing

A box can paint itself: set `Box.Draw` to a callback, and the painter calls it
with the box and a `DrawContext` after the box's decoration and children. The
callback draws in the box's own space: (0,0) is the box's top-left, and
anything drawn outside the box is clipped, unless the box's style asks for
`DrawFlags.Unclipped`: then its ink may reach past the box, as a glow or a
highlight padded around a word does, and only a box that claims `Clip` (it or
an ancestor) cuts it. Layout and hit-testing still take the box's rect. A clip, transform or opacity the
callback leaves pushed is popped after it, and so is a paint. `Draw` is build state like any other. Set it on the box the build
acquired, retained or pooled. The next `BoxFromId` or `Box()` clears it, so a
box draws only for as long as its build keeps setting the callback. A chart
that must know when it is hovered draws on its own retained box:

```csharp
Box chart = runtime.BoxFromId("chart", InteractionKinds.LeftPress);
Interaction i = runtime.InteractionsFor(chart);
chart.Sized(Size.Fill, Size.Fill);
chart.Draw = (box, ctx) =>
{
    var r = ctx.Logical;                          // the box's rect, logical px, at (0,0)
    Rgba line = ctx.Resolve(UiColor.Accent);      // a token, resolved at paint
    ctx.DrawPolyline(Points(r), line, 2f);
    float x = i.X - box.Rect.X;                   // the pointer is in surface px
    if (i.Hovering) ctx.DrawEdge(x, r.Top, x, r.Bottom, 1f, ctx.Resolve(UiColor.Border), dashed: true);
};
```

Resolve colours in the callback with `ctx.Resolve(UiColor)`, not while
building. `ctx.Theme` is the theme the frame is painted in, the same one the
painter resolves every built-in node against, so a callback follows a theme
that changed between build and paint, and `WithAlpha` applies as it does to a
`Style` colour. Everything a callback draws is recorded into the same
`DrawList` as the built-in nodes, so a renderer draws it like any other
paint.

The draw context knows textures, not renderers. A callback that draws an image
uses a `TextureHandle` made on the renderer the app chose
(`skia.CreateTexture(format, kind, width, height, pixels)`, or the same call on
`ManagedRenderer`); the app keeps a reference to that renderer, and the
callback draws the handle with `ctx.DrawTexture`.

- **The format** says what the pixels are: `RGBA8` or `BGRA8` (straight
  alpha), `R8` (one grey channel, as a camera's NIR frame), `RG8` (two
  channels) or `A8` (coverage). Each draws with a default look, so any texture
  drawn plainly shows: R8 grey, A8 white coverage, RG8 as red and green, RGBA8
  and BGRA8 as they are.
- **The kind** says how often the pixels change. A `Static` texture is made
  once, and an update to it is ignored. A `Stream` texture keeps its size and
  format, and `UpdateTexture` overwrites its pixels in place: on the GPU, one
  texture that each video frame is uploaded into, with no new image per frame.
- Pixel rows may be padded, as a video decoder's are: pass their stride as
  `rowBytes`.
- Textures are made, updated and released on the thread that draws.

### Pictures

A picture from a file or the clipboard becomes a texture in two steps: decode it
to an `RgbaImage` (`Bibui.Core.Imaging`: straight 8-bit RGBA, rows `Stride`
apart), then make an `RGBA8` texture of its pixels. PNG is in `Bibui.Core`;
JPEG, WebP and `Images.Decode` are in the `Bibui.Imaging` package.

```csharp
using Bibui.Core.Imaging;   // RgbaImage, Png
using Bibui.Imaging;        // Images, Jpeg, WebP

RgbaImage? image = Images.Decode(bytes);          // PNG, JPEG or WebP; null if not
if (image is not null)
    picture = renderer.CreateTexture(TextureFormat.RGBA8, TextureKind.Static,
        image.Width, image.Height, image.Pixels, image.Stride);
// in a Draw callback: ctx.DrawTexture(picture, ctx.Logical);
```

`Images.Decode` reads the format from the first bytes and answers null for
anything it cannot decode (an unknown format, a corrupt or truncated file, a
missing library) rather than throwing, so bytes a person pasted or attached can
go straight to it. `Images.FormatOf` says which format the bytes are, and each
format's own class decodes it alone and throws to say why it could not:

- **`Png`** decodes and encodes in managed code, every form PNG defines.
- **`Jpeg`** decodes through the system's libjpeg-turbo (`libturbojpeg.so.0`):
  baseline and progressive, grey and CMYK. It honours the EXIF orientation, so a
  phone photo comes back upright, at its upright size.
- **`WebP`** decodes through the system's libwebp (`libwebp.so.7`): lossy,
  lossless, and either with alpha. An animated WebP is refused.

The two libraries are on every desktop Linux, and are loaded the first time a
picture of their kind is decoded, not at start-up: without one, an app runs, PNG
still decodes, and `Jpeg.IsAvailable` or `WebP.IsAvailable` is false. None of
the decoders applies colour management: an ICC profile or `gAMA` is ignored, as
the Skia backend's decode ignores it, so a picture draws the same on either.

## Hosts and renderers

The runtime is independent of the window and of the rasterizer. It holds no
raster backend: each frame it records a `DrawList`, and a renderer that the
owner of the loop chose draws that list. Two pieces connect it to the outside:

- A **window** (`SilkWindow`, `WaylandWindow`, `BrowserWindow`) owns the native
  window, the event pump, the framebuffer, presenting, the clipboard and the
  cursor. It knows nothing of any renderer, and nothing of the runtime: each
  frame it hands the runtime data, `window.Frame` (a `WindowFrame`: size,
  scale, refresh rate) and its events, and waits for input when there is
  nothing to draw. On Wayland the compositor's frame callback paces an
  animation; on Silk each frame sleeps out its time at the refresh rate. A
  window offers a target to draw into: on Silk, `SilkGl.Target(window)`, the GL framebuffer of a window
  opened with `SilkGl.Options`; on Wayland, `window.Gl`, the window's GL
  framebuffer on its EGL context; in the browser, `window.Cpu`, memory the
  window presents. On a GL target, a renderer that draws on the CPU draws
  into a `GlCpuFramebuffer`'s memory, shown on the framebuffer as one texture.
- A **renderer** draws a `DrawList`: clipping, transforms, shapes, paths,
  textures and glyphs. Bound to a window's target, `renderer.Draw(runtime.DrawList)`
  draws there: `new SkiaGlRenderer(gl)`, `new SkiaCpuRenderer(shown.Cpu)`
  or `new ManagedRenderer(shown.Cpu)`. Unbound, `SkiaCpuRenderer` draws into an
  `SKSurface` or into `RasterPixels` (BGRA8888 premultiplied memory the caller
  owns), and `ManagedRenderer` into `RasterPixels`. Each also makes the
  textures its lists draw. There is no default: you construct the one you
  want, and bibui does no discovery and no reflection. Code that draws into
  memory it owns (`FramePixels`, `BibuiPage`, the test server) takes a
  `DrawToPixels`, a `void (DrawList list, RasterPixels target)` delegate, and
  a renderer's `Draw` method group converts to it.

A `Bibui.App` package is one window and one renderer put together, with the
loop's calls (`app.WaitForFrame()`, `app.Present()`): what an app normally
runs on. [Bibui.App packages](app-packages.md) lists them, and shows the loop
written out by hand for an app that combines the pieces itself. The browser is
the one host whose loop the app does not own: see [bibui in the
browser](browser.md).

A Silk window only ever shows what is drawn into its GL framebuffer. A renderer
that draws on the CPU draws into memory that `GlCpuFramebuffer` (package
`Bibui.Gl`) shows there: each frame it uploads the memory into a texture and
blits it onto the framebuffer, in a GPU renderer's place. `Bibui.App.SilkSkiaCpu`
and `SilkManaged` draw this way. `SkiaGlRenderer.ForGl` answers null where
Skia cannot drive the GL context; falling back to the CPU is the app's choice.

Every renderer has the same texture and draw calls (`CreateTexture`,
`UpdateTexture`, `ReleaseTexture`, `Draw`), and build code never sees the
renderer, so an app names its renderer in one place and swapping it is that
line and the setup:

```csharp
global using Renderer = Bibui.Raster.Skia.SkiaGlRenderer;   // or Bibui.Raster.Managed.Backend.ManagedRenderer
```

Textures belong to the renderer that made them: a renderer swapped while the
app runs makes its textures again.

**Whole frames.** Every renderer draws each frame whole. The managed
rasterizer's damage tracking, which rasterised only what changed, was removed
with the managed renderer marked obsolete (#164); damage tracking is to be
redone for the GL renderer.

A headless program (tests, a command-line tool that writes PNGs) needs no window
at all. It builds between `runtime.BeginBuild(window)`, on a `WindowFrame` of its
own, and `runtime.EndBuild()`, and draws `runtime.DrawList` into its own buffer,
as in [The frame](#the-frame-build-layout-paint).

Every bibui library is Native AOT compatible: no reflection-based
serialization, no runtime code generation, no discovery. Which windows and
renderers publish with it is in [Publishing with Native AOT](aot.md).

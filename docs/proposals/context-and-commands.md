# Open: what is still to look into

What is decided and built is gone from here: commands run in a context (`Model<TCtx>`, `Context.DependsOn`, rows
pushing `OpInfo.Cmd`) is in this branch. What follows is only what is still open, a section each.

## 1. The model's shape: what is declared, and what is there

**Today.** A node set declares where each kind sits: `[In(typeof(Parent), Many = true)]` on the kind, which cmdgen
writes as a child parameter of the parent (`[Many] Panel Panel`), so a record holds only its fields. `[In]` may now
repeat (uncommitted, in this branch: `InAttribute` allows many, cmdgen reads each), so a kind sits under more than one
parent. simple-case-viewer's model nests as its screen does, each its own kind: root, its pages (the back stack),
a page's panels (its tiles: layout), a panel's views (what it shows: a stack, the last shown).

The store itself needs none of it: any node can be made under any node (`PanelId.New(t, parent)`). The declarations are
what generic readers of the tree go by:

- **the model as JSON** (`ModelJson.cs`: `get`, `get --outline`, save and load) writes a node's fields and its
  *declared* children; a child of a kind not declared under its parent is in the store and never written;
- **expressions** (`ModelEval.cs`): a node's declared children are its members, typed (`page.panel[0].shows`), the
  types built once from the declarations;
- **the schema** an agent reads (`schema`): which kinds sit under which, one or many.

**To look into.**

1. **Walk the tree that is there.** The outline and the model's JSON write a node's actual children (grouped by kind),
   not its kind's declared keys: the store is the truth, and an app builds what tree it likes. Declarations become
   descriptions (the schema, typed members), not what decides what is seen. Expressions reach an undeclared child
   generically, by its kind at run time.
2. **What the outline tells about the screen.** It gives the model's facts (a panel's `shows`, as text); not what is
   shown: which page is visible, what an expression evaluated to (a table of 122 rows; a bitmap 960 × 540, made or
   being made). The port's `text` command ("the app as text, drawn through its lenses") is where that belongs: an app
   answers it with what is on screen, through the lenses that draw it.
3. **A row's commands by where a node is.** `[Row]` is per kind, and offered by what the context holds, not by whether
   the command would do anything: a page's first offers back, a panel's first view offers pop, and neither does
   anything there.
4. **Eval as a built-in command.** `bp eval <expr>` sends a command named `eval`, which each app declares and answers
   itself (the board's `BoardCmd.Eval`, simple-case-viewer's `AppCmd.Eval`: `[ReadsOnly]`, `push.Output(
   TextView.Answer(expr, eval, text))`). Every app with a model wants it the same way: the library's, beside `node.set`,
   given the evaluator and the text drawers when the session is opened.

## 2. cmdgen: what to take out of it

**Found.** simple-case-viewer's blob store was built three times. Twice, the store was bent so that cmdgen could read it:

- **As Places.** These were `[Place]`, `[PlaceGen]`, the generated readers per type, `XFields` and `XFromAddress`.
  - Private fields only so that cmdgen would not read them.
  - A list read only through an indexer.
  - Names put on the arena to fit a record.
  - A value made from code by evaluating the text `blob("<key>")`, because the Place's handle is a local of the
    generated `Add`.
  - A shape named after its element (`long[]`), so no type rule could match it.
  - `CMDGEN22` on fields the store means to keep.
- **As types built at run time over byte offsets.** These went around cmdgen, but rebuilt a debugger's memory model,
  one level below the data the store already has.

The third shape works. It is the model's shape: `BlobStore` and `Blobs.*` know nothing of the evaluator, and
`BlobEval.cs` (about 140 lines, written by hand) is the evaluator's view of the store:

- **A value** is its store in `Holder`, its node's key in `At` and `Id`.
- **Its types** are four (`npz`, `npz_arrays`, `array`, `shape`). Each hook is an ask of the store, and each member
  reads a node field named by `nameof`.
- **Its functions** (`blob`, `npz`, `range`, `unorm8`) each call an ask.

That is `ModelStore` / `ModelEval`, and rad's artifact cache plus a space kind and its access functions (`file`'s are
written by hand too). The store got simpler once nothing outside it shaped it.

**To consider: removing from cmdgen what reads a layer's data.**

1. **Places**, and what they bring:
   - `[Place]` and `[PlaceGen]`;
   - the generated `XPlaces` (names, `Add`);
   - the per-type readers `XEval` (`Read(d, path)`) for every record reachable from a Place's data;
   - `XFields`;
   - `PlaceObjects.XFromAddress`.

   With them goes the reading of arbitrary app types as eval types: a list recognised by `Length` and an `int`
   indexer, records by their fields, and `CMDGEN22` warnings for what it cannot read. A layer is reached the way the
   blob store is: its own small eval file, its types' hooks calling its asks.
2. **What stays in cmdgen:** what it is good at, declarations the library itself interprets:
   - the model (`[NodeSet]`, kinds, `[In]`, `[Row]`);
   - commands (`[CommandSet]`, `Context.DependsOn`);
   - lenses (`[LensSet]`);
   - enums as typed values.
3. **In bibui** (`Places.cs`, `Addresses`): what only Places use goes with them. What the model still needs stays.
   The model is one Place, `model`, and it uses addresses for view state and `node.set`. To check: whether a layer's
   values need an address for anything; the UI keys per-value view state on one.
4. **Who uses Places today:**
   - simple-case-viewer's cases (`cases`, `case(id)`, `CaseService.cs`), and the type rules reading
     `CaseFromAddress` and `DataFileRefFields`;
   - the board sample's `vessels(...)` (`Vessels.cs`);
   - the commands tests.

   Each would move to an eval file of its own, as the blob store did, before Places go.
5. **Where a hook finds its layer.** The blob store's values carry the store in `Holder`, because bibui's context
   does not know an app's layers. `ModelEval` reads the model from the context instead (`Eval.Current`). To decide:
   whether the context should carry an app's layers too (`ctx.Layers`), so no value holds its layer, or whether
   `Holder` is the way.

## 3. The expression language: what it is for

A panel's `Shows` is an expression: data in the model (logged, replayed, read and written by an agent), composed at
run time (`bitmap(unorm8(range(blob(sha).arrays[2], 0, 1)), 960, 540, R8)`), generic drawing by shape (`table`,
`fields`, `columns`), and identity (a made node's key from what made it). The same could be typed records: a union for
what a panel shows, a recipe tree for what makes bytes, a dictionary of drawers by C# type, logged as JSON. That keeps
compile-time types and loses run-time composition by an agent, and the generic drawing by shape.

**To decide:** where the expression language earns its keep (generic views by shape, an agent composing views, paths
into a layer's data) and where a typed record says it straighter (the bytes pipeline); and whether section 1's and 2's
limits are the language's or cmdgen's. Section 2's blob store suggests cmdgen's: written as the model is, a layer's
data composes in an expression (`bitmap(unorm8(range(npz(sha).arrays["input_W1"], 0, 1)), a.shape[1], a.shape[0],
R8)`) with no workaround.

## 4. Generations: what each part of the history is for

What the model keeps today, and what for:

| Kept | Cost | Read by |
|---|---|---|
| The clock: `Gen`, and `Changes` per write | a counter | caches and places, `Run` knowing a command changed something |
| The command log: a ring of 256 `LogEntry` | an entry per command | `bp log` |
| Row versions: a ring of `History = 8` per row | 8 × the row's size per row, always | the change output (`FromIdAt`) |
| Tree edits since the log's oldest generation | an entry per node made, moved or released | the change output |

Knowing that something changed needs only the clock and a row's last-written generation. Telling the port what a
command changed needs the state as it was until its answer is written: a few generations, while a client is connected.
Replay needs every command from a known state, with its context: a recorder writing to a file, not a ring. Concurrency
does not need history (workers get keys and requests, not the model). Undo is not built, and needs its own design.

**Proposed:** always on, the clock and a row's last-written generation; opt in (the port, while a client is
connected), the change history, kept back only to the oldest unanswered command; opt in, the command log sized for
`bp log`, and replay as a recorder of its own.

## 5. View rules out of bibui

Decided: a value is seen through three constructs, no more. A **type rule** (how a value of a type is drawn: the UI,
`UIView.TypeRules`, by cmdgen's `EvalTypeNames`); a **view lens** (a way of looking, named in an expression, drawn by
its drawer: `grid`, `table`, `bitmap`); a **data lens** (said about a value, no drawing: `columns`). A per-node look is
a lens expression where the node is shown. How a value is drawn: its lenses (the first with a drawer), its type's rule,
its shape (`UIView.DrawerOf`). Built (uncommitted): `UIView.TypeRules`, `DrawerOf`, `EvalTypeNames`, plain enums as
typed values.

To do:

1. **The board sample**: `[ViewRule("rows(it, it.title, it.picked)")]` on `Case` becomes a type rule or a lens in the
   panel's expression; `[ViewRule("pick(…)")]` on `Picked` becomes the field's type rule. `FillViewRulesFromModel`
   goes.
2. **The evaluator** (`Eval.cs`): `EvalContext.ViewRules`, `NodeViewRules` and `Eval.View` go.
3. **The model** (`Schema.cs`, `ModelStore.cs`, `ModelEval.cs`, `Model.cs`): the `ViewRules`/`ViewRule` kinds and
   `SetViewRuleForType` go, and with them the built-in command `view_rule.set` (`BuiltinCmd.ViewRule_Set`): the
   library's built-ins are `node.set` (and `eval`, section 1.4).
4. **cmdgen**: `[ViewRule]` and the rules it seeds a tree with go.
5. **The test port**: `ViewRuleType`'s schema entry goes.
6. **The docs and the CHANGELOG**: view rules replaced by type rules and lens expressions, a breaking change.
7. **Type rules as text**: a type rule gives a value's text as well as its drawing, and `TextView` (`model.get`,
   `eval`, `model.text`) uses it, so an agent reads what a person sees (`945.3 kB`, not `968020`).

8. **The docs: draw the model by walking it, as rad does.** *(Reversed: this item first said to draw the model through
   type rules, one per kind. Rad does not, and neither does simple-case-viewer now.)* Rad's window frame walks its
   config tree by hand (the panel tree, each panel's tabs), and only at a tab does a rule come in: the tab's expression
   is evaluated and drawn by the view rule its name picks (`rd_view_ui`, `raddbg_core.c:1640`). simple-case-viewer
   does the same (`UI/ModelView.cs`, `UI/Tiles.cs`):
   - The frame calls `ModelView.Draw(root)`; root draws its page, a page its header and its panels tiled, a panel its
     header and its view. Plain code, no lookup, no evaluation: the model's kinds are known, each drawn by its own
     code. The code that owns a context field sets it: the panel's sets `Panel`, the view's `View`.
   - A view holding a player is drawn by the player's code; any other view's `Shows` is evaluated and the value drawn
     by what draws it (its lens, its type's rule, its shape).

   bibui's guide should teach this walk as *the* way an app draws its model, and the board sample's hand-written walk
   is the example, not one to move off. Model nodes are reached by the evaluator only where an expression names one
   (`$11.title`): `ModelEval` is outside the drawing path.

## 6. Data lenses: what rad's are, and maps over an array's numbers

**Found: what a data lens is in rad** (`eval/eval_types.c`: `slice`, `array`, `list`, `sequence`, `rows`, `omit`). A
lens is a type made from a type: its name, its arguments as expressions, and the type it shows. It has up to four hooks:

1. **`irext`: worked out once per application, cached with the evaluation.**
   - `slice` finds its base pointer, end pointer and count members.
   - `list` gathers its nodes' offsets into an artifact (`ac_artifact_from_key`), keyed by its inputs and made by a
     worker. The artifact holds the offsets, not the nodes.
2. **`access`: a step (`x[i]`, `x.m`) turned into evaluator code.** `slice`'s `x[i]` is `read(base) + i · size`, built
   from `RDI_EvalOp_Mul`/`Add`. Nothing is read until the generic interpreter runs it. IR computes values as well as
   addresses.
3. **`expand info`: how many children.** `slice`'s count is itself an expression: `$.count`, or `raw($.end) -
   raw($.base)`.
4. **`expand range`: the children, only for the indices asked for** (the rows in view). Each child is an expression
   over its parent, never a copy:
   - `array`/`slice`/`list`: `$[i]`;
   - `omit`: `$.m`;
   - `rows`: its arguments;
   - `sequence`: the literal `i`, numbers with no memory under them.

So a lens rewrites expressions, every value is computed lazily for what is in view, and the computing is done by one
generic interpreter, not by the lenses. **Reading in bulk is not a lens's.** The bitmap view reads a byte range as it
is: `rd_key_from_eval_space_range`, then the bytes by hash, then a texture cached by (data hash, w, h, fmt). Its formats
include floats (`R16`, `R32`, `RGBA32`, `render_core.mdesk:8`), so no CPU pass turns numbers into bytes; the GPU does.

**Tried in simple-case-viewer, and set aside.** These approaches each worked; each cost machinery for one gap,
bibui's textures being only 8-bit:

- **`range`/`unorm8` as functions making arrays** (`blob-store`, committed): a node per step, so three arrays alive for
  one picture.
- **Run-time array types over byte offsets** (`experiment/constructed-types`).
- **Map lenses realised by the reader in one pass** (`spike/lens-maps`): a table of maps, a chain gathered from the
  lens types, then the chain folded to one multiply-add (`Affine`). Folding plus a plain generic loop runs 0.8 ns an
  element, 8× the chain's; `Vector<float>` runs 0.15 ns. But `heat` (one number to four bytes) does not fold, and the
  machinery only exists for a CPU pass the GPU will take over.

**Plan.** A map lens is defined once, as a scalar function. Two readers use that one function:

- **A few elements, lazily, as rad does:** `range(a, 0, 1)[270][480]`, or a table's rows in view. The lens's `Index`
  hook reads the inner element and maps it. Only what is asked for is read.
- **A whole array, for a picture:** this cannot go element by element through hooks. A hook call passing `Value`s
  costs 50–100 ns, so 50 ms for a 960 × 540 array and over a minute for the 700M-element `mask`. rad never does this:
  its bitmap reads raw bytes and the GPU converts. So until bibui takes float textures:
  1. The realiser walks the lens chain once on the UI thread, with each map's arguments evaluated, into a short list
     of (row, lo, hi).
  2. A worker runs one loop over the array (or a slice of it), calling those functions per element, into a node
     cached by (array key, range of bytes, the list).
  3. The bitmap reads that node.

  There is no interpreter: the list is the program, and the loop runs it.

Data:

```csharp
// The map lenses: each its lens, what it does to one number given its two arguments, and its result's element.
public readonly record struct MapLens(LensFunc Func, Func<double, double, double, double> Apply, ElemType Out);
static readonly MapLens[] Maps = [ new(RangeLens, (v, lo, hi) => (v - lo) / (hi - lo), F32),
                                   new(Unorm8Lens, (v, _, _) => Math.Clamp(v * 255 + 0.5, 0, 255), U8) ];

// A map lens applied: its row, and its arguments evaluated (a worker evaluates no expression).
public struct Applied { public int Map; public double A, B; }
public struct Mapped { public int Count; public InlineArray4<Applied> Steps; }   // outermost first, as met; run from the last
```

A blob value says which data and where in it, kept apart, as rad's space and offset are. Its store is in `Holder`. bibui's
`Value.Id` is four numbers (`ValueId`, an inline array each type encodes as it likes, as rad's space keys are
`u64s[3]`). Into them go:

- `Id[0]`, `Id[1]`: the node's 128-bit key (which data);
- `Id[2]`: the byte offset into the node (where);
- `Id[3]`: the depth, how many dimensions are indexed.

A model node keeps its id in `Id[0]`. The depth is in the value, not the type, so a lensed type stays valid at any
depth: indexing `range(a, 0, 1)` gives `range(a[270], 0, 1)` with the same type.

Methods:

1. **`array` type, `Index`:** below the last dimension, the sub-array (depth + 1, offset + i · stride, C order); at
   it, the element as a number, read from the node's bytes once built (its bytes wanted). `shape`, `elem`, its text
   read from the depth on.
2. **A map lens's `Index`:** the inner type's `Index` on the value. A sub-array comes back with the lens's own type
   kept, and a number comes back mapped by its row's `Apply`, its arguments evaluated in `Eval.Current`.
   `Member`: `elem` is its row's `Out`; anything else is the inner type's.
3. **`DataOf(value, ctx)`, the realiser:**
   - the lens chain to `Mapped` (the rows met, arguments evaluated; other lenses, `bitmap`, passed);
   - the array's node, its bytes wanted, with the value's byte offset and length;
   - no maps: the node, whole arrays only for now; maps: `MappedOf`.
4. **`MappedOf(store, node, depth, offset, mapped)`:** a store node keyed by xxHash128 of (node key, offset, depth,
   each step). Its element is the last row's `Out`; its shape is the slice's. It is made by `Blobs.Make` with
   `MakeMapped`: per element, `v = (double)src[i]`, each step's `Apply` in turn, written as `Out`.
5. **The type rule** for a 2-D array calls `MappedOf` with `[range(0, 1), unorm8]`; the lens path reaches the same
   node.

Later:

- **`heat`:** a row whose result is four bytes, a writer, and a gathered min/max keyed by the array (rad's `list`).
- **Folding** a chain of affine rows into one multiply-add (measured: 8× the step-by-step loop), when it is worth it.
- **The GPU:** float textures in bibui's `TextureFormat`, and the rows as shader steps. The bulk loop goes; the lenses
  and their scalar functions stay.

To drop when this lands: `range`/`unorm8` as store asks on `blob-store` (`RangeOf`, `Unorm8Of`, their loops).

## 7. Spaces: one model for what a value refers to

**Found: how rad says where a value's data is** (`eval/eval_core.h`, `eval/eval_interpret.c:49`,
`raddbg/raddbg_core.c:776`, `:852`, `:1208`). An `E_Eval` is a recipe for reading, not data: a space, a position in
it, and a type (its lenses included). A space is a small plain struct, `E_Space { kind, u64_0, u128 }`, which the eval
layer carries but does not understand. Its kinds are one enum that each layer extends from
`E_SpaceKind_FirstUserDefined`: the eval layer owns `File`, `FileSystem` and `HashStoreKey`, the debugger `Entity`
(process memory, thread registers), the app `MetaCfg`. Two entry points read a space, both a `switch` on the kind,
layer by layer, chained through one hook (`space_read` in the eval context):

1. **`e_space_read(space, range)`: a few bytes now, for evaluation.** The app's switch takes its own kinds, and its
   `default` falls to the layer below. `File` reads 4 KB chunks from the content store; `HashStoreKey` reads the data of
   the key's current hash.
2. **`rd_key_from_eval_space_range(space, range)`: the key of a range, for views.** `File` → `fs_key_from_path_range`
   (only that range of the file is read), `Entity` → `d_key_from_process_vaddr_range`, `HashStoreKey` → itself. The
   producer behind a key fills the content store asynchronously; a view reads the data by the key's current hash.

Structured data is a space too. `MetaCfg` is the app's settings tree, records of strings, not bytes: the space's id is
a config node and an interned child key (`e_string_from_id(space.u64s[1])`), stepping into a field makes a new space,
and its read case looks the child up through its schema, defaults applied. `e_space_gen(space)` is a space's
generation, which caches compare against. Derived data is an artifact keyed by its input's content and its parameters
(`ac_artifact_from_key`, `disasm.c:377`), each asker saying how long it lives (`.evict_threshold_us`). There is no
registry: one enum, a switch per layer, one hook.

**The problem.** A `Value` says what it refers to in three ways today:

- **Places** (`Places.cs`, `Addresses.cs`): an entry name and a key, interned per generation, a path through a record
  shape cmdgen generates, a reader, one generation per Place. The cases are read so.
- **The model**: a node id in `Id[0]`, its rows read through `ModelEval`'s hooks.
- **The blob store** (simple-case-viewer): a cache entry, `Id = [node key lo, node key hi, offset, depth]`.

Naming a cache entry instead of a source cost simple-case-viewer:

- a value reads as none once its node is evicted, until its expression is evaluated again;
- `flow[f]` is an offset into the array's node, so playing flow reads the whole 1.35 GB array;
- `heat(...)` must make its node while it is evaluated (a value names an existing node), which forced the player's
  scoped `Into`;
- a decoded video frame is no node, so video needed its own frame type, read path and drawing branch.

**Plan: every value names a place in a space; one file names the layers' items, one place reads any space.** Places,
the model, the case service and the blob store's data all become spaces: one way a value refers to its data. Three
roles, as rad's:

- **The value says where:** which space, and the position in it: a byte offset for bytes, a node id or an interned
  path for records. `Holder` is the app (what reads any space), `Id = [kind, space id…, position]`, the depth in
  `At`. The value is the same however the cache comes and goes.
- **The type says what it is:** an array type carries its element and shape (rad's `e_type_key_cons_array`), a record
  type its fields; stepping (`.field`, `[i]`) only moves the position and reads nothing.
- **The space gives the data:** a range's bytes, or a record's field, and nothing else, as rad's `e_space_read`.

1. **The kinds** (`Space(SpaceKind Kind, UInt128 Id)`), each a layer's, each read by that layer in plain numbers (no
   layer knows a value):
   - `Model`: the model; a position is a node id, a read is a field of its row, its gen the model's published one.
   - `Case`: a case's record (the case service); its id the case key (interned), a position an interned path through
     the record; its gen moves when the case's files change (one case, not every case).
   - `Blob`: a case's file, by its sha: its bytes.
   - `NpyArray`: an array of an npz, by the npz's sha and the array's index: a positioned read of the file, through
     an inflated copy for a deflated entry.
   - `Video`: a file decoded at a height: u8, `frames × h × w × 4`; a frame's range is written by the file's one
     decoder straight into the frame's node.

   Spaces are sources only. **Derived data is no space** (slice 1): a transform is in the value's type as lenses, and
   its result is an artifact of reading, keyed by (source range, program), as rad's disassembly is an artifact.
2. **One file names the layers' items** (`LayerEval`, as rad's `raddbg_eval.c`): each layer's items as types with
   hooks that ask the layer about that one item (`npz(sha)`, `video(sha)`, `blob(sha)`, a case, its artifacts), and a
   step into an item's data gives a value in its space, of a type made from what the item says of itself (an npz's
   header entry, a video's probe: rad's `file:"x".data`, `u8[size]` from the file's properties). Bibui's `ModelEval`
   is the model's, the same thing for bibui's own data.
3. **One place reads any space** (`Spaces`): `ReadFrom(value)` takes the range from the value's position and type and
   switches on its kind to the layer's read. Records read a field the same way: a position in a record space, read by
   the switch's `Model` or `Case` case. There is no space header: what a thing is is its type, made when it is named.
4. **The array type** (`ArrayType`) is the evaluator's, not a layer's: element and shape, count, `[i]` by C-order
   strides, an element read through `Spaces`. TODO: it belongs in bibui-commands, as rad's evaluator has its array
   type built in; what bibui needs of an app is the read.
5. **Gens, per space**: the model's with each publish; a case's when its files change; files, npz arrays and videos
   never change (0); a space that changes (a camera) moves its own, and an artifact made from it is keyed by it too.
   Something derived from a value keys on (space, position, gen), which replaces `Addresses.Hash`.
6. **Crossing spaces is a step.** An artifact's `.data` reads its sha and media type in the `Case` space and gives a
   value in the matching byte space (an npz's arrays, a video's frames, else the blob's bytes), as a pointer is
   dereferenced. Blobs are named by their content: a case changing changes which sha is read, never a sha's bytes.
7. **cmdgen** generates the record types (their hooks stepping positions) instead of Place registrations; the registry
   goes, as rad has none.
8. **Views get values.** A view evaluates its expressions to values, once, as rad's views evaluate theirs; the rest
   (stepping a value, reading its bytes, drawing them) is no language.

**Slice 1, done (simple-case-viewer): derived data as lenses, realised on read.** `heat` became a lens beside
`range` and `unorm8`, and composes as written: `heat(range(x, -4, 4), Viridis)`. Evaluating it makes nothing:
`heat(x, …)` is x's value (its location) with a heat-lensed type, so a value only ever names source data, and its type
is the program. `DataOf` walks the lenses into one program (`Mapped`: the map rows, then heat as the writer, a number
taken as 0..1 to one of the colormap's 256 colours) and gets the node keyed by (input range, program), made by a
worker in one pass. Each ask says how long it keeps the node (`KeepUntil`, rad's `evict_threshold_us`): a still 10 s,
a player 1 s. Gone: the player's owned nodes and overwrite (`BlobInto`, `Overwrite`), `HeatOf` and heat's own range
(`lo`, `hi`, its min/max pass: `range`'s job; `range(x)` with no bounds could take x's own, later). Spaces were not
touched: a value still names a node and an offset.

**Slice 2, done: video as a space.** `video(sha)` names a `Video` space; a frame's range is its node, keyed by the
space and the frame, written once by the file's one decoder straight into the node, recycled by the blob store's free
list. Gone: the frame type, `VideoView`, per-view streams, node gens (a node's bytes are fixed for its key).

**Slice 3a, done: one hook file, one read, shapes in types.** `LayerEval` replaced `NpzEval`/`VideoEval`; `video(sha)`
is an item (`fps`, `width`, `height`, `frames`); array types are interned by (family, element, shape); `Spaces.ReadFrom`
replaced the space headers and the blob store's hook delegates. The eval side lives in `Eval/`, the layers know none of it.

Order:

1. **3b: `NpyArray` space**: range reads of npz arrays (stored: in place; deflated: an inflated copy, made once); the
   whole-array read goes.
2. **Cases as a space** (`Case` kind) in simple-case-viewer, beside their Places to compare on the same data: a record
   type per kind of case record, `.data` across; the case service loses its eval knowledge.
3. **The model as a space** (`Model` kind), and **Places out of bibui**: `Places.cs`, `Addresses.cs`, cmdgen's
   registration, the `samples/board` sample and the command tests moved over.

Within the design, still to settle: where the inflated copies live and whether they are bounded, how far ahead a player
asks, the element read's chunk size, and interning a record's path into one number.

## 8. What bibui-commands drops, keeps and gains

The direction, from simple-case-viewer (sections 5 and 7): the model, the UI library and the domain layers know no
eval; one app file hooks the layers' items into the evaluator (`LayerEval`, as rad's `raddbg_eval.c`); one place reads
any space (`Spaces`); the model is walked by hand; a bridge of view rules by name turns evaluated values into UI calls.
Rad cuts it the same way: its `config`, `ui`, `draw`, `demon`, `dbg_info`, `disasm`, `content`, `file_stream` and `text`
layers use no eval; `eval`, `raddbg_eval.c`, `eval_visualization` and the views are the bridge (the one exception,
`dbg_engine`, evaluates breakpoint conditions and reads its own spaces). Measured against that, the library (about
4,700 lines across `bibui-commands` and `bibui-views`):

**Drops**

| What | Lines | Why |
|---|---|---|
| `Places.cs`, `Addresses.cs` | 382 | replaced by spaces and the app's one hook file (section 7, slices for cases and the model) |
| cmdgen's Place registration and its `*FromAddress` readers | generated | a value's space replaces walking an address back to the layer's C# object |
| `Value.Address` and the evaluator's address handling (`ValueAt` and the address steps in `Eval.cs`) | part of `Eval.cs` | only Places use it; a value's `Id` names its space |
| `ModelEval.AddMember` | uncommitted | added for a player's computed members, which are gone: a player's `Shows` is evaluated with `it` |
| type rules for model kinds, and the guidance to draw the model through them | doc | section 5, item 8, reversed: the model is walked by hand |

**Changes**

| What | To |
|---|---|
| `UIView.DrawerOf`: a lens's drawer, else the type's rule, else the shape's | one table of view rules by name, reached by a lens's name or a view's kind, each given the evaluated value and plain settings, as rad's `RD_ViewUIRule` (`raddbg_core.c:5152`, `:1488`) |
| `UIView.TypeRules` (a rule per data type) | open. Rad has none: a type without a lens is drawn as rows and text by `eval_visualization`, anything richer is a lens or a view kind. Likely to go, an artifact's look becoming a view kind or a lens; decided after the bridge has its table |

**Gains**

| What | Why |
|---|---|
| an array type over a space (simple-case-viewer's `Eval/ArrayType.cs`) | rad's evaluator has its array type built in (`e_type_key_cons_array`), bibui's has none, only hooks; an app supplies the read (a space, a range, its bytes) |

**Keeps**

- The language: `ExpParser`, `Eval` (less addresses), `Lenses`.
- The model: `Model`, `ModelStore`, `Tree`, `Schema`, `ModelJson`, `Context`, `ViewState`.
- `ModelEval`: expressions that name model nodes (`$11.title`), outside the drawing path.
- `TextView`: a value as text, what an agent reads.

Order in simple-case-viewer before any of it moves into the library: the player through the bridge (its expressions
and lens arguments evaluated once at the top, plain data below; the commands carry the frame, so the model's command
code calls no evaluator); then the bridge's table, once a second view (the bitmap view) has the player's shape; then
the per-data-type rules; then cases and the model as spaces, and Places out.


## 9. A value's place, and `it` as a stack of parents

**Found, building a lens overview** (simple-case-viewer: `lenses($15.shows)`, a view's expression split into its
lens calls, each argument drawn by its type). The overview kept needing to know what `it` was when an argument is
evaluated: a lens's input for `count(it[0])`, a frame for a player's `shows`, a part for a table's columns. That
knowledge is in whoever binds `it` today, a value set into `EvalContext.DynamicVar` and put back after:

| Where | `it` is | Bound by |
|---|---|---|
| a lens's argument (`count(it[0])`) | what the lens is over | `Lenses.Run` (`Lenses.cs:266`) |
| a table's columns | the part | `TextView` (`:127`), the app's table drawer |
| a player's `shows` | a frame | the app's `PlayerView` (`:51`) |
| a type view (`bitmap(it, …)`) | the value | the app's `UIView.Seen` (`:166`) |
| a pick's labels | the choice | the app's `UIView` (`:330`) |
| `node.set`'s value | the node | `ModelEval.Set` (`:307`) |
| the top of an evaluation | nothing | `TextView` (`:47`) |

An expression with `it` means nothing alone: it means what its binder decides. So it cannot be shown whole, kept,
dropped elsewhere or written back without knowing who would have bound it to what.

**Found: rad's `$` is static** (`eval/eval_core.c:936`, `:970`, `:1079`, `:1134`). `E_ParentKey(key)` pushes an
evaluation key (a cached expression, not a value) on a stack; an expression parsed under it takes its parent's key
into its own identity, and `$` compiles to the parent's expression. So every evaluation has a whole expression
(`e_full_expr_string_from_key`: `$.x` under `foobar` is `foobar.x`) and an identity a cache keys on.

**Decided (2026-12-10), and done** (`9456b23`).

1. **A value carries how it was reached** (`Value.Expr`), as rad's evaluations carry their expression. `Eval.Run`'s
   value carries the expression it ran; a part stepped to by code (`Eval.At`, `Eval.Member`) carries its parent's and
   the step, `of[i]` or `of.name` (rad's `$[i]`, `$.name`), past the lens calls the parent was reached by, so a row of
   `columns(case("x").artifacts, …)` is `case("x").artifacts[2]`. Nothing is derived from a place: no per-space or
   per-type hook gives a value its expression back (`ExprFromValue` and `Eval.ExprOf` are gone). The parts'
   expressions are made once, kept by their parent's node and the step (`EvalContext.Children`), so a steady frame
   makes none, and let go unused after a while. Equality ignores it: two values reached two ways are equal.
2. **`it` is a parameter, named by a stack of parents.** `it` stays: an expression written before the value it is
   for is known (a type view, a table's columns, a per-part argument, a lens argument over its data) needs one, as
   rad needs `$`. What goes is the hidden binding (`EvalContext.DynamicVar`). The evaluation context holds a stack of
   parents, each an expression and its value (evaluated the first time `it` is read under it, with itself popped);
   `it` is the top, and a parent's own `it` the one under it. Whoever evaluates under a value pushes it
   (`Eval.Under`, its `Expr` naming it) and the scope pops it: a lens's input for its arguments, a part for a table's
   columns, the value for a type view, the node for `node.set`; the top of an evaluation pushes none (`Eval.AtTop`).
3. **Fewer `it`s** (not done): `bitmap` takes its width and height from its array's shape when they are left out,
   so the type views lose `count(it[0])` and `count(it)`.

Next: the lens overview evaluates each argument under its lens's input pushed, a per-part one under `of[i]`, and
needs no knowledge of who binds `it`.

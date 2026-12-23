# Contributing to bibui

Thank you for wanting to help. bibui lives at
<https://github.com/Navisurg/bibui>; issues and pull requests go there. This
guide takes you from a clone to a pull request: how to build, how changes
are tested, and what we look for in review. What bibui is, and the rules a
change follows, are in [docs/architecture.md](docs/architecture.md) and
[docs/rules.md](docs/rules.md); read them before you start.

bibui is licensed under the Apache License 2.0 (see `LICENSE`). By sending a
contribution you agree that it is licensed under the same terms, as section 5
of the licence describes. Third-party material bibui includes is listed in
`NOTICE`; if your change adds any (an icon, a font, a palette, code ported
from another project), add it there in the same pull request.

Everyone taking part is expected to follow the code of conduct in
`CODE_OF_CONDUCT.md`. If you have found a security vulnerability, do not
open an issue or pull request for it; report it privately as `SECURITY.md`
describes.

## Building

You need the .NET 10 SDK. On Linux, bibui's text, its picture decoders and
the Wayland host load system libraries at run time:

- FreeType and HarfBuzz (`libfreetype6`, `libharfbuzz0b` on Debian/Ubuntu)
  for `Bibui.Text`, the text layer `Bibui.Core` measures and shapes all text with;
- libjpeg-turbo and libwebp (`libturbojpeg`, `libwebp7`) for JPEG and WebP
  decode in `Bibui.Imaging`, loaded only when a picture of that kind is
  decoded (`tests/image-tests` needs them);
- `libwayland-client` and `libxkbcommon` for `Bibui.Platform.Wayland`.

Each library is its own project: `bibui` holds the core, the runtime
(`BibuiRuntime`) and the components, and the platform windows,
renderers and text engine are projects beside it. Build the ones you
touch, in Release, as CI does:

```bash
dotnet build bibui-core/bibui-core.csproj -c Release
dotnet build samples/component-gallery/component-gallery.csproj -c Release
```

Every project sets `TreatWarningsAsErrors`, so a build with a warning is a
failed build. CI runs on GitHub Actions, and the projects it builds are
listed in `.github/workflows/`; a pull request should build all of them with
**0 warnings**.

To see components running, start the gallery, a page per component:

```bash
dotnet run --project samples/component-gallery                       # GLFW + OpenGL window, Skia
dotnet run --project samples/component-gallery -p:App=Wayland         # raw Wayland through EGL, the GL renderer
```

## Tests

Behaviour and layout are tested in ordinary C# test programs. Each is a
console app; it prints what failed and exits non-zero:

```bash
dotnet run --project tests/stdlib-tests -c Release              # the arena, scratch scopes, intrusive lists, the shelf packer
dotnet run --project tests/bibui-runtime-tests -c Release       # runtime, components, layout, themes
dotnet run --project tests/agent-tests -c Release               # an agent driving a headless app: Bibui.Agent, Bibui.Socket, bibui-cli
dotnet run --project tests/text-tests -c Release
dotnet run --project tests/png-tests -c Release
dotnet run --project tests/image-tests -c Release               # JPEG and WebP, through the system's libraries
dotnet run --project tests/wayland-tests -c Release             # headless; skips what needs a compositor
dotnet run --project tests/portal-tests -c Release              # the file chooser against a fake bus; opens no dialog
dotnet run --project tests/browser-tests -c Release             # the browser host's logic, no browser
dotnet run --project bibui-raster-managed/tests -c Release
```

The browser route (`bibui-platform-browser`, `samples/counter-browser`)
needs the `wasm-tools` workload and FreeType and HarfBuzz built for the
browser, once; the smoke test drives the sample in headless Chromium:

```bash
dotnet workload install wasm-tools
bibui-platform-browser/native/build.sh
dotnet publish samples/counter-browser -c Release -o out/counter-browser
node tests/browser-smoke/smoke.mjs out/counter-browser/wwwroot
```

Layout is asserted over the laid-out nodes, not over pixels: build the tree,
then check bounds with `Nodes.FindById(root, id)` (`Bibui.Testing`), from the
root the test built. Add a test beside the change it covers.

Tests are deterministic. Do not assert on wall-clock time; a timing ratio
fails under CI load. Show that something is fast by how it is built, and
that it does not allocate with `GC.GetAllocatedBytesForCurrentThread`.
Check a result against an independent one rather than a recorded fixture: a
text given as one style run must break exactly as the plain function breaks
it.

### Pixel verification

bibui's rendering is also checked as pictures: every component state is
rendered on the CPU, deterministically, and compared with a picture a
maintainer has looked at and accepted. That suite and its reference pictures
are kept by the maintainers, outside this repository.

You do not need to run it. When your pull request changes what something
looks like, or could (a component, the painter, text, a theme, a raster
backend), a maintainer runs the pixel check on it and posts what it found:

- if your change was meant to leave pixels alone, a difference is a
  regression, and you will get the renders and diffs to fix it from;
- if it was meant to change pixels, say so in the pull request, with a
  screenshot from the gallery (`samples/component-gallery`); the maintainer
  reviews the new renders and updates the references.

Tests in this repository are where you show that a change works; the pixel
check is how the maintainers make sure nothing else moved.

## Before you change bibui

A change to bibui is a last resort (rule N2). Before opening an issue or a pull
request, make sure the problem cannot be solved in your app, by composing
bibui's API or with your own functions and data structures. bibui and apps use
the same primitives, so most needs are met on top of bibui rather than inside
it.

## How bibui code is written

The rules a change follows are in [docs/rules.md](docs/rules.md), each with a
link to its explanation in [docs/architecture.md](docs/architecture.md). How to
write components, boxes, claims and ask order is in
[docs/concepts.md](docs/concepts.md). The rest of this section covers what the
rules do not.

### When a layout is wrong, fix the layout code

The layout solver is deliberately small and strict. A node without a size
throws, and so does a cycle such as a fill inside a parent sized by its
children. When a layout collapses to zero or throws `LayoutException`, look
at the code that built it first; the usual causes are:

- a fill (`FillX`/`FillY`, a spring, centring) inside a parent sized by its
  children;
- centring children in a row whose height comes from those same children;
- a box with no size, or a size on the wrong axis.

Fix it there: give the parent a size, drop the fill, or push children
straight into the box that owns them. Changes to the solver or the painter
need a failing test that shows the solver mishandling correct layout code,
and should be discussed in an issue before the pull request.

### Native AOT, always

bibui's own code must always be Native AOT compatible. Every library sets
`<IsAotCompatible>true</IsAotCompatible>` and warnings are errors, so the
compiler refuses what AOT cannot do. Do not add, or depend on:

- reflection-based serialization: `JsonSerializer` calls take a
  source-generated `JsonSerializerContext`;
- reflection discovery, `Activator.CreateInstance` on a computed type,
  `Type.GetType(string)`, `Assembly.Location`, `DependencyContext`, or
  runtime code generation (`Reflection.Emit`, compiled expressions);
- a package that needs any of these. Check a new dependency with an AOT
  publish before taking it.

Do not suppress an IL2xxx or IL3xxx warning to make a build pass; fix the
code, or ask in the pull request. CI publishes a test app on the raw Wayland
host and the managed rasterizer with Native AOT, so a regression shows up there.
That is the route that promises a Native AOT app. The Silk + Skia route is
JIT-only for now, because Silk.NET itself is not AOT-clean.

### Performance

A performance change must not alter pixels. Measure before and after on the
same machine and put the numbers in the pull request.

### No magic numbers

A count, size or index comes from what it counts. An enum that sizes a
table has a `Count` value, the index is computed in one helper, and a flag
is tested by its name, not as `& 1`. A public value that could index past a
table, such as `Count` itself, is checked with `Debug.Assert` where it
enters, so a release build pays nothing; a rule checked in more than one
place is one helper that each check calls.

A number chosen by feel, such as how far a wheel notch scrolls, is a change
of its own with the reason behind it, not part of another change.

## Pull requests

- **One change per pull request**, with a title that says what it does.
  A layer and a feature built on it are two changes: the text layer's
  measuring first, then the component that uses it.
- **Fill in the pull request template.** It asks for what changed and why,
  why the change belongs in bibui (rules N1, N2), any rule the change departs
  from and why, anything a reviewer must decide, and any change to the public
  API or to pixels. If pixels changed on purpose,
  list the gallery pages affected and add before/after screenshots.
- **Size**: for a change to `bibui-core` or `bibui-text`, put
  `git diff --stat main` (without tests and font files) in the description.
  A rework after review should come out smaller.
- **A new component's design is agreed first.** Open it as a draft pull
  request with its API and the open questions, one per bullet, under what a
  reviewer must decide.
- **Checks**, with numbers: every project in CI's build list builds in
  Release with 0 warnings, and the test programs your change affects pass.
  Say which you ran.
- **Tests** come with the change: a behaviour or layout test for a fix or a
  new component, and a gallery page for a new component.
- **Breaking changes** are called out, with what a caller has to change, and
  get an entry in `CHANGELOG.md` under *Unreleased*. User-visible additions
  and fixes get one too.
- Keep the code in bibui's own terms: comments explain what bibui does and
  why. Name another library only where bibui deliberately reproduces its
  output, and credit it in `NOTICE`.

A maintainer reviews, runs the pixel check where rendering changed, may ask
for changes, and merges.

# gl-pixel-tests

Local pixel tests of the GL renderer (`bibui-gl`'s `GlRenderer`), for now
(#164). Each scene is drawn by the GL renderer and by the managed renderer,
and written as pictures to look at. Nothing passes or fails: a person, or
Claude, looks at the pictures. Approved reference images (goldens) and CI come
later.

With `--checks`, it runs the GL renderer's layer and blur tests instead
(`GlLayerTests.cs`, moved here from the runtime tests): blur against the
Gaussian, each blend mode against its formula, colour matrices, nested
layers, a scrim through every kind of layer, and pooled targets. Each passes
or fails, and the program exits non-zero if one fails.

It is local only: it is in `bibui.sln`, but not in CI's build or test lists.

## Running it

It needs Mesa: EGL with OpenGL ES 3.0 on a surfaceless display, so no window
and no compositor. The context is the Wayland platform's EGL layer
(`EglContext`), opened surfaceless by the runtime tests' `GlHarness`, compiled
in with the helpers the GL tests share (`GlTestHelpers.cs`). It draws on
Mesa's software rasterizer, llvmpipe, as the GL renderer's tests do (the
harness sets `LIBGL_ALWAYS_SOFTWARE=1` itself):

```sh
dotnet build tests/gl-pixel-tests -c Release
LIBGL_ALWAYS_SOFTWARE=1 dotnet tests/gl-pixel-tests/bin/Release/net10.0/gl-pixel-tests.dll --scale 2
LIBGL_ALWAYS_SOFTWARE=1 dotnet tests/gl-pixel-tests/bin/Release/net10.0/gl-pixel-tests.dll --checks [FILTER]
```

Options:

- `--scene NAME`: draw one scene. An unknown name lists them all.
- `--scale 1|1.5|2`: the window's scale; 1 by default.
- an output folder; `/tmp/gl-pixel-tests/scale-<scale>` by default.

Every scene takes under a minute at scale 2.

## What it writes

For each scene, in the output folder:

- `<scene>-gl.png`: the GL renderer's frame;
- `<scene>-managed.png`: the managed renderer's frame, of the same draw list;
- `<scene>-side.png`: GL, managed, and their difference times 8, left to right;
- a line of `table.txt` (also printed): SSIM over the luma, the share of
  colour channels that differ at all, and the largest difference. The ten
  scenes with the lowest SSIM are listed last.

## The scenes

- `gallery-*`: every component-gallery page, and its open state, at the
  gallery's window size (1100 × 820) in `bibui-dark`.
- The hard cases from #144's test plan (`HardScenes.cs`), each at 720 × 520:
  `text-dark` and `text-light` (small sizes, #112's sentence, bold, italic,
  colour glyphs), `hairlines` (1 px borders and hairlines at x + 0, .25, .5,
  .75 device px), `corners`, `clips` (nested, fractional, under a transform),
  `paths` (joins, caps, dashes, curves, a star and a ring), `blur` (shadows, a
  blurred path, backdrop blur), `opacity` (groups, nested groups, scrims, a
  colour matrix) and `gradients`.

## Reading the differences

The managed renderer is not a reference: it has bugs of its own (#112). A
difference is something to look at, not a failure. Some are expected: text
is drawn under the text policy, blended in linear light by the GL renderer
and in its own way by the managed one, so glyph edges differ; everything else
blends in sRGB values on both (#164).

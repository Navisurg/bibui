# Performance

bibui runs on two stacks, and you choose one per app:

- **Silk + Skia**: a GLFW window (`Bibui.Platform.Silk`) drawn by SkiaSharp
  (`Bibui.Raster.Skia`), on the GPU when there is one.
- **Wayland + GL**: a raw Wayland window (`Bibui.Platform.Wayland`) on OpenGL
  ES 3.0, drawn on the GPU by bibui's own renderer (`Bibui.Gl`), with
  FreeType and HarfBuzz for text. It runs on Linux only. Until #144 this
  stack drew on the CPU with bibui's managed rasterizer
  (`Bibui.Raster.Managed`), which stays for tests and headless pictures; the
  older figures below are that stack's, and say so.

This page records what measuring them has shown. The numbers come from one
machine, a Ryzen AI 9 365 with a Radeon 880M running Hyprland, on .NET 10.
Compare the stacks with each other, not with your own machine.

## The GL renderer on Wayland

> **Measured in windows, before #164's unpaced mode and its fix rounds**
> (the GPU frame, paths and blur on it, sRGB values for everything but text,
> the text policy). On the paced window the GPU is clocked down, so the GL
> stack's GPU times here cannot be compared with Skia's. The figures are to
> be measured again with `bibui-bench run --unpaced` (see
> [Measuring](#measuring)); until then they are the previous method's.

`bibui-bench run` (below), three rounds alternating (the second reversed),
each stack on its own host: a 2560×1600 framebuffer (1280×800 logical px at
scale 2, floating on workspace 1), Mesa 26.2.5, load 1.1–1.6. Each cell is the
median of the three runs' medians, in ms; "renderer" is draw + present, the
renderer's own CPU. The two Wayland stacks are paced at 120 Hz by the
compositor; Silk is not paced, which makes the same work measure faster there
(see [the baselines](proposals/gl-renderer.md#2-the-baselines-and-the-targets)).

- **GL**: `Bibui.App.Wayland`, the GL renderer on OpenGL ES 3.0, sRGB.
- **managed**: the managed rasterizer on the same window, its frame uploaded
  and blitted through EGL: what `Bibui.App.Wayland` was before
  (`bibui-bench run --host wayland-managed`).
- **Skia**: `Bibui.App.SilkSkiaGl`, Skia on Silk's GL context.

| Scene | CPU p50: GL | managed | Skia | renderer: GL | managed | Skia | GPU p50: GL | managed | Skia |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Throughput | **0.185** | 2.699 | 0.155 | **0.050** | 2.516 | 0.107 | **0.203** | 0.455 | 0.088 |
| LongLine | **0.432** | 4.496 | 0.221 | **0.144** | 4.242 | 0.131 | **0.477** | 0.590 | 0.169 |
| ShortLines | **0.292** | 2.776 | 0.128 | **0.028** | 2.473 | 0.035 | **0.199** | 0.446 | 0.083 |
| Styled | **0.736** | 2.811 | 1.555 | **0.029** | 2.067 | 1.229 | **0.189** | 0.441 | 0.174 |
| Unicode | **0.148** | 2.702 | 0.178 | **0.023** | 2.500 | 0.121 | **0.198** | 0.454 | 0.090 |
| Changing | **0.170** | 2.588 | 0.077 | **0.040** | 2.416 | 0.040 | **0.212** | 0.458 | 0.085 |
| ColdAtlas | **1.940** | 4.180 | 1.587 | **1.839** | 3.993 | 1.526 | **0.211** | 0.503 | 0.094 |
| Paths | **0.987** | 8.524 | 1.912 | **0.499** | 8.258 | 1.737 | **0.226** | 0.479 | 0.371 |
| Blur | **0.336** | 8.935 | 0.343 | **0.146** | 8.765 | 0.265 | **1.006** | 0.463 | 0.321 |

- **Against the managed stack it replaces**, the whole frame's CPU is 10–18
  times less in steady text (Throughput 14.6×, LongLine 10.4×, ShortLines
  9.5×, Unicode 18.3×, Changing 15.2×), 3.8× in Styled, whose build (the text
  layer and recording, 0.6 ms) is most of the frame, and 2.2× for a cold
  atlas (FreeType rasterising every glyph). Paths are 8.6× and Blur 26.6×.
  The 16 MB upload and blit of each frame (0.8 ms of CPU, 0.45 ms of GPU) is
  gone. Allocation per frame is the same or less (392 B in the steady text
  scenes, none of it the renderer's).
- **GPU time** is lower than the managed stack's in every scene but Blur
  (1.01 ms against 0.46): its faded panel is an opacity layer the size of the
  window, cleared and composited each frame. On the paced window the GPU idles
  most of each 8.3 ms frame and is clocked down, so these figures are higher
  than the same work on Silk's unpaced host.
- **Against Skia on Silk**, the renderer's own CPU is lower in every scene but
  LongLine (0.144 against 0.131 ms), Changing (equal) and ColdAtlas (1.84
  against 1.53 ms), each measured on its own host: Styled 0.03 against
  1.23 ms, one draw where Skia makes one per character, and Paths 0.50 against
  1.74. Whole-frame CPU is higher in some steady scenes because the paced host
  measures the same build slower (above).
- **Spread**: the GL stack's CPU medians spread up to 51% between runs on the
  paced host (Styled; LongLine 48%), the managed stack's and Skia's 0–5%.

The gallery (`bibui-bench gallery`, 78 pages at 2560×1600) on the GL renderer
against Skia GL: SSIM mean 0.9994, median 0.9998, minimum 0.9913, no page
under 0.98. The lowest were the open dialog and drawer, whose translucent
scrims darkened the page less in linear light; scrims are composited in sRGB
values now (#164), as Skia does.

## Before the GL renderer: Wayland + managed

The figures in this section are the managed stack's, measured before
`Bibui.App.Wayland` moved to the GL renderer. They were not re-measured.

### End to end

The same small dashboard app was built on each stack and published with Native AOT,
before the embedded italic faces, which add about 0.84 MB to each output.

| | Silk + Skia | Wayland + managed |
|---|---|---|
| AOT output | 15.1 MB, of which `libSkiaSharp.so` is 8.8 MB | **5.8 MB**, one file |
| Native libraries shipped | `libSkiaSharp.so`, `libglfw.so.3` | none (it loads the system's libwayland, libxkbcommon, FreeType and HarfBuzz) |
| Cold start, spawn to first frame (details form) | 17.1 ms | **9.9 ms** |
| RSS at first frame | 46.8 MB | **33.1 MB** |
| 600-button grid, frame p50, 1800×1400 | 6.37 ms | **4.61 ms** |
| 600-button grid, frame p50, 1280×800 @1× | 2.54 ms | 2.50 ms |

The frame rows are headless, so they cover build, layout and raster but not
present.

### In a window

- **Present.** These figures were measured when the Wayland window was drawn
  into a shared-memory buffer, where presenting cost 0.01–0.03 ms. It now
  presents through EGL, and the CPU frame is copied into one GL texture each
  frame: about 0.96 ms at 2832×1700 for the upload and blit, and 0.06 ms for
  the swap (amdgpu, Mesa 26.2; #141's measurement, in its pull request). The
  compositor no longer copies the frame, which cost it about 0.77 ms at that
  size. The GL renderer (above) has no upload. On the GPU path the CPU
  side of a 600-button frame is about 5.5 ms p50, which records the frame and
  flushes it.
- **Pacing.** Wayland frame callbacks give an even 16.67 ms interval. The GLFW
  path's p99 interval is 17.5 ms.
- **Memory and threads.** On the same scene, running under the JIT: 71 MiB RSS
  and 7 threads on Wayland, against 179–199 MiB and 23 threads on Silk + Skia.
- **Whole-window redraws.** These are where the GPU wins. Per megapixel of CPU
  time, GL costs about 1.0 ms (GPU time not counted), Wayland shared memory
  about 2.4 ms and the Skia CPU fallback about 4.3 ms. The managed renderer's
  damage tracking, which repainted only what changed, is gone (#164): it
  draws each frame whole, and damage tracking is to be redone for the GL
  renderer.

## Pixels

The managed rasterizer is checked against Skia-rendered reference pictures of
every component. Text from FreeType and HarfBuzz measures exactly as Skia does,
and its pixels match Skia's (SSIM 1.0). The remaining differences on the managed
rasterizer are in gradients and wide strokes.

## Measuring

**Numbers come from `bibui-bench run --unpaced`** (`tests/bibui-bench`,
#164); a run in a window is for looking at a scene, not for numbers.

```
dotnet run -c Release --project tests/bibui-bench -- run --unpaced --host wayland [--seconds 10] [--scene a,b] [--out DIR]
```

- **No window, no swap, no compositor.** The host's renderer draws into an
  offscreen framebuffer (RGBA8 with an 8-bit stencil, as a window's) of
  2560×1600 device px, 1280×800 logical at scale 2, on a surfaceless EGL
  context (OpenGL ES 3.0) on the machine's GPU: Mesa's render node, not
  llvmpipe (the run warns if `LIBGL_ALWAYS_SOFTWARE` is set). The first line
  names the GPU and driver, from `GL_RENDERER` and `GL_VERSION`.
- **Frame after frame, for a fixed time** (`--seconds`, 10 by default) after
  120 warm-up frames, so the GPU stays clocked up: nothing paces the frames
  and the GPU never idles between them. The GPU's backlog is bounded by the
  timer queries' ring of four frames; the wait for the frame four back is
  the GPU's and is kept apart (`wait`), not counted as CPU.
- **The same scenes for every renderer, at the same size:** `--host wayland`
  is the GL renderer, `--host silk` is Skia on GL (`SkiaGlRenderer`, on the
  same surfaceless context: Skia runs on OpenGL ES 3.0 there), and
  `--host wayland-managed` the managed rasterizer, its frame uploaded as a
  window's would be. Skia and the GL renderer are measured on one context, one
  GPU and one framebuffer, with no window system in either.
- **What it reports**, a line a scene, then every measure as `run` prints
  them, and `OUT/<host>-unpaced.csv` for `bibui-bench compare`:
  - frames drawn, and frames a second;
  - CPU per frame, p50 and p95: the build (the runtime's frame, the text
    layer, recording) and the renderer's draw and present;
  - GPU per frame, p50 and p95, from timer queries around the draw;
  - bytes allocated per frame, p50 and mean;
  - for `Throughput`, the text drawn in MB/s (UTF-8 bytes of the lines drawn,
    over the scene's wall time). Its stream starts again from the top when it
    ends.
- **Two exceptions:** `ColdAtlas` measures 300 frames, its sizes 1/16 px apart
  (past them its text grows without bound); and the glyph and cell counts the
  windowed run takes between frames are not taken, as they would idle the
  GPU between frames.

**In a window** (`bibui-bench run --host …` without `--unpaced`, and
`gallery` and `quality`), the window floats on Hyprland workspace 11, kept for
test windows, never on a workspace a monitor shows for the user, workspace 1
or the special workspace. A paced Wayland window draws only while its
workspace is shown, so show workspace 11 to look at one. Its timing depends on
the compositor's pacing and on the GPU's clocks between paced frames, which is
why it is not used for numbers.

The figures of [Before the GL renderer](#before-the-gl-renderer-wayland--managed)
come from the maintainers' benchmark harness, which is not part of this
repository. The baselines of the GL renderer's design are in
[proposals/gl-renderer.md](proposals/gl-renderer.md#2-the-baselines-and-the-targets).
`BIBUI_PROFILE=1` prints, for every frame, the time `EndBuild` spent
building, laying out and recording. Drawing and presenting happen in the app's
own loop, so an app times them itself: wrap a `Stopwatch.GetTimestamp()`
around the build, the renderer's `Draw` and the window's `EndDraw` (the swap
or commit) in the loop. When you compare numbers, run on a quiet machine and
record the load average with them: on a busy machine the medians inflate and
p99 becomes mostly scheduler noise.

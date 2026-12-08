# Publishing with Native AOT

A bibui app on the Wayland host and bibui's GL renderer publishes as one
native executable: no .NET runtime to install, no JIT at start-up, and no Skia
or GLFW inside it. It draws through the system's EGL and OpenGL ES 3.0. This page covers how to set that up, the rules your
own code has to keep for the publish to stay clean, and what to expect of the
result.

## Which route publishes

| Route | Package | Native AOT |
|---|---|---|
| Wayland + GL renderer | `Bibui.App.Wayland` (or `Bibui.Platform.Wayland` + `Bibui.Gl` + `Bibui.Raster.Gl`) | **Yes.** Tested in CI with warnings as errors |
| Silk + Skia, Silk + managed | `Bibui.App.SilkSkiaGl`, `SilkSkiaCpu`, `SilkManaged` | **No, JIT only for now** |
| Browser + managed raster | `Bibui.Platform.Browser` + `Bibui.Raster.Managed.Backend` | Not Native AOT: WebAssembly, interpreted or ahead-of-time compiled ([bibui in the browser](browser.md)) |

The Silk + Skia route is JIT-only for now. bibui's own Silk window and Skia
renderer are AOT compatible, but Silk.NET itself is not trim-safe: it finds its
platform by reflection and resolves native library paths through
`Assembly.Location`, so an AOT publish reports Silk.NET's own warnings (IL2072,
IL3000, IL3002). Those cannot be suppressed for one assembly, and bibui does not
ask you to accept them. Run the Silk + Skia route on the JIT, and use the
Wayland route, which draws on the GPU with bibui's own GL renderer, when you
need a native binary. This may change if Silk.NET becomes trim-safe.

The browser route is not a native binary: it is a .NET WebAssembly app, run by
the .NET runtime's interpreter in the page, or compiled to WebAssembly ahead
of time with `-p:RunAOTCompilation=true`. Its publish trims the app as a
Native AOT publish does, so the same rules for your own code apply to it.

Your build code does not depend on the route. Only the package the app
references differs.

## Set up the project

You need the .NET 10 SDK and, for the native link step, `clang` and the zlib
development headers (`zlib1g-dev` on Debian and Ubuntu). The app needs these
libraries at run time: `libwayland-client`, `libxkbcommon`, libEGL with
OpenGL ES 3.0, FreeType and
HarfBuzz (`libfreetype6` and `libharfbuzz0b` on Debian and Ubuntu). An app that
decodes JPEG or WebP pictures (`Bibui.Imaging`) also needs libjpeg-turbo and libwebp
(`libturbojpeg` and `libwebp7`); without them it still starts, and those
pictures do not decode (see [Pictures](concepts.md#pictures)).

```bash
dotnet new console -n Counter && cd Counter
dotnet add package Bibui.App.Wayland
```

In the `.csproj`, turn on AOT and make every trimming warning an error, so a
problem fails the build instead of a start-up:

```xml
<PropertyGroup>
  <PublishAot>true</PublishAot>
  <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  <InvariantGlobalization>true</InvariantGlobalization>
</PropertyGroup>
```

`PublishAot` also turns on the trimming and AOT analyzers for an ordinary
`dotnet build`, so you see the warnings while you work, not only when you
publish. `InvariantGlobalization` is optional. It leaves out the ICU culture
data, which a UI that formats its numbers with the invariant culture does not
need.

## The app

The app is the same as on any other `Bibui.App` package; the package names
the window and the renderer, so the trimmer sees the types and keeps them:

```csharp
using Bibui.App;
using Bibui.Core;
using Bibui.Core.Runtime;
using Bibui.Platform.Wayland;

if (!WaylandWindow.IsSupported)
{
    Console.Error.WriteLine("This app needs a Wayland session.");
    return 1;
}

var runtime = BibuiRuntime.Create();
int count = 0;
using var app = BibuiApp.Open(runtime, new("Counter", 360, 160),
    new BibuiAppOptions { AppId = "dev.example.counter" });
app.Frame = Frame;
while (app.WaitForFrame()) Frame();
return 0;

void Frame()
{
    runtime.BeginBuild(app.Window.Frame, app.Events);
    var page = runtime.BeginParent(runtime.Column().Sized(Size.Fill, Size.Fill));
    page.Style.Padding = EdgeInsets.All(24f);
    runtime.Text($"Clicked {count} times");
    runtime.Gap(12f);
    if (runtime.Button("add", "Add one").Clicked) count++;
    runtime.EndParent(page);
    runtime.EndBuild();
    app.Present();
}
```

bibui looks nothing up at run time: no platform discovery, no plug-in loading,
no reflection over your types. An app that combines a window and a renderer
itself constructs both, as [Writing the loop yourself](app-packages.md#writing-the-loop-yourself)
shows, and the trimmer keeps what it names in the same way.

## Publish

```bash
dotnet publish -c Release -r linux-x64 -o out
./out/Counter
```

`-p:PublishAot=true` on the command line does the same, if you would rather not
set it in the project. The result is a single executable. `WaylandWindow.IsSupported`
is false outside a Wayland session (no `WAYLAND_DISPLAY`, or no
libwayland-client, libwayland-egl or libEGL), so the app can say so instead of failing to connect.

## What to expect

[`samples/showcase`](../samples/showcase), an observatory console that uses
most of bibui (charts, Markdown, dialogs, theme files, a seeded theme), is the
reference:

| | Showcase, Wayland, Native AOT |
|---|---|
| Executable | about **7.0 MB**, one file |
| First rendered frame (1440 × 900, headless: `--first-frame`), from `Main` | about **26 ms** |

The app above and the [getting-started](getting-started.md) app publish
to about 7 MB as well. Most of that is bibui, the GL renderer and the managed
rasterizer (which draws headless frames and test-server screenshots), so it
grows slowly with your own code; `System.Text.Json`, for example, adds about
half a megabyte.

The showcase builds on any `Bibui.App` package from one project: a build
property picks the package ([`samples/BibuiApp.props`](../samples/BibuiApp.props)),
so the Native AOT build references only the Wayland one, and no Silk or Skia
ships in it:

```bash
dotnet run                                                          # JIT, Bibui.App.SilkSkiaGl
dotnet publish -c Release -r linux-x64 -p:PublishAot=true -p:App=Wayland -o out
```

## Trimming rules for your code

bibui keeps these rules in all its libraries, and an AOT app has to keep them in
its own code too. Each one shows up as an IL2xxx or IL3xxx warning when it is
broken; with `TreatWarningsAsErrors` that warning fails the build.

- **No reflection-based serialization.** `JsonSerializer.Serialize(value)` and
  `Deserialize<T>(json)` without a type-info argument read your types by
  reflection, which AOT cannot keep. Use a source-generated context:

  ```csharp
  using System.Text.Json;
  using System.Text.Json.Serialization;

  var settings = JsonSerializer.Deserialize(json, AppJson.Default.Settings);

  [JsonSerializable(typeof(Settings))]
  partial class AppJson : JsonSerializerContext;
  ```

  Or read the JSON as a DOM (`JsonDocument`, `JsonNode`), as bibui's own
  theme loader does. Theme files (`ThemeRegistry.RegisterFile`) are therefore
  safe to load in an AOT app.
- **No discovery by name.** `Type.GetType("...")`, `Activator.CreateInstance`
  on a computed type, `Assembly.Load` and scanning assemblies for types that
  implement an interface all depend on code the trimmer could not see being
  used. Name the types in code: a `switch` that constructs each one, or a list
  of factories.
- **No runtime code generation.** No `System.Reflection.Emit`, no
  `Expression.Compile()`, no `dynamic`. AOT has no JIT to run what they
  produce.
- **No `Assembly.Location`.** It is empty in a single-file binary. Find files
  that ship beside the executable with `AppContext.BaseDirectory`, and copy them
  there with `CopyToPublishDirectory`:

  ```xml
  <None Include="themes/*.json" CopyToOutputDirectory="PreserveNewest" CopyToPublishDirectory="PreserveNewest" />
  ```

- **Check every dependency.** A package you add can break these rules on your
  behalf. Publish with AOT once after adding one. A library that ships
  `IsAotCompatible` has had its own code checked by its authors, not
  necessarily its dependencies': the Silk-based `Bibui.App` packages, and
  `Bibui.Platform.Silk` under them, are AOT-clean themselves but bring
  Silk.NET, which is not, so they run on the JIT.
- **Do not suppress the warnings.** An `[UnconditionalSuppressMessage]` or a
  `NoWarn` for IL2xxx/IL3xxx hides a failure that shows up later, at run time,
  as a missing member. Fix the code instead.

## Checking a publish in CI

Headless machines have no Wayland session, so check the binary without a
window. Give the app a flag that builds one frame, before any window opens, and
exits:

```csharp
if (args.Contains("--first-frame"))
{
    runtime.BeginBuild(new WindowFrame(360, 160, 1f, 60f));   // a window's size, scale and refresh rate
    Build();
    runtime.EndBuild();   // lays out one frame into runtime.DrawList; throws if it fails
    return 0;
}
```

Drawing is the renderer's, not the runtime's. To exercise the rasterizer as
well, draw `runtime.DrawList` into a buffer before returning:
`FramePixels.Bgra(runtime, new ManagedRenderer().Draw, out _, out _)`.

Then publish with warnings as errors and run it:

```bash
dotnet publish -c Release -r linux-x64 -p:PublishAot=true -p:TreatWarningsAsErrors=true -o out
./out/Counter --first-frame
```

bibui's own CI does the same for its Wayland sample.

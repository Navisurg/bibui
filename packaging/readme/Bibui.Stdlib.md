# Bibui.Stdlib

The bottom of bibui's layers: the few C-style helpers several bibui packages
share. It depends on nothing, in bibui or outside .NET, and knows nothing of
UI. `Bibui.Platform.Wayland` uses it; an app may use it too.

- **`Arena`**: one block of native memory, handed out from the front. Things
  that live and die together are pushed on one arena and freed together with
  `PopTo` or `Release`. `Push<T>(count)` returns a zeroed `Span<T>` to write
  into; `PushSlice<T>(count)` an `ArenaSlice<T>` to keep in a field and turn
  back into a span with `arena.Span(slice)`. The memory never moves, so a
  native call takes it as a span or a `ref T` through `LibraryImport`.
- **`Scratch`**: a `using` scope on the thread's scratch arena, for temporary
  memory; what is pushed inside the scope is freed when it ends.
- **Intrusive lists**: `Sll` and `Dll` push, pop, remove and walk lists of
  nodes that carry their own links: struct nodes linked by `int` index into a
  span (index 0 is nil), and sealed class nodes linked by reference.
  `Sll.NodeFromFreeList` reuses a freed node before taking a new one.

```csharp
using Bibui.Stdlib;

using var scratch = Scratch.Begin();
Span<byte> bytes = scratch.Arena.Push<byte>(1024);
```

None of it needs `unsafe` from the caller.

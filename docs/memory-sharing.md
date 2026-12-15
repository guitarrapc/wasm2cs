# Copy-on-write instances

Most of what an instance of a large module costs is memory that is
identical in every instance and almost never written: data segments,
and the heap its runtime builds while starting up. wasm2cs captures
that memory once per process (`MemoryImage`) and gives every instance a
private copy-on-write mapping of it.

```mermaid
flowchart LR
    B["build once<br/>(one throwaway instance)"] --> I[("MemoryImage<br/>memfd")]
    I -->|private CoW map| A["instance A"]
    I -->|private CoW map| C["instance B"]
    I -->|private CoW map| D["instance C"]
    A -. "written pages only" .-> PA["private pages"]
```

Read-only pages stay physically shared; only a page a guest writes
becomes private.

## Two kinds of image

| | Data segments | Snapshot |
|---|---|---|
| Built with | `Module.InstallDataSegments(memory)`, then `MemoryImage.Capture(memory)` | an instance run to a point of rest, then `MemoryImage.Capture(memory)` and `SaveGlobals()` |
| Keeps | the data segments | the whole initialized instance: memory and globals |
| New instance | `new Module(imports, InstanceInit.DataInstalled)` on `image.NewMemory()`: re-runs its initialization except the data segments | `new Module(imports, InstanceInit.Resume)` on `image.NewMemory()`, then `RestoreGlobals(words)`: re-runs nothing |
| Start-up work per instance | initialization | none |
| Caveat | the image carries nothing above the data segments | the instance must be at rest when captured; whatever it did is done for all |

```csharp
// Once per process.
using var built = new LinearMemory(initialPages, maxPages, guarded: true);
var first = new MyApp.Wasm.Module(new() { Env_Memory = built });
first.init();                                   // whatever the guest does to start up
ulong[] globals = first.SaveGlobals();
using var image = MemoryImage.Capture(built);

// Per instance: no copy, no initialization.
var memory = image.NewMemory();
var m = new MyApp.Wasm.Module(new() { Env_Memory = memory }, InstanceInit.Resume);
m.RestoreGlobals(globals);
```

The memory must be one the host passes in (an imported memory), so
that it can come from the image. A memory the module defines itself is
always made fresh by the constructor.

## Forking an instance

| API | Does |
|---|---|
| `memory.Fork()` | returns a memory with `memory`'s contents, size, maximum and guard |
| `SaveGlobals()` / `RestoreGlobals(words)` | carry the mutable number globals over to the fork's instance |
| `new Module(imports, InstanceInit.Resume)` | the fork's instance, on the forked memory |

On Linux `Fork` captures the parent into a sparse memfd (only the 64 KiB
pages that are not all zeros are written) and maps it privately, so the
fork's pages are shared until one side writes them; the parent keeps its
own mapping. Elsewhere the fork is a copy.

Measured on linux-x64: capturing a 256 MiB memory with 64 MiB written
takes 55 ms; then 100 memories from the image take 1.1 ms in all,
against 4.2 s to copy the 64 MiB into 100 fresh memories.

WASI's `proc_fork` and the POSIX extension's `fork` are not wired to
this yet.

## Giving pages back

`LinearMemory.Discard(addr, length)` gives the host pages wholly inside a
range back to the operating system, for memory whose contents nothing
reads (a guest kernel's free pages): they read as zeros afterwards and
take memory again once written. It is `madvise(MADV_DONTNEED)` on Linux
(where pages of a memory made from a `MemoryImage` read the image's
contents again instead), fresh zero pages mapped over the range on macOS,
and a decommit and commit on Windows.

## Platforms

| Platform | Images | Forks |
|---|---|---|
| Linux (64-bit) | copy-on-write | copy-on-write after one capture |
| macOS, Windows, 32-bit | each new memory copies the image | copy |

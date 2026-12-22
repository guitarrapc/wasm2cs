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

## An image of a memory you write

`MemoryImage.FromContent(pages, write)` makes an image of a memory whose
contents the host writes itself, such as one an instance saved to a
file earlier; the host keeps the globals that go with it (`SaveGlobals`).
`write` receives a `MemoryImageWriter`: `Write(offset, bytes)` or
`Write(offset, stream)`; what it does not write reads as zeros.

```csharp
using var image = MemoryImage.FromContent(pages, w =>
{
    foreach (var (offset, bytes) in savedRanges) w.Write(offset, bytes);
}, maxPages, guarded: true);
var m = new MyApp.Wasm.Module(new() { Env_Memory = image.NewMemory() }, InstanceInit.Resume);
m.RestoreGlobals(globals);
```

On Linux the bytes go to the image's memfd with `pwrite`, not through a
mapping, so a system without room for them is an `IOException`, not a
fault. A new memory maps the memfd only over the host pages that were
written and takes the rest from anonymous memory: the holes of the file
never take memory of their own when an instance reads them. The
smallest gaps between written parts are joined with zeros, up to a
quarter of what was written; a memory still written in more than
`MemoryImage.MaxRanges` (16) places apart is refused
(`NotSupportedException`), since each part is a mapping of its own in
every memory (Linux allows 65530 a process by default). Elsewhere the
image is a copy, as for `Capture`.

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

The POSIX extension's `fork` (`WasiConfig.AllowFork`) forks the
instance this way: the child is a new instance on `Fork()`s of its
memories.

## Several instances on one shared memory

A module whose memory is shared (the threads proposal) and imported can run
as several instances on that one memory, each on a thread of its own and
each with its own globals and tables: one instance per CPU of a guest built
for that, for example. The host makes the memory and passes it to every
instance:

```csharp
using var memory = new LinearMemory(initialPages, maxPages, reservePages, guarded: true, shared: true, is64: true);
var first = new MyApp.Wasm.Module(new() { Env_Memory = memory });
var second = new MyApp.Wasm.Module(new() { Env_Memory = memory });   // runs on another thread
```

Nothing joins them: size, growth and the wait queues belong to the memory,
so a `memory.atomic.notify` of one ends the `memory.atomic.wait` of another.
Each constructor runs the start function and the data segments, unless the
module guards them itself (as the threads ABI of LLVM does) or the instance
is made with `InstanceInit.Resume`.

| API | Does |
|---|---|
| `Atomics.WaitWhile(memory, p, condition, timeoutNs)` | a wait of the host's on `p`, which an instance's `memory.atomic.notify` (or `Notify`) ends; the condition is checked once the wait is registered, so the host can wait for the instances together with events of its own |
| `Atomics.Notify(memory, p, count)` | ends up to `count` waits on `p`, the instances' and the host's |
| `Atomics.NotifyAll(memory)` | ends every wait parked on the memory; a wait that comes later still parks |
| `Interrupt()` of an instance (`--step-budget` or `--interrupt-checks`) | stops that instance, in a wait or before its next one |

A memory64 memory's `reservePages` is the limit of every instance on it.

## Giving pages back

`LinearMemory.Discard(addr, length)` gives the host pages wholly inside a
range back to the operating system, for memory whose contents nothing
reads (a guest kernel's free pages): they read as zeros afterwards and
take memory again once written. It is `madvise(MADV_DONTNEED)` on Linux
(where pages of a memory made from a `MemoryImage` read the image's
contents again instead), fresh zero pages mapped over the range on macOS,
and a decommit and commit on Windows.

`memory.fill` with zero does the same by itself for a fill of 1 MiB or
more over a memory that is not shared and was not made from an image,
on Linux and macOS: the whole pages it spans are given back instead of
written, and only the partial pages at either end are written. Writing
a zero would give each page memory of its own; a start function that
clears a large bss now costs nothing. A shared memory is always written
(its other threads use the pages meanwhile), and so is a memory from an
image, whose discarded pages would read the image again.

Every fill writes its first byte before the rest. .NET's clear and fill
read their first byte first, and on Linux a read of an untouched page in
a transparent huge page region maps the shared huge zero page, which the
writes that follow split into 4 KiB pages for good; written first, the
fault gives the range a huge page of its own.

## Platforms

| Platform | Images | Forks |
|---|---|---|
| Linux (64-bit) | copy-on-write | copy-on-write after one capture |
| macOS, Windows, 32-bit | each new memory copies the image | copy |

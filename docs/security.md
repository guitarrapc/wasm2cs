# Security model

A translated module is ordinary C# code in your process, so isolation
cannot come from a separate engine. wasm2cs builds it into the generated
code instead, in four layers.

| Layer | Threat | Mechanism | Cost |
|---|---|---|---|
| [Memory](#memory-confinement) | the guest reads or writes host memory | guarded address-space reservation | none for wasm32; one compare per memory64 access |
| [Host access](#host-access) | the guest opens files, sockets or processes | deny-by-default WASI configuration | none |
| [Call depth](#call-depth) | a recursion overflows the stack, which ends the process | a stack check where a recursion can pass | opt-in (`--stack-checks`) |
| [CPU](#cpu-limits) | the guest never returns | step budget and `Interrupt` | opt-in (`--step-budget`) |

## Memory confinement

```
            the instance's reservation (no access)
┌──────────────────────┬───────────────────────────┬──────────────────┐
│ committed pages      │ not yet grown             │ guard            │
│ read / write         │ faults                    │ faults           │
└──────────────────────┴───────────────────────────┴──────────────────┘
0                 memory.size                    limit        limit + 4 GiB
```

- **Where**: every host, for wasm32. Each linear memory sits at the
  start of a reservation (mmap or VirtualAlloc) of 4 GiB, whatever its
  maximum, plus a 4 GiB + 64 KiB guard. A base plus a u32 address plus a
  u32 offset plus the access's width cannot leave the reservation, so
  accesses carry **no check**; the instance refuses an imported memory
  that is not guarded.
- **Faults become traps**: an access outside the instance's own pages
  faults, and the export entry points turn the fault into one error,
  `WasmTrap` ("out of bounds memory access"). .NET itself ends the
  process on such a fault, so the native helper `wasm2cs_guard` hands
  the runtime a null dereference in its place, which the entry point
  recognizes. It is built with Wasm2Cs.Runtime and, for NativeAOT,
  linked into the binary (`Wasm2Cs.Runtime.Aot.targets`). This works
  on 64-bit Linux and macOS (x64 and arm64), under the JIT and in
  NativeAOT binaries. Under the JIT on macOS the runtime takes faults as
  Mach exceptions on a port it sets for each thread, before any signal:
  as a thread enters an export, the helper puts a port of its own in
  front of the runtime's, and relays each exception to it, with the
  address cleared for a fault in a guarded memory.
  On Windows (x64 and arm64) no helper library is needed: `GuardTraps`
  copies a vectored exception handler of a few machine instructions
  into executable memory and installs it in front of the runtime's. It
  clears the address of an access violation inside a guarded memory and
  marks the thread in a TLS slot, as the helper does elsewhere.
- **Faults end the process** without the helper on Linux and macOS
  (`GuardTraps.Available` is false): the access is still confined to the
  instance's reservation. Translate with `--bounds-checks` to get the
  trap there instead, from a check on every access (`W.Ea`); a 32-bit
  host has no room for the reservation and needs it too.
- **memory64**: a 64-bit address can jump over any guard, so each access
  compares its address once with the memory's reservation limit
  (`LinearMemory.Limit`, at most 64 GiB by default). The limit is each
  instance's own: a memory the module defines reserves
  `Imports.MemoryReservePages` pages when the host sets it, and an
  imported one what the host made it with, so an instance that needs
  little memory reserves little address space. A 4 GiB + 64 KiB
  guard after the reservation covers the offset and width; an offset
  larger than that gets an exact check (`W.Ea64G`). With
  `--bounds-checks`, every access is checked against the current size
  (`W.Ea64`).
- **`memory.grow`** commits pages in place. The memory never moves and
  never grows past the limit.

## Host access

`new WasiConfig()` gives the guest no arguments, no environment, no
files, no network, and no process spawn. Every capability is a property
the embedder sets:

| Capability | Granted by |
|---|---|
| Files | `Preopens` (`WasiPreopen.HostDirectory(guest, host)` is confined to that directory; `MemoryFileSystem`; any `IWasiFileSystem` is a policy) |
| Network | `Sockets` the host opened, and the `AllowConnect`, `AllowListen`, `AllowResolve` hooks, asked per operation |
| Processes | `AllowCommand` hook, asked with the full command |
| Identity, clock, randomness | `Identity`, `TimeProvider`, `Random` (isolated values by default) |
| Host databases | `Users`, `System`, `Syslog` (none by default) |

See [WASI runtime](wasi.md) for the full reference.

## Call depth

WebAssembly code runs on the thread's own stack here, as methods that call each other, and a
.NET process cannot survive a stack overflow: a guest that recurses without end ends its host.
A guest compiled from C usually guards its own stack, but that is the stack in its linear memory,
and a function that keeps nothing there recurses unseen.

`--stack-checks` makes the recursion a trap, `call stack exhausted`. Some functions start by
comparing the stack pointer with the thread's limit: enough of them for every cycle of calls to
pass one, and for no run of more than 24 calls to pass none. Those are every function that calls
through a table, a reference or an import (the calls whose target the translator does not know),
and, for the cycles of direct calls that leaves, a few large functions chosen on the call graph.
For CPython that is 1167 of 10141 functions, and 2 to 4 % more instructions in its benchmarks.

The limit leaves a margin at the end of the stack, for the unchecked calls below a check, the
host's functions and the trap itself: an eighth of the stack, at least 256 KiB and at most
16 MiB (`StackGuard.Margin`). The stack's bounds come from the system (Linux, macOS, Windows);
elsewhere 256 KiB are assumed to be left at the first check. An instance may be used by one thread
after another: it takes the limit of the thread anew each time it is entered, by an export or by
another instance's call through a table or a reference (translate that one with `--stack-checks`
too). The instance stays usable after the
trap, as after any trap, with whatever the guest left half done. Unwinding a deep stack takes
time (seconds for hundreds of megabytes): give the guest's thread no more stack than it needs.

## CPU limits

Translate with `--step-budget` (`TranslateOptions.StepBudget`) and the
module counts its steps: one per function entry, one per pass through a
loop header.

| API | Effect |
|---|---|
| `m.SetStepLimit(n)` | the code throws `WasmTrap` ("step limit reached") after `n` more steps |
| `m.Interrupt()` | the code throws `WasmTrap` ("interrupted"); callable from any thread |
| `m.Steps` | the steps taken so far |
| `m.StepBudget.SliceEnd` | a callback on the code's thread after each slice of steps (at most 65536): a deterministic point to let another thread run |

**Deterministic threads.** With a shared memory, `LinearMemory.Scheduler`
(an `IThreadScheduler`) takes over `memory.atomic.wait` and
`memory.atomic.notify` on it. Together with `SliceEnd`, it lets an
embedder run a module's threads one at a time, passing control at points
that depend only on the code's steps and waits. Their interleaving, and so
the whole run, then repeats exactly. cs-linux uses this to record and
replay its SMP guests. Without a scheduler, a wait blocks the calling
thread as before.

- **Deterministic**: the same calls with the same inputs take the same
  number of steps, unlike a timer.
- **Cheap**: the code tests the count only where it takes a step; the
  budget is drawn in slices of 65536 steps, and a function with a loop
  keeps the count in a local between calls. Measured on unkernel's
  Linux kernel: about 5% on an interpreted shell loop under ReadyToRun
  (10% before the local), none measurable on `sha256sum`.
- **Not catchable by the guest**: the traps are `WasmTrap`, which wasm's
  `catch` does not catch.
- **Exact at the limit**: after the step limit or an interrupt, `m.Steps`
  is exact. After another trap it can leave out steps of the functions the
  trap unwound, the ones that kept the count in a local.
- **Inlining keeps the count**: a call that the optimizer inlines still
  takes its step, and loops stay loops, so the count does not depend on
  `--no-opt`.
- **Inner loops can opt out**: `--outer-loop-steps f,...`
  (`TranslateOptions.OuterLoopSteps`) takes no step in the loops of the
  named functions that are nested in another of their loops; their outer
  loops and entries still take theirs. Name only functions whose inner
  loops always end, or an interrupt can wait for one. unkernel's CPU
  emulator (`kw_run`) runs a loop over the instructions of a block
  inside its loop over blocks: without the inner loop's step it runs 7
  to 23% faster under NativeAOT.

```csharp
m.SetStepLimit(10_000_000);
try
{
    m.run();
}
catch (WasmTrap t) when (t.Message == WasmTrap.StepLimit)
{
    // the guest ran out of budget
}
```

Calls into host functions take no steps.

**Steps at loops only.** `--loop-steps-only`
(`TranslateOptions.StepsAtLoopsOnly`, with `--step-budget`) keeps the
step budget, `Steps`, `SetStepLimit` and the slices, but counts only
passes of loop headers, in the instance: function entries take no step
and nothing is synced around calls. Runs stay deterministic (the same
code counts the same steps), but a count means passes of loops, not
calls plus passes, and code without loops (recursion included) runs on
until it reaches one. The functions of `--outer-loop-steps` keep the
count in a local, as an interpreter's dispatch loop wants. On unkernel's
SMP kernel under cs-linux's block JIT with 2 CPUs, a fork loop ran 3-4%
faster, `find` 2-9%, small files 3-8%, the interpreter 6-14%, and the
NativeAOT binary was 2.4 MB smaller.

**Interrupt only.** When the host needs only `Interrupt()` (no limit, no
count, no slices), translate with `--interrupt-checks`
(`TranslateOptions.InterruptChecks`) instead: each loop header reads a
flag and traps with "interrupted" when the host has set it, and a
`memory.atomic.wait` ends as with a step budget. Nothing runs at function
entries or around calls, and no count is kept, so it costs less: on
unkernel's Linux kernel under cs-linux's block JIT, a fork loop ran 9%
faster and `find` 10% faster than with `--step-budget`, and the NativeAOT
binary was 2 MB smaller per kernel. Code without loops (recursion
included) is not stopped until it reaches one. `--outer-loop-steps`
leaves out the checks of nested loops in the same way. It cannot be
combined with `--step-budget`, which notices an interrupt too.

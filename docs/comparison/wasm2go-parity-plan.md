# Plan: catching up with wasm2go

wasm2go invests in four areas that wasm2cs had left to the .NET
toolchain or not done: generation-time optimization, guard pages that
trap, CPU limits, and copy-on-write snapshots and fork. This page records
what was measured and the order of the work. Each step is a PR of its
own, with tests, benchmarks and the comparison rows updated.

## Target: NativeAOT first

The experience to match is go-linux's: one native binary. For C# that is
a NativeAOT single binary, so NativeAOT is the build every step is judged
on:

- A feature counts as done when it works in a NativeAOT binary with
  nothing beside it (no extra `.so`, no environment variables).
- Benchmarks report NativeAOT first, with the JIT and ReadyToRun next to
  it; NativeAOT must match or beat the JIT.
- An optimization is chosen for what it does to NativeAOT code. A JIT-only
  gain (such as staying under the MinOpts limits) comes second.

## Measurements

All on linux-x64, .NET 11.0.101, unkernel's Linux kernel
(`unkernel-up.wasm` v0.3.0, 15,395 functions) as linuxwasm2cs translates
it.

### Dead-code elimination

- wasm2cs now drops functions no root reaches (`--entry-exports`,
  `--keep-dead-funcs`, as wasm2go).
- The kernel loses **none**: it is linked with `--gc-sections`, its table
  holds 8,621 functions, and those reach the rest. The package size does
  not change. Modules not linked that way gain more.

### Methods the JIT does not optimize

Every method of the translated kernel compiled once with
`DOTNET_TieredCompilation=0` and `DOTNET_JitDisasmSummary=1`:

| | Methods |
|---|---:|
| FullOpts | 15,485 |
| MinOpts (over the JIT's size limits) | **14** |

- The 14 are the hot ones: `kw_run`, `a64_decode_exec`,
  `a64_jit_emit_emitOp` (308 KB of IL), `a64_jit_generic_fpFast`,
  `a64_jit_vec_decode`, `_start`, `kernel_clone`, and `MakeRef` (a
  switch of 8,621 cases).
- Their locals are few (22 to 76): the limits they pass are the
  instruction and basic-block counts, not the local count.
- ReadyToRun and NativeAOT compile them with full optimization (a
  precompiler never drops to MinOpts). `--outline` keeps them under the
  limits for the JIT, at the cost of copying variables in and out.

### Faults as traps

.NET 11 ends the process on an access violation outside the null page,
whatever the code catches. `DOTNET_legacyCorruptedStateExceptionsPolicy=1`
makes it catchable, but only as an environment variable: neither a
library nor `runtimeconfig.json` can set it.

A prototype that works without it:

1. A SIGSEGV handler of about 20 lines of C, installed after the
   runtime's, chained in front of it.
2. For a fault inside a linear memory's reservation, it sets a
   thread-local flag and rewrites the fault address to 0, then calls the
   runtime's handler.
3. The runtime raises a `NullReferenceException` at the faulting
   instruction; the entry point catches it when the flag is set and
   throws `WasmTrap` ("out of bounds memory access").

| | JIT | NativeAOT |
|---|---|---|
| 2,000 out-of-bounds reads, one thread | 2,000 traps, 10.8 µs each | 2,000 traps, 3.8 µs each |
| 4 threads × 500 | 2,000 traps | 2,000 traps |
| A real null dereference | a plain `NullReferenceException`, flag clear | same |

## Order of work

| # | Step | wasm2go | Status |
|---|---|---|---|
| 1 | Dead-code elimination | `reachability.go` | ✅ #23 |
| 2 | Guard pages that trap (JIT and NativeAOT, 64-bit Linux and macOS); then on by default | `linearmem_guard.go`, `memoryAccessTrap` | ✅ traps (#24), default (#25), memory64 (#27) |
| 3 | Cheaper bounds checks where they remain | `emit_memguard.go`, `emit_memloop.go` | 🟡 covered checks left out within straight-line code (#45); size in locals (#46), its reread kept out of `if` headers (#65); checks an earlier access of the same base local covers, left out across control flow (#71); loop-entry checks planned |
| 4 | Step budget and `Interrupt()` | `steps.go` | ✅ #26; `Interrupt()` checks without counting (`--interrupt-checks`, #79) and steps at loop headers only (`--loop-steps-only`, #81), the cheaper forms the kernels use |
| 5 | Generation-time optimization passes | `internal/ssa/pass`, `lower/inline.go` | ✅ MemOpt within straight-line code and threaded dispatch loops; tree passes: leaf inlining, ConstProp/copy propagation, folding, BranchFold, DCE, local sharing (#52, #54); selects as statements (#56); flow-sensitive dead stores with their loads (#61); cheap values of unchanged parameters recomputed where read (#63); calls of functions that always return one constant (Go's panic functions) leave that constant (#72); a second method for the entries into the middle of Go's dispatch loops, so loops have one entry (#75). Beyond wasm2go: selects on loop data without a branch (#84), small functions with slow-path calls inlined into loops (#85). A test kept in a local for a later branch moves into the branch (LLVM's rotated loops; the statements in between run on both edges). A random differential test covers the passes: loads and stores, `memory.grow`, globals, dispatch loops, `--bounds-checks` and `--outline` (#65–#68) |
| 6 | Copy-on-write snapshots and fork; restoring globals from a snapshot; a memory the host reserves up front and fills with an `InstallDataSegments` call | `sharedimage`, `proc_fork` | ✅ save and resume (#29), copy-on-write images and fork (#30), WASI `fork` (#33) |
| 7 | Large tables: element segments as constant data (wasm2go splits them into functions, 39 `InitElemSeg` for the kernel's ~8,600 entries); then a constant per `--table-calls` slot, the counterpart of `kwslots.go` | linuxwasm2go `InitElemSeg`, `kwslots.go` | ✅ segments (#28); slot constants from `--table-calls` (#31) |
| 8 | Guard traps on macOS (osx-x64, osx-arm64) and Windows (vectored exception handler) | guard traps on macOS | ✅ macOS in NativeAOT (#32) and under the JIT (#34); Windows, vectored exception handler (#47) |
| 9 | Hand-written bodies for hot leaf functions, chosen by CPU feature | `asm-overrides` (`internal/gcasm/asmoverride.go`) | ✅ C# overrides, `--cs-overrides` (#53) |

### 2. Guard pages that trap

Done:

- `native/wasm2cs_guard.c`, built with Wasm2Cs.Runtime on Linux and
  macOS: a shared library for the JIT, and a static one that
  `Wasm2Cs.Runtime.Aot.targets` links into a NativeAOT binary.
- A guarded `LinearMemory` registers its reservation; the export entry
  points turn the flagged `NullReferenceException` into `WasmTrap`, and
  `WasmTrap.From` does the same for hosts that call in other ways. The
  flag keeps a real null dereference, in host code too, what it is.
- Every spec script also runs without bounds checks, on guarded
  memories (222 of 222); `scripts/aot-smoke.sh` checks the traps in a
  NativeAOT binary run alone.

Then:

- Guarded by default, as wasm2go; `--bounds-checks` checks every access
  instead. Windows keeps the confinement but not the trap.
- Every guarded memory reserves 4 GiB, whatever its maximum, plus a
  4 GiB + 64 KiB guard. Before, a memory with a smaller maximum reserved
  only that maximum plus 4 GiB, and an access near 4 GiB with an offset
  near 4 GiB left the reservation (a test now covers it).

Next:

- Package the libraries per RID (linux-x64, linux-arm64, osx-x64,
  osx-arm64) in LinuxWasm2Cs, with the targets as `buildTransitive`.
- Windows: a vectored exception handler could do the same.
- macOS (done): NativeAOT takes faults as signals there
  too, but only SIGSEGV, and macOS reports an access to a `PROT_NONE`
  page as SIGBUS: the helper shows a guest fault to the runtime as
  SIGSEGV. CI runs the NativeAOT smoke on macos-latest (arm64); the
  Intel image has no wabt bottle. Under the JIT, CoreCLR takes faults as
  Mach exceptions on a thread-level port before any signal. The helper
  puts a port of its own in front of the runtime's, on each thread as it
  enters an export (`GuardTraps.EnterThread`), and relays every
  EXC_BAD_ACCESS to the runtime's port, with the address cleared for a
  guest fault. It relays through a reply port of its own: the kernel's
  reply port is a strict reply port, and a task that hands it on is
  killed. The smoke runs under the JIT too.
- ~~memory64: one compare with a constant limit, the guard covering the
  offset and width, as wasm2go does.~~ Done: a guarded memory64 reserves
  its limit (`LinearMemory.Limit`, the maximum or 64 GiB) plus the
  4 GiB + 64 KiB guard. `W.Ea64G` compares the address with the limit once
  when offset + width fit in the guard, and checks exactly otherwise.
  NativeAOT, a loop summing 2M i64 loads, 200 times: 193–270 ms guarded
  against 265–373 ms with `--bounds-checks` (about 25% faster).

### 3. Cheaper bounds checks

For hosts without guard pages (`--bounds-checks`):

- ~~Keep a memory's base and size in locals; reload them only after
  calls and `memory.grow` (today each access reads the size with
  `Volatile.Read`, which the JIT cannot hoist).~~ Done for memories
  that are not shared (another thread may grow a shared one): `W.EaS`
  compares with a local `S`, reread after every statement that may call
  and at the start of a catch. Go program, `--bounds-checks`, NativeAOT:
  `encoding/json` 60.3 → 53.0 ms, `compress/flate` 57.5 → 48.5 ms,
  `sort` 43.3 → 41.4 ms.
- ~~Drop a check that an earlier check of the same address covers.~~
  Done within straight-line code (wasm2go's `memGuardCoverage`): an
  access of the same address that ends no later than a checked one
  takes no check (`--bounds-checks`); in a guarded memory64, an earlier
  compare of the address covers every access whose offset and width fit
  the guard. A Go program with `--bounds-checks`, NativeAOT: 16% of the
  checks gone, `sort` 51.3 → 45.7 ms, `encoding/json` 65.4 → 59.5 ms,
  `compress/flate` 61.7 → 56.3 ms, map insert 103.9 → 96.6 ms.
- Check a strided loop once on entry.

### 4. Step budget and `Interrupt()`

- `--step-budget`: a step at each loop header and each call, counted in
  a local and drawn from the instance in slices of 65,536.
- `SetStepLimit(n)`, `Steps`, `Interrupt()` (any thread), with traps
  for "step limit reached" and "interrupted".
- Deterministic like wasm2go's; overhead measured on the kernel.
- Done: the count lives in a field of the instance (`__stepsLeft`),
  which keeps outlined regions, tail calls and exception handling
  simple. NativeAOT, kernel: about 10% on the shell loop, nothing
  measurable on `sha256sum`.
- Done: a function with a loop keeps the count in a local (`__sl`), as
  wasm2go does: read from the instance at its entry and after each call
  or catch, written back before each call, return and throw. A function
  without one takes its one step in the instance and keeps no local
  (with a local everywhere, the stores and reloads around calls cost
  what the loops gained). Kernel, against the field (cs-linux bench,
  paired runs): ReadyToRun, the interpreted shell loop 5%, process
  spawning 5% faster; NativeAOT, spawning 6%, `sort` 7%, files 3 to 6%,
  the shell loop 2%.

### 5. Generation-time optimization

wasm2cs translates the stack machine straight to C#. The passes wasm2go
runs need an intermediate form; it comes with the first pass that pays
for it, chosen by measurement on the cs-linux benchmarks (shell loop,
`dd | sha256sum`) under the JIT, ReadyToRun and NativeAOT:

- Redundant-load elimination and store-to-load forwarding over linear
  memory: the JIT assumes any unsafe store may alias any load.
- Constant propagation and branch folding.
- Inlining small leaf functions.
- For the JIT: outline cold regions of the 14 methods above instead of
  copying a frame in and out.

Measured (NativeAOT, x64):

- The kernel: 98% of the time is in `kw_run`'s dispatch loop, which is
  sensitive to register allocation and code layout, not to redundant
  work. Only 0.3% of its loads repeat one within straight-line code
  (LLVM removed the rest), and a local step counter as wasm2go keeps
  gave nothing. The passes below leave it unchanged.
- A Go program (`GOOS=wasip1`): every function is a loop with a
  `br_table` on the resume point at its top, and every Go jump goes
  through it.

Done:

- Memory facts in `FunctionEmitter` (wasm2go's MemOpt, the same alias
  rules: a store through another base may write anything, a store
  through the same base forgets what it overlaps, calls and labels
  forget everything). They drop 1.3% of the Go program's loads and
  nothing measurable in time.
- Threaded dispatch loops: `local.set $pc (i32.const k)` + `br $loop`
  goes to case k's target directly, with the step of the loop counted
  under `--step-budget`. 20 to 25% on `sort`, `encoding/json` and
  `compress/flate`. See [Performance](../performance.md#generation-time-optimization).

- Tree passes (`src/Wasm2Cs/Opt`): each function's wasm is read into a
  tree (operands as children, branches naming their target), optimized
  and written back as wasm, which `FunctionEmitter` translates as
  before, so SIMD, exception handling, the step budget, outlining and
  the bounds-check modes need nothing new. Passes: leaf-function
  inlining with wasm2go's limits (4 KiB body, 128 KiB body x sites,
  64 KiB per caller; tightened later: only callees of up to 24 bytes
  outside loops, and a caller grows by at most a quarter), constant and copy propagation over the structured
  control flow, integer folding and simplification, branch folding,
  unreachable code, dead stores, untargeted blocks, and local sharing
  (interval colouring of the locals the tree and the inliner add; without
  it a Go function went from 4 locals to 495 and ILC ran out of memory
  on the outlined build). The kernel: about 5% on a shell loop with
  `sha256sum` (inlining); the Go program: 1 to 3% (Go inlined already).
  `TreeOptimizerTests` compares random functions with and without the
  passes; it found four bugs of the passes and two of `FunctionEmitter`
  (a divisor made of constants that C# folds to zero; a signed division
  by -1 taken for pure) and one miscompile of the .NET 11.0.1 JIT itself
  (inlining, in code generated without the passes).

Not done: CSE (RyuJIT does it for pure expressions); facts across labels
(they need the control-flow graph); non-leaf inlining.

### 6. Copy-on-write snapshots and fork

First, saving and resuming (done): every generated class has
`SaveGlobals()` / `RestoreGlobals(words)` for its mutable number globals
(64-bit words, two for a v128), a constructor
`new Module(imports, InstanceInit.Resume)` that writes no data segment
and runs no start function, and a static `InstallDataSegments(memory)`
for a memory the host made (pre-sized, or an image to snapshot). This
is what linuxwasm2go's `NewFromSnapshot` and `InstallDataSegments` give
the kernel.

Then copy-on-write (done): `MemoryImage.Capture(memory)` writes the
memory's non-zero 64 KiB chunks into a sparse memfd, and
`image.NewMemory()` maps it `MAP_PRIVATE` over a fresh reservation
(guarded the same way). `LinearMemory.Fork()` is a capture plus one new
memory. `InstanceInit.DataInstalled` keeps a data-segment image's pages
shared. 100 memories from a 256 MiB image (64 MiB written): 1.1 ms,
against 4.2 s copying. Remaining:

- ~~`proc_fork` and the POSIX extension's `fork` in `Wasm2Cs.Wasi`~~
  Done: `WasiConfig.AllowFork`; the child instance runs
  `__wasip1_posix_extension_fork_child`, as in wasm2go. Its tables are
  made afresh from the element segments (wasm2go does not copy them
  either).
- macOS: a copy-on-write image through a file (`mkstemp`, unlinked)
  instead of a memfd.
- Use it in cs-linux's snapshots.

# Plan: catching up with wasm2go

wasm2go invests in four areas that wasm2cs had left to the .NET
toolchain or not done: generation-time optimization, guard pages that
trap, CPU limits, and copy-on-write snapshots and fork. This page records
what was measured and the order of the work. Each step is a PR of its
own, with tests, benchmarks and the comparison rows updated.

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
| 1 | Dead-code elimination | `reachability.go` | ✅ this PR |
| 2 | Guard pages that trap, on by default on 64-bit Linux and macOS | `linearmem_guard.go`, `memoryAccessTrap` | planned |
| 3 | Cheaper bounds checks where they remain | `emit_memguard.go`, `emit_memloop.go` | planned |
| 4 | Step budget and `Interrupt()` | `steps.go` | planned |
| 5 | Generation-time optimization passes | `internal/ssa/pass`, `lower/inline.go` | planned |
| 6 | Copy-on-write snapshots and fork | `sharedimage`, `proc_fork` | planned |

### 2. Guard pages that trap

- Ship the handler as a native library of `Wasm2Cs.Runtime`
  (`runtimes/<rid>/native`) for linux-x64, linux-arm64, osx-x64 and
  osx-arm64 (macOS also raises SIGBUS).
- Export entry points and calls into host functions turn the flagged
  `NullReferenceException` into `WasmTrap`; the flag keeps a host bug
  from becoming a trap.
- Where the library loads, memories are guarded and wasm32 accesses
  carry no check by default. Elsewhere (Windows for now) the code keeps
  the bounds checks. `--no-bounds-checks` stays as the explicit form.
- memory64: one compare with a constant limit, the guard covering the
  offset and width, as wasm2go does.

### 3. Cheaper bounds checks

For hosts without guard pages and for memory64:

- Keep a memory's base and size in locals; reload them only after
  calls and `memory.grow` (today each access reads the size with
  `Volatile.Read`, which the JIT cannot hoist).
- Drop a check that an earlier check of the same address covers.
- Check a strided loop once on entry.

### 4. Step budget and `Interrupt()`

- `--step-budget`: a step at each loop header and each call, counted in
  a local and drawn from the instance in slices of 65,536.
- `SetStepLimit(n)`, `Steps`, `Interrupt()` (any thread), with traps
  for "step limit reached" and "interrupted".
- Deterministic like wasm2go's; overhead measured on the kernel.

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

### 6. Copy-on-write snapshots and fork

- Back a linear memory with a memfd on Linux; a snapshot writes the
  written pages to an image, and new instances map it `MAP_PRIVATE`.
- Fork copies an instance: its memory copy-on-write, its globals and
  tables. This gives `proc_fork` and the POSIX extension's `fork` to
  `Wasm2Cs.Wasi`.
- Designed together with cs-linux's snapshots.

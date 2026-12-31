# wasm2go and wasm2cs: features

What each can do. How each does it is in [wasm2go-wasm2cs-implementation.md](wasm2go-wasm2cs-implementation.md). The versions compared and the symbols are in the [README](README.md).

## WebAssembly features

| Feature | wasm2go | wasm2cs | Notes |
| --- | --- | --- | --- |
| MVP (1.0) | ✅ | ✅ | |
| import/export of mutable globals | ✅ | ✅ | wasm2go imports globals since `#209`: a constant as a value, a variable as an address the host and other instances share, not in a module that starts threads |
| sign-extension | ✅ | ✅ | |
| non-trapping float-to-int | ✅ | ✅ | |
| multi-value | ✅ (since `#181`) | ✅ | |
| bulk memory (memory operations) | ✅ | ✅ | |
| bulk memory (table operations) | ✅ (since `#204`, `#207`) | ✅ | |
| reference types | ✅ (since `#195`, `#204`) | ✅ | funcref/externref, several tables, table.get/set/grow/size/fill. Both pass function references between instances and the host (wasm2go `#232`: a new Go value each time, so two cannot be compared) and share tables with them (wasm2go `#239`) |
| several tables | ✅ (since `#193`) | ✅ | |
| multi-memory | ❌ (refused since `#213`; translated wrongly before) | ✅ | wasm2cs passes the 48 multi-memory spec tests |
| memory64 | ✅ | ✅ | Both: one compare with a limit, the guard covering offset and width, left out where an earlier compare of the same address covers it. wasm2go compares with a constant of the module (`-memory64-max`), or with `-memory64-instance-limit` with each instance's limit (`NewWithWASIReserve`'s `reserveBytes`; shared memories too since v0.9.0), and takes a declared maximum above 2^47 bytes as none since `#236`; wasm2cs always with each instance's reservation (`Imports.MemoryReservePages`, or the imported memory's). Constant addresses and offsets past 4 GiB pass whole in both. The 8 spec tests pass, guarded and with `--bounds-checks` |
| table64 (i64-indexed tables, memory64 proposal) | ✅ (`call_indirect` since v0.8.0, the table instructions since `#233`) | ✅ | wasm2cs: `call_indirect`, `table.get`/`set` compare the 64-bit index with the size; the bulk operations and `table.grow` turn a value past 32 bits into one that traps or fails. The 10 wasm-3.0 table scripts and a script of indices past 32 bits pass |
| fixed-width SIMD (v128) | ✅ | ✅ | wasm2cs uses `Vector128<byte>`. The 58 SIMD spec tests pass. wasm2go has globals of the type v128 since `#192`. Neither supports relaxed SIMD |
| threads / atomics / shared memory | ✅ | ✅ | wasm2go runs wasi-threads on goroutines. wasm2cs provides the atomic instructions (sequentially consistent stores, #98) and wait/notify, and runs wasi-threads on .NET threads with `--wasi` and `Wasm2Cs.Wasi.WasiThreads`. The 4 threads spec tests pass |
| Several instances the host runs on one shared memory | ✅ since v0.9.0: `NewWithMemory` on the first instance's memory, then `JoinAgent`; `WaitNotify` and `Notify` for the host, `EndAgents` ends every wait, parked or to come | ✅ the same `LinearMemory` (`shared: true`) passed to each instance; the size and the wait queues are the memory's, so nothing joins them. `Atomics.WaitWhile`, `Notify` and `NotifyAll` for the host, `Interrupt()` to stop an instance. See [Copy-on-write instances](../memory-sharing.md#several-instances-on-one-shared-memory) |
| exception handling (legacy proposal: try/catch) | ✅ | ✅ | `try`/`catch`/`catch_all`/`rethrow`/`delegate`. A typed catch no exception can reach, which C++ makes for cleanup code, stopped wasm2go's translation before v0.9.1; wasm2cs keeps it as C# the exception never enters. wasm2cs passes the spec tests (4 legacy) |
| exception handling (exnref / try_table) | ✅ (since `#214`) | ✅ | `try_table`, `throw_ref`, `exnref`, tag import/export, and the legacy `try`/`catch`/`delegate`. wasm2cs passes the 12 spec tests |
| tail calls | ✅ (since `#187`, `#191`) | ✅ | wasm2go: a function that calls itself branches to its start, a call in a cycle of tail calls is recorded and made by a loop in the cycle's first caller, any other is a call and a return. wasm2cs runs them on a trampoline, and `return_call_indirect` does not grow the stack even across modules |
| extended constant expressions | ✅ (since `#184`, imported globals `#234`) | ✅ | `i32`/`i64` `add`, `sub`, `mul` and `global.get` of any earlier immutable global in global initializers and segment offsets. wasm2cs passes the 3 spec tests |
| function references | ❌ (refused, as are tables with an initial value) | ✅ | typed references `(ref null $t)` / `(ref $t)`, `call_ref`, `return_call_ref`, `ref.as_non_null`, `br_on_null`, `br_on_non_null`, tables with an initial value. A typed reference is held as a funcref (or externref): nullability and the function type are the validator's, so a non-null type is not checked again at a call or a link. wasm2cs passes the 26 spec tests |
| wide arithmetic (`i64.add128`, `i64.sub128`, `i64.mul_wide_s`, `i64.mul_wide_u`) | ✅ (since `#190`) | ❌ | wasm2cs refuses the opcodes |
| GC | ❌ | ✅ | rec groups, subtypes, struct and array types, i31, `ref.test`/`ref.cast`/`br_on_cast(_fail)`, `ref.eq`, `any.convert_extern`/`extern.convert_any`, array.new_data/new_elem/init_data/init_elem/copy/fill, GC constant expressions. Types are canonical across modules (iso-recursive: a rec group's canonical form gets one id in `TypeRegistry`, with its declared supertypes for casts and `call_indirect`). A struct is a `GcStruct` (numbers as bits in a `long[]`, references in an `object?[]`), an array a `GcArray<T>` over a .NET array of its storage type, an i31 an `I31` object; the .NET GC collects them. extern and any convert without wrapping. wasm2cs passes the 48 spec tests (no validator: `assert_invalid` is skipped, as for every proposal) |

## Input, output and API

| Item | wasm2go | wasm2cs |
| --- | --- | --- |
| Output language | Go (plus amd64/arm64 assembly) | C# |
| CLI | `wasm2go` | `wasm2cs` (can be packed as a dotnet tool) |
| Library API | `transpile.Translate` / `Transpile` | `Translator.Translate` |
| Output of a large module | a chain of packages once the bodies pass 1 MiB (`base/`, `p0/`, ...), each at most 64 KiB of wasm bodies (v0.8.1: bounds the memory a 32-bit pure-Go build takes) | split into `{Class}.Functions{N}.cs` every 4 MiB or so (one assembly; `--max-file-size`); functions in nested classes of about 64 KiB of wasm each (`--nested-class-size`), which Roslyn compiles in parallel (#90) |
| Data segments | `data.bin` embedded with `//go:embed` | `--data`: base64 in the source, the embedded resource `{Class}.data.bin`, or the same bytes deflate-compressed (`{Class}.data.deflate`, decompressed on first use); instances made together share one copy. Runs of 4 or more consecutive active segments at constant addresses are written by one call over a table of (address, length) pairs (#92) |
| name section | ❌ (named `FnN`) | ✅ (`F{index}_{name}`; `--no-names` turns it off) |
| Lines of the guest's source in traces, profiles and debuggers | ✅ since `#196` (`-dwarf-lines`: Go line directives from the module's DWARF; implies `-pure`, slower SIMD and memory64 code) | ❌ (methods are named after the wasm's functions) |
| Extracting custom sections | ❌ | ✅ (`--custom-section name=file`) |
| Passing imports | Go interfaces (functions, and since `#209` and `#239` globals and tables; names that collide in Go get a number, `#176`) | C# interfaces and the `Imports` class (functions, memories, tables, globals) |
| Exports | methods, or package functions; an exported global or table that `-entry-exports` names has an accessor | members marked `[WasmExport]`, `ExportedFunction(name)` / `ExportedGlobal(name)` |
| Visibility | ― | `--internal` |
| Host-replaceable functions | ❌ | ✅ (`--table-calls f,...`: the functions go into table 0 past its entries and direct calls to them go through those slots, so a host can swap in its own body) |
| Dead-code elimination | ✅ (`-entry-exports`, `-keep-dead-funcs`) | ✅ (`--entry-exports`, `--keep-dead-funcs`) |
| Gating functions | ❌ | ✅ (`--gate f=condition`: the function runs only while a C# condition holds and traps otherwise; `false` drops the body and what only it reached, #96) |
| Building the generated code | `go build` of the packages | `Wasm2Cs.Generated.targets` turns Roslyn's analyzers and source generators off for the generated project (`Wasm2CsKeepAnalyzers=true` keeps them, #92). See [Large modules](../large-modules.md) |
| Releases | git tags (v0.9.1) | git tags and GitHub releases from `<Version>` in `Directory.Build.props` (v0.1.0..v0.23.2, #99, #100); no NuGet package |
| Step limit and interruption | ✅ (`-step-budget`, `Interrupt()`) | ✅ (`--step-budget`, `SetStepLimit`, `Steps`, `Interrupt()`; steps at function entries and loop headers, where wasm2go counts calls and loop headers; `--loop-steps-only` counts at loop headers only, in the instance; `--outer-loop-steps f,...` leaves the inner loops of named functions (an interpreter's dispatch loop) uncounted; `--interrupt-checks` for `Interrupt()` alone, a flag read at loop headers). While threads of the guest run, an interrupt or the limit stops every thread in wasm2go (`#242`); in wasm2cs each thread is an instance with a budget of its own |
| Copy-on-write snapshots and forks of memory | ✅ (`NewSharedImage`, `NewSharedSnapshot`, `ForkMemory`; copy-on-write on Linux and other `mmap` platforms) | ✅ (`MemoryImage.Capture`, `NewMemory`, `LinearMemory.Fork()`; copy-on-write on 64-bit Linux, a copy elsewhere. See [Copy-on-write instances](../memory-sharing.md)) |
| Image of a memory the host writes | ✅ (`NewSharedMemoryImage(size, write)`, through an `io.WriterAt`; Linux and darwin) | ✅ (`MemoryImage.FromContent(pages, write)`, through a `MemoryImageWriter`; copy-on-write on 64-bit Linux, a copy elsewhere). Both write with `pwrite`, map the file only over the written ranges (gaps joined up to a quarter, at most 16 ranges) |
| Resuming an instance from a saved memory and globals | ✅ (`NewFromSnapshot` takes the memory, its size and the globals; `InstallDataSegments`) | ✅ (`new Module(imports, InstanceInit.Resume)` skips the data segments and the start function, `InstanceInit.DataInstalled` only the data segments; `SaveGlobals()` / `RestoreGlobals(words)` for the mutable number globals; static `InstallDataSegments(memory)`) |
| Bundled WASI implementation | ✅ (every preview1 function, the POSIX extension, host access denied by default) | ✅ (`Wasm2Cs.Wasi`: all 46 preview1 functions and wasi-threads, host access denied by default. `--wasi` generates the binding classes; without it the host implements the interfaces. memory64 guests are supported. The POSIX extension: all 84 functions (`fork` with `AllowFork`; IPC and raw system calls through `Ipc` and `Syscalls`). Details in [the WASI comparison](wasm2go-wasm2cs-wasi.md)) |
| WASI file systems | `HostFS(root)` (`os.Root`), `NewMemFS` | `HostFileSystem(root)` (resolves paths itself and refuses links out of the root), `MemoryFileSystem` (`AddSharedFile`: many file systems given one array, copied at the first write), an `IWasiFileSystem` of your own |

## Safety

| Item | wasm2go | wasm2cs |
| --- | --- | --- |
| Bounds-checked memory access | no check off 64-bit Linux/macOS/Windows (Go heap) | ✅ with `--bounds-checks` (each access checked by `W.Ea` / `W.Ea64`, or `W.EaS` against a size kept in a local for a memory that is not shared, unless an earlier check of the same address in straight-line code covers it) |
| Guard pages instead of bounds checks | ✅ by default on 64-bit Linux/macOS, and Windows since `#198`; faults become traps | ✅ by default; faults become traps on 64-bit Linux and macOS (a native helper, JIT and NativeAOT) and on Windows x64 and arm64 (a vectored exception handler, no helper library). Without the helper a fault ends the process, and accesses stay confined to the reservation |
| A recursion without end | ❌ no check: Go grows the goroutine's stack up to its limit (1 GB on 64-bit hosts), and passing that ends the process | ✅ with `--stack-checks`: a trap (`call stack exhausted`) while a margin of the thread's stack is left; without it a stack overflow ends the process. The check is in enough functions for every cycle of calls to pass one (1167 of CPython's 10141). See [Call depth](../security.md#call-depth) |
| Refusing invalid modules | ✅ since `#217`, `#219` and `#240`: declarations and function bodies are validated before the translation, and errors are returned, not panics (`#218`, `#224`) | 🟡 malformed binaries and some type errors are refused; there is no validator, so other invalid modules are translated (some then fail to compile as C#) |
| Nesting depth of an expression | limited since `#226` (deeper values go to variables) | not limited: a chain of 5,000 steps on one local is translated, one of 20,000 overflows the translator's stack |
| Trap type | a string panic and `memoryOutOfBounds` | the `WasmTrap` exception (with the spec's trap message) |
| Ordering of plain loads and stores across threads on arm64 | ❌ (plain Go loads and stores) | ✅ with `--ordered-memory`: acquire loads and release stores on arm64 hosts (a misaligned access next to a full barrier), plain accesses elsewhere. For shared-memory code without `atomic.fence` that assumes x86-like ordering, such as a multi-CPU Linux kernel |

## Performance and optimization

| Item | wasm2go | wasm2cs |
| --- | --- | --- |
| Optimization passes at generation time | ✅ ConstProp, CSE, DCE, MemOpt, leaf-function inlining and more, on SSA | ✅ on a tree form of the wasm: leaf-function inlining (wasm2go's limits), and inside loops small functions whose calls are on a slow path only (`--no-inline-calls` turns that off; wasm2go inlines leaves only), with `--inline-hint <bytes>` small functions that call others marked for the .NET compilers to inline (off by default), constant and copy propagation, folding, branch folding, dead code (unreachable code, dead stores, unused blocks, dead functions), local sharing; then MemOpt within straight-line code, jumps threaded through dispatch loops, and selects on data loaded inside a loop written without a branch (the .NET JIT makes no conditional move in loops) while the C# is written. Functions that start with Go's resume dispatch get a second method for resumed frames, so their loops have one entry (`--no-resume-split`). CSE of pure expressions is left to the .NET JIT, which does it. `--no-opt` / `--no-inline` turn them off. See [Performance](../performance.md#generation-time-optimization) and [the plan](wasm2go-parity-plan.md) |
| Outlining loops | ✅ (`-outline N`) | ✅ (`--outline N`, off by default; large blocks and loops become methods of their own) |
| Native code | the Go compiler's output shipped as assembly (gcasm; on amd64 at every `GOAMD64` since v0.9.1, a body per CPU level for functions with SIMD, a memory64 module's on Linux, macOS and, since `#198`, Windows only; since `#166` each `.s` file only includes a `.h` file with the bodies, where repeated instructions are named by macros); the direct-asm backend was removed in `#205` | precompiled with ReadyToRun / NativeAOT |
| Hand-written bodies for hot functions | ✅ assembly overrides (`-asm-overrides`: amd64/arm64 assembly per CPU feature, the lowered body as the fallback) | ✅ C# overrides (`--cs-overrides`: C# with hardware intrinsics per CPU feature, including `sse42` and `crc32` for the CRC32 instructions (#104), the translated body as the fallback; also functions named only in the name section, such as `__multi3`). See [C# overrides](../cs-overrides.md) |
| Large zero `memory.fill` | gives whole pages back (`madvise(MADV_DONTNEED)` on Linux, a fresh mapping on darwin) for 1 MiB or more over a private reservation | the same (`LinearMemory` not shared and not from an image; Linux and macOS). Every fill writes its first byte before the rest, so that on Linux a transparent huge page is not split by .NET's clear reading it first (v0.23.2, #109) |
| f16 lookup-table rewrite | opt-in (`-f16-table`): reads of the module's f16->f32 table become the conversion instruction, for a module whose builder states the table holds it | ― (reads stay reads) |
| Parallel generation | ❌ | ✅ (function bodies generated in parallel) |
| Profiling | pprof (guest functions are Go symbols) | dotnet-trace and the like (guest functions are .NET methods) |

## Tests

| Item | wasm2go | wasm2cs |
| --- | --- | --- |
| Official spec tests | 🟡 since `#243` CI translates the suite's modules and checks that the malformed and invalid ones are refused, with a list of the known exceptions; what the translated modules do is not run (hand-written WAT fixtures do that) | ✅ all of WebAssembly 2.0 (`wg-2.0`, 90 scripts) and SIMD (58), and the proposals (multi-memory 48, memory64 8, table64 11, tail-call 2, threads 4, exception handling 12, extended const 3, function references 26, GC 48) pass. The same tests run on the outlined translation (with `--ordered-memory`) and on guarded memories without bounds checks too; the SIMD ones also with hardware intrinsics turned off (the portable fallbacks) |
| Go programs (`GOOS=wasip1`) | 🟡 the program of `scripts/go-smoke.sh` (Go 1.27.5) is translated by 3b21217 (tried with `-pure`), and its output is the same as native Go's; 735abb9 stopped at `br_if 3: out of range`. Not tested in its CI | ✅ `scripts/go-smoke.sh` runs a Go program (sort, JSON, flate, maps, goroutines, stack growth, panics, math/big, regexp) in CI and compares its output with native Go's, with default options and with bounds checks, step budget and outlining |
| Rust programs (`wasm32-wasip1`) | ― | ✅ `scripts/rust-smoke.sh` runs a Rust program in CI the same way (default options; bounds checks, step budget and outlining) |
| Random differential tests of the optimizer | ❌ | ✅ generated modules (loads and stores, `memory.grow`, globals, dispatch loops, helpers with slow-path calls) give the same results with and without the passes, `--bounds-checks`, `--outline` and a step budget |
| CI | Linux (amd64 v2), arm64, a 32-bit host and Windows (the guarded memory), coverage of 83% or more | Linux x64 (tests and spec tests, NativeAOT guard-trap smoke test, Go and Rust programs), macOS arm64 (tests, spec tests and the guard-trap smoke test: the AdvSimd paths) and macOS x64 (tests). The kernel's boot tests are in linuxwasm2cs and cs-linux |

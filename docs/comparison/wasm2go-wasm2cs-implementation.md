# wasm2go and wasm2cs: implementation

How each does it. What each can do is in [wasm2go-wasm2cs-features.md](wasm2go-wasm2cs-features.md). The versions compared are in the [README](README.md).

## Translation pipeline

| Stage | wasm2go | wasm2cs |
| --- | --- | --- |
| Reading the binary | hand-written parser; function bodies kept as bytes and read later with `InstrReader` (`internal/wasm`) | hand-written parser; function bodies kept only as ranges (`BodyStart`/`BodyEnd`) (`src/Wasm2Cs/Wasm`) |
| Intermediate representation | SSA, with a dominator tree and a verifier (`internal/ssa`) | a Binaryen-like tree per function for the optimizer (`src/Wasm2Cs/Opt`), turned back into wasm; C# is then written straight from the instructions (`FunctionEmitter`) |
| Optimization | SSA passes (ConstProp, BranchFold, CSE, MemOpt, DCE and more) and leaf-function inlining | each function's wasm goes through a tree form (`src/Wasm2Cs/Opt`) and back: leaf-function inlining, and inside loops small functions whose calls are on a slow path only, constant and copy propagation, folding, branch folding, dead code and local sharing; unreachable functions are dropped (direct calls, tail calls and `ref.func` from the start function, element segments, globals and exports); memory facts within straight-line code (redundant loads, stores forwarded to loads) and jumps threaded through dispatch loops while the C# is written; a `select` inside a loop whose condition reads data the loop loaded or got from a call is written `b ^ ((a ^ b) & -(c ? 1 : 0))` (the .NET JIT makes no conditional move in loops); a function that starts with Go's resume dispatch loop gets a second method (`F{n}__resume`) for resumed frames; CSE of pure expressions is left to RyuJIT/ILC |
| Writing the code | SSA → `go/ast` → formatted output | strings built and written |
| Parallelism | none | function bodies generated in parallel with `Parallel.For` |
| Native code | runs `go build -gcflags=-S` at generation time and ships its output as `.s` (gcasm); also direct-asm, with its own register allocation | the output is plain C#; when speed matters it is precompiled with ReadyToRun / NativeAOT |
| Hand-written bodies | asm overrides: a JSON manifest names exports and `.s` bodies per CPU feature; a frameless stub branches on the CPU feature variables, the lowered body is the fallback; the loader rejects calls (`internal/gcasm/asmoverride.go`) | C# overrides: the same manifest shape with `.cs` bodies, naming exports or (`function`) names from the name section; a method under the function's name tests `IsSupported` / `IsHardwareAccelerated` and calls the body with the memory base and size, the translated body (`__Wasm`) is the fallback; C# is not parsed, so the no-call rule is the project's (`src/Wasm2Cs/CodeGen/CsOverrides.cs`) |

## Function bodies

| Item | wasm2go | wasm2cs |
| --- | --- | --- |
| Operand stack | SSA values; `internal/emit/hoist.go` decides whether each goes in a `vN` local or into an expression | folded into expressions; values with side effects or traps go into temporaries per depth (`i{d}` `j{d}` `f{d}` `d{d}` `r{d}`) |
| Locals | SSA values | `l{n}` |
| Control flow | back to if/else, labelled `for` and `switch`; goto for irreducible CFGs and deep nesting | labels and `goto` throughout; `br_table` is `switch` |
| Branch values | SSA φ | assigned to the temporary of the target's depth, then `goto` |
| Functions | `FnN(m *Module, ...)` | static methods `F{index}_{name}(Class m, ...)` |
| SIMD | v128 is `[2]uint64`; instructions are helper calls, in assembly on amd64/arm64 (`internal/codegen/helpers`) and Go elsewhere; SIMD instructions are also fused and unrolled on SSA (`simdfuse`, `simdunroll`) | `v128` is `Vector128<byte>`; instructions are methods of the runtime's `Simd` class (`Simd.I32Add(a, b)` and so on), which use .NET's `Vector128` API: `Vector128.Shuffle` for `shuffle`/`swizzle` (the emitter writes the one-operand form when the constant lanes all come from one operand), `AddSaturate`/`SubtractSaturate`, `NarrowWithSaturation`, `Min`/`Max` with NaN lanes quieted, `ConvertTo*`; SSE2/SSSE3 and AdvSimd intrinsics where wasm's meaning needs them (`avgr_u`, `q15mulr_sat_s`, `dot`), with portable fallbacks; v128 values without side effects are folded into expressions |
| Tail calls | not supported | a trampoline: a function with `return_call` is split into its body `{function}_tc` and a wrapper. The body puts the callee and arguments in the thread's `TailCall` and returns, and the wrapper runs the pending calls in a loop. The callee's body (`FuncRef.TailFn`) is what is called, so a chain of any length does not grow the stack. Per-signature thunks `TT_{sig}` read the arguments back and call |
| Integer arithmetic | helpers (`i32_div_s` and others) check division by zero and overflow; identity helpers stop constant folding | C# operators inside `unchecked`; division by zero and overflow become .NET exceptions, turned into traps at the boundary; constant expressions are avoided with `W.DivZero32` and the like |
| Float to integer (saturating) | helpers | .NET 9's saturating conversions, as they are |
| Float to integer (trapping) | helpers check the range | `W` helpers check the range |
| min/max, NaN | helpers handle NaN and -0 | `W.Min` / `W.Max` / `W.Promote` / `W.Demote` quiet sNaNs |
| Large functions | loop outlining, large constant offsets gathered into tables | `--outline N` moves large blocks / loops of functions above N bytes of wasm into `{function}_o{n}(m, ref frame)`. The largest are chosen first, greedily, and regions do not nest. Variables pass through a frame struct per function: only those the region uses go in, and only those it writes that are live outside (judged by stack depth) come out. The result is 0 to fall through, k to branch to the k-th outer label, -1 to return. Off by default: MinOpts is avoided with ReadyToRun / NativeAOT (outlining is slower ahead of time, by the copying in and out) |

## Memories, tables and globals

| Item | wasm2go | wasm2cs |
| --- | --- | --- |
| Linear memory | a `[]byte` and an `unsafe.Pointer` to it | `LinearMemory` (native memory reserved with mmap or VirtualAlloc) |
| Access | `*(*T)(unsafe.Add(base, uintptr(uint32(addr)+off)))`; base held in a local and read again after a grow | by default: `*(T*)(M + (uint)a + off)` on a guarded memory. With `--bounds-checks`: an address checked by `W.Ea(...)`. memory64: `W.Ea64G(M, L, a, off, size)`, one compare of the address with the reservation's limit `L`, the guard after it covering the offset and width (an offset past the guard gets an exact check); with `--bounds-checks`, `W.Ea64(...)` against the current size |
| Plain accesses on arm64 | plain loads and stores | plain by default; with `--ordered-memory` through `Ordered`: `Volatile.Read`/`Volatile.Write` (LDAR/LDAPR, STLR) on arm64 when naturally aligned, a plain access next to a full barrier when not; `AdvSimd.IsSupported` folds, so x64 code is unchanged |
| Atomic instructions | helpers on `sync/atomic` (`atomicEA` checks bounds and alignment) | the `Atomics` class: loads/stores with `Volatile`, 32/64-bit read-modify-writes with `Interlocked`, 8/16-bit ones with a compare-and-swap loop. An address off its natural alignment traps with `unaligned atomic` |
| wait / notify | a parking lot per module (address → channel); compare and register under the same lock as notify; a wait on unshared memory returns not-equal (1) | a queue per address (a global `Monitor`); compare and register under the same lock as notify, so nothing is missed; a wait on unshared memory traps, as the spec says |
| memory64 reservation | ― | a limit of 2^48 pages; the reservation is at most 64 GiB by default, and a grow past it returns -1 |
| Guard region | reserves up to the limit with PROT_NONE, plus a 4 GiB + 64 KiB guard; faults become traps through `debug.SetPanicOnFault` | reserves 4 GiB (whatever the maximum), plus a 4 GiB + 64 KiB guard. Faults become traps on 64-bit Linux/macOS: the native helper `wasm2cs_guard` (a SIGSEGV/SIGBUS handler in front of the runtime's, linked into a NativeAOT binary) rewrites a fault inside a registered reservation to address 0 and marks the thread, the runtime raises `NullReferenceException`, and each export turns it into `WasmTrap` when the mark is set (`GuardTraps.Take()`) |
| Growing memory | commits pages within the reservation (the heap version grows the array) | `mprotect` within the reservation |
| Tables | `[]any` (table 0 only) | `Table`, whose elements are `TableEntry` (function pointer, instance, type id) |
| Element segments | split into `InitElemSeg` functions | function indices as a constant `ReadOnlySpan<int>` (assembly data), turned into entries by `Refs` in a loop |
| call_indirect | `m.t0[idx].(func(*Module, …) …)(m, …)`; a type mismatch is the Go type assertion's panic | compares type ids (`TypeRegistry`), then calls through `delegate*<object, ...>`; calls across instances work |
| Globals | `Module` fields `gN` | ordinary fields; imported ones, and exported mutable ones, are `GlobalCell<T>` |
| Data initialization | `data.bin` with `//go:embed` | base64, or copied from an embedded resource by the constructor |

## Imports, exports and traps

| Item | wasm2go | wasm2cs |
| --- | --- | --- |
| Imports | an interface per import module (such as `EnvImports`); function imports only | a nested interface per import module (such as `IUnkernel`); memories, tables and globals are properties of the `Imports` class |
| Exports | methods; wrappers that return errors save and restore mutable globals and `recover` | instance members marked `[WasmExport("name")]` |
| WASI | the implementation of the imported preview1 functions is written with the generated code (`wasip1_native_*.go`, with build constraints per OS); `NewWASI(WASIConfig)` → `NewWithWASI` | the implementation is a library apart from the translation, `Wasm2Cs.Wasi` (`WasiPreview1`, each function a virtual method taking `LinearMemory` and the wasm arguments and returning the errno). `--wasi` generates only `WasiImports` (and `WasiThreadsImports` for wasi-threads), which implement the generated interfaces and forward with `m.Mem0`. An import whose type differs from preview1's traps when called. Details in [the WASI comparison](wasm2go-wasm2cs-wasi.md) |
| Traps | string panics, `memoryOutOfBounds{}` | `WasmTrap`; .NET exceptions (division by zero, overflow, out of range) are converted by the caller with `WasmTrap.From` |
| Step budget | a local count per function, stored around calls; a step at each call and at the targets of backward branches; `stepsOut` hands out slices of 65536 | a local count (`__sl`) in functions with a loop, read from the instance field `__stepsLeft` at entry and after calls and catches, written back before calls, returns and throws; functions without a loop decrement the field at entry; a step at each function entry and loop header; `StepBudget.Out` (`Next` for the local) hands out slices of 65536, enforces the limit and notices `Interrupt()` (a volatile flag). `--loop-steps-only`: a step at loop headers only, counted in the instance field (no local synced around calls, except in the functions of `--outer-loop-steps`, whose inner loops take no step). `--interrupt-checks`: no count, the volatile flag read at loop headers |
| Exception handling | `panic(&wasmExc{...})` and a pending flag | throws the .NET exception `WasmException` (tag and an array of values). `try_table` and the legacy `try` become C# `try`/`catch`, with tags compared in exception filters (`when`); a catch clause puts the values in the target's temporaries and does `goto`. `exnref` is the exception object itself. The legacy `delegate` writes the id of the target try into the exception and rethrows, and the tries in between let it pass with their filters (a delegate to the caller wraps the whole function in a try that clears the id). Traps are `WasmTrap`, so wasm's catch does not catch them. Functions with exception handling are not outlined |

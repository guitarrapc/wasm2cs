# wasm2go and wasm2cs: implementation

How each does it, in short. What each can do is in [wasm2go-wasm2cs-features.md](wasm2go-wasm2cs-features.md); the versions compared are in the [README](README.md). The options and passes are described in [docs/cli.md](../cli.md) and [docs/performance.md](../performance.md).

## Translation pipeline

| | wasm2go | wasm2cs |
| --- | --- | --- |
| Parser | hand-written, with a validator of declarations and function bodies (`#217`, `#219`); bodies read later | hand-written, no validator; bodies kept as byte ranges |
| Optimizer's form | SSA with a dominator tree and a verifier | a Binaryen-like tree per function, turned back into wasm |
| Optimizations | ConstProp, BranchFold, CSE, MemOpt, DCE, leaf inlining | inlining, constant/copy propagation, folding, dead code, local sharing, unreachable functions dropped; load/store forwarding while writing C#. CSE is left to RyuJIT/ILC |
| Output | SSA → `go/ast` → formatted Go | C# written as text, functions in parallel |
| Native code | ships the Go compiler's assembly (`.s`, gcasm) | plain C#; precompile with ReadyToRun or NativeAOT |
| Hand-written bodies | asm overrides per CPU feature (JSON manifest) | C# overrides, same manifest shape, `IsSupported` tests |

## Function bodies

| | wasm2go | wasm2cs |
| --- | --- | --- |
| Operand stack, locals | SSA values, given the shortest free names once the function is built (v0.9.1; `vN` before); a variable and its copy share one (`#228`) | folded into expressions; temporaries per stack depth; locals `l{n}` |
| Control flow | structured if/for/switch; goto when irreducible, or when a block that several paths join at would be copied (v0.8.1), blocks laid out so that jumps to the next statement drop out (v0.9.1) | labels and `goto`; `br_table` is `switch`: each block once |
| Functions | `FnN(m *Module, …)` | static `F{index}_{name}(Class m, …)` in nested classes `F_0`, `F_1`, … (#90), their frames not zeroed (`SkipLocalsInit`) |
| SIMD | `[2]uint64` and helper calls; on amd64 and arm64 assembly, since `#251` written by wasm2go for most functions with SIMD (its own instruction selection and register allocation, vectors in registers) | `Vector128<byte>` and .NET's `Vector128` API, SSE/AdvSimd intrinsics where wasm needs them |
| Tail calls | a branch for a call to itself; a loop in the first caller for a cycle; a plain call otherwise (`#187`, `#191`) | trampoline: the stack does not grow |
| Call depth | Go's growing stacks, no check | with `--stack-checks`, some functions compare the stack pointer with the thread's limit (`StackGuard`): those that call through a table, a reference or an import, one or more in each cycle of direct calls left, and the middle of a run of more than 24 calls without a check |
| Integer arithmetic | helpers check zero divisors and overflow | C# operators; .NET exceptions become traps at the boundary |
| Float conversions, min/max | helpers | .NET's saturating conversions; `W` helpers for trapping ones and NaN |
| Large functions | loop outlining, constant tables | `--outline N` (off by default: NativeAOT and ReadyToRun do not need it) |

## Memories, tables and globals

| | wasm2go | wasm2cs |
| --- | --- | --- |
| Linear memory | `[]byte` + `unsafe.Pointer`; on a 32-bit host growth past 2 GiB returns -1 (v0.9.0) | `LinearMemory`: native memory reserved with mmap or VirtualAlloc; a reservation larger than a 32-bit host's address space is refused when the memory is made, and growth past the reservation returns -1 |
| Access | pointer arithmetic on the base; memory64 checks are one condition each, left out where a dominating check on the same root, or an earlier one at a higher constant address, covers the access (v0.8.1) | pointer arithmetic on a guarded memory; `--bounds-checks` checks instead; memory64 compares with the reservation's limit; a check is left out where an earlier one in straight-line code on the same address, or at a constant address whose access ends no earlier, covers it |
| Guard region | 4 GiB + 64 KiB guard; faults become traps (Linux, macOS, and Windows since `#198`) | the same; faults become traps through a native signal handler (Linux, macOS) or a vectored handler (Windows) |
| arm64 ordering | plain accesses | plain; `--ordered-memory` makes them acquire/release |
| Atomics | `sync/atomic` in line: the pointer is computed at the access and passed to a small helper the Go compiler inlines (one instruction for full-width add, sub, and, or, xchg; a CAS loop on the word for xor, cmpxchg and 8/16-bit lanes); a misaligned access traps (full-width accesses and read-modify-writes since `#247`) | `Volatile` and `Interlocked` in line: the pointer is computed at the access and passed to a small helper the JIT inlines; loads `Volatile.Read`, stores `Interlocked.Exchange` (sequentially consistent, #98); full-width read-modify-writes and 8/16-bit xchg and cmpxchg are `Interlocked` intrinsics (the JIT picks the instruction: LOCK XADD, XCHG, CMPXCHG on x64, LSE atomics on arm64), xor and 8/16-bit add, sub, and, or, xor a CAS loop on the lane; a misaligned access traps, as the spec says |
| wait / notify | parking lot per module, shared by joined instances (`JoinAgent`, v0.9.0); unshared wait returns 1 | queue per address; unshared wait traps (as the spec says) |
| Tables, `call_indirect` | `[]any` per table, Go type assertion; a table shared with the host or other instances is a pointer to a struct of its elements and maximum (`#239`) | `Table` of {function pointer, instance, type id}; one compare of the index with the array's length, type ids compared, call through `delegate*`; active element segments' references made on first use (`Table.InitLazy`, #97), the subtype check out of line (#96) |
| Globals | fields; an imported variable is a pointer the host gives (`#209`) | fields; imported or exported mutable ones are `GlobalCell<T>` |
| Data | `data.bin` via `//go:embed` | base64 or an embedded resource (deflated with `--data`); runs of active segments as one `W.InitActiveRun` (#92) |

## Imports, exports and traps

| | wasm2go | wasm2cs |
| --- | --- | --- |
| Imports | an interface per import module: a method for each function, global and table (`#209`, `#239`) | a nested interface per import module; memories, tables, globals as properties |
| Exports | methods that recover panics | members marked `[WasmExport]` |
| WASI | generated with the module | a separate library (`Wasm2Cs.Wasi`); `--wasi` generates only the glue ([details](wasm2go-wasm2cs-wasi.md)) |
| Traps | string panics | `WasmTrap` |
| Step budget | count per function, slices of 65,536 | the same idea (`StepBudget`); `--loop-steps-only`, `--interrupt-checks` for cheaper variants |
| Exception handling | panics and a pending flag | .NET exceptions (`WasmException`), tags matched in exception filters |

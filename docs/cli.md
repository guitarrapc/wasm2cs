# Command-line reference

```sh
wasm2cs -i module.wasm -o Generated -n MyApp.Wasm -c Module
wasm2cs -i module.wasm -o Generated --wasi
wasm2cs -i kernel.wasm -o Generated --data resource
```

The output shape (one file or several, data inline or as a resource,
WASI bindings) is chosen by the flags below; nothing else is needed.

## Input and output

| Flag | Description |
|---|---|
| `-i`, `--input` | Input wasm file (required). |
| `-o`, `--output` | Output directory (required): `{Class}.cs`, plus `{Class}.Functions{N}.cs` parts for a large module. Existing files are overwritten but never removed: generate with another version or other options into an empty directory, since a part no longer written would still be compiled. |
| `-n`, `--namespace` | Namespace of the generated code (default: `Wasm`). |
| `-c`, `--class` | Name of the generated class (default: `Module`). |
| `--data` | Where data segments go: `inline` (base64 in the source, the default), `resource` (`{Class}.data.bin`, to embed with that `LogicalName`) or `resource-deflate` (the same bytes deflate-compressed, `{Class}.data.deflate`, decompressed when an instance first needs them). Instances made at the same time share one copy of the bytes: passive segments are slices of it. |
| `--custom-section` | `<name>=<file>`: also write the custom section `<name>` to `<file>`. |
| `--internal` | Make the generated types internal. |
| `--no-names` | Do not use the name section for method names. |

## Sandbox

| Flag | Description |
|---|---|
| `--bounds-checks` | Check every memory access against `memory.size`. By default a wasm32 memory is a guarded `LinearMemory` (a 4 GiB reservation plus a guard) and its accesses carry no check: an out-of-bounds access is a `WasmTrap` on 64-bit Linux, macOS and Windows, and ends the process elsewhere. Use it for 32-bit hosts. See [Security model](security.md#memory-confinement). |
| `--no-bounds-checks` | The default; accepted for older scripts. |
| `--stack-checks` | Trap (`call stack exhausted`) before a recursion overflows the host's stack, which would end the process. See [Security model](security.md#call-depth). |
| `--inline-hint <bytes>` | Mark functions whose body is at most this many bytes of wasm with `AggressiveInlining`, for the .NET compilers to inline small functions that call others (the translator inlines only those that call nothing). Larger machine code for fewer calls: 48 is a good value for a C program of many small functions. Default 0. |
| `--step-budget` | Count steps, for `SetStepLimit`, `Steps` and `Interrupt()`. See [Security model](security.md#cpu-limits). |
| `--loop-steps-only` | With `--step-budget`, take steps at loop headers only, counted in the instance: no step at function entries and no count kept in locals around calls (the functions of `--outer-loop-steps` still keep one). Cheaper, still deterministic. See [Security model](security.md#cpu-limits). |
| `--ordered-memory` | Plain loads and stores as acquire loads and release stores on arm64 hosts (`Ordered`; misaligned ones next to a full barrier), plain on x86. For code that shares a memory between threads and relies on x86-like ordering, such as a kernel whose barriers are compiler barriers only. |
| `--interrupt-checks` | Without counting steps, check for `Interrupt()` at each loop header: cheaper than `--step-budget`, with no `SetStepLimit` or `Steps`. Not with `--step-budget`. See [Security model](security.md#cpu-limits). |
| `--outer-loop-steps <f,...>` | With `--step-budget` (or `--interrupt-checks`), count no step (or check) in the loops of these functions that are nested in another of their loops: for functions whose inner loops always end, such as an interpreter's loop over the instructions of a block inside its loop over blocks. See [Security model](security.md#cpu-limits). |
| `--wasi` | Also write `{Class}.Wasi.cs`: `{Class}.WasiImports` for `wasi_snapshot_preview1`, `{Class}.WasiPosixImports` for wasm2go's POSIX extension and `{Class}.WasiThreadsImports` for wasi-threads, all implemented by `Wasm2Cs.Wasi`. See [WASI runtime](wasi.md). |

There is no flag for a memory64 module's limit, as wasm2go's
`-memory64-max` and `-memory64-instance-limit`: each instance compares
its memory64 accesses with its own memory's reservation, which the host
sets (`Imports.MemoryReservePages`, 64 GiB at most by default). See
[Security model](security.md#memory-confinement).

## Code generation

| Flag | Description |
|---|---|
| `--max-file-size` | Approximate size of each generated file, in MiB (default: 4). See [Large modules](large-modules.md#split-files). |
| `--nested-class-size` | Wasm code per nested class of functions, in KiB, which Roslyn compiles in parallel (default: 64; 0 keeps every function in the module's class). See [Large modules](large-modules.md#nested-classes). |
| `--outline` | Outline blocks and loops of functions above this wasm size, in bytes, into methods of their own (0 disables, the default; 16000 suits JIT-only builds). See [Large modules](large-modules.md#outlined-blocks). |
| `--no-opt` | Skip the generation-time optimizations: the tree passes (inlining, constant and copy propagation, folding, dead code, local sharing), redundant loads, stores forwarded to loads and covered bounds checks within straight-line code, the memory size kept in a local under `--bounds-checks`, and jumps threaded through dispatch loops. See [Performance](performance.md#generation-time-optimization). |
| `--no-inline` | Keep calls of small leaf functions as calls (the other optimizations stay). |
| `--no-inline-calls` | Inline only leaf functions, not small functions that make calls on a slow path. See [Performance](performance.md#generation-time-optimization). |
| `--no-resume-split` | Keep one method per function. By default a function that starts with a dispatch loop on its first parameter and has loops gets a second method for the entries into the middle of it (Go's resumed goroutines). See [Performance](performance.md#resume-entries). |
| `--entry-exports` | Comma-separated exported functions the class exposes, and the roots of dead-code elimination (`NONE` for none; every export by default). See [Large modules](large-modules.md#dead-code-elimination). |
| `--keep-dead-funcs` | Translate every function, also those no root reaches. |
| `--cs-overrides` | Path of a [C# override](cs-overrides.md) manifest: C# bodies that replace exported functions, chosen by CPU feature, with the translated body as the fallback. |
| `--gate` | `<function>=<condition>`, repeatable: the function (by name-section or export name) runs only while the C# condition holds, and traps (`unreachable`) otherwise; it is never inlined. For code the host never enters, such as an emulator's own JIT when the host offers none: under NativeAOT a condition ILC folds (`System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported`) drops the rest of the body and what only it calls from the binary. `false` translates the body as the trap alone, so the functions only it reaches are left out of the C# as well. |
| `--table-calls` | Comma-separated functions to put in table 0 past its entries, in order, with direct calls to them made through those entries, so that a host can replace them. The class gets a constant per slot (`TableCallSlotsStart`, and `KwRunSlot` for `kw_run`). |

## Diagnostics

| Flag | Description |
|---|---|
| `-h`, `--help` | Print the usage. |

The command prints the number of functions, files and kilobytes written
to stderr. The library's `TranslateOptions` mirrors these flags;
`--custom-section` is the command's own (`Parser.Parse` gives a
module's custom sections).

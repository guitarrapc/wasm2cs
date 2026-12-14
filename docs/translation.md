# Supported WebAssembly and how it is translated

## Supported features

- WebAssembly 2.0 core: mutable globals, non-trapping float-to-int conversion, sign
  extension, multi-value, bulk memory and reference types.
- Fixed-width SIMD (`v128` as `Vector128<byte>`, all 236 instructions; relaxed SIMD is
  not supported).
- Threads: shared memories, atomic loads, stores and read-modify-writes (`Volatile` and
  `Interlocked`), `memory.atomic.wait32/wait64/notify` and `atomic.fence`. The host
  starts threads (e.g. for wasi-threads); instances can share a `LinearMemory`.
- Multi-memory, memory64 (always bounds checked) and tail calls (`return_call`,
  `return_call_indirect`, in constant stack space across modules).
- Exception handling, both the current proposal (`try_table`, `throw`, `throw_ref`,
  `exnref`) and the legacy one (`try`/`catch`/`catch_all`/`rethrow`/`delegate`), with tag
  imports and exports. Exceptions are .NET exceptions (`WasmException`); traps are never
  caught by WebAssembly handlers.
- Imports and exports of functions, memories, tables and globals.
- Not yet supported: relaxed SIMD, GC and function references.

## How it is translated

- Each function becomes a static method.
- The operand stack is folded into C# expressions. Values that must be kept are
  stored in typed temporaries.
- Blocks, loops and branches become labels and `goto`. `br_table` becomes `switch`.
- Bodies run inside `unchecked`. .NET's saturating float-to-int conversion
  provides `trunc_sat`.
- Division-by-zero and overflow exceptions are mapped to wasm traps.
- `call_indirect` checks the signature id and calls through a function pointer.
- Imports become interfaces that the host implements. Exports become instance members
  marked `[WasmExport]`.

## Spec tests

The tests run the official WebAssembly 2.0 core and SIMD spec scripts (tag `wg-2.0`, converted with
wabt's `wast2json`), and the multi-memory, memory64, tail-call, threads and exception-handling scripts of
WebAssembly/testsuite (at the commit wabt 1.0.37 pins), against translated and
Roslyn-compiled modules:

```
scripts/prepare-spectest.sh            # writes .cache/spectest
WASM2CS_SPECTEST_DIR=$PWD/.cache/spectest dotnet test Wasm2Cs.slnx
```

All 222 scripts pass (90 core, 58 SIMD, 48 multi-memory, 8 memory64, 2 tail-call, 4
threads, 12 exception handling including the legacy instructions), once as is and
once with every block and loop outlined. A module that cannot be translated fails its
script. Without `WASM2CS_SPECTEST_DIR` the spec tests are skipped.


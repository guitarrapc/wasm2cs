# C# overrides

A C# override lets the project that produced a wasm module supply the
C# body of one of its functions, named by export or by the module's
name section. wasm2cs wraps the body in a
fixed ABI, keeps the translated body as the portable fallback, and
dispatches at runtime on the CPU features the body declares. The
translator never learns what the function computes; it only checks that
the manifest describes the module truthfully.

The mechanism exists for one situation: a leaf compute function whose
wasm shape the translator and the .NET compilers cannot yet turn into
competitive machine code, typically one that the hardware intrinsics of
`System.Runtime.Intrinsics` would make several times faster. It is not
a way to bypass the wasm execution model, and every override should be
paired with the wasm2cs issue that would make it unnecessary. When
wasm2cs can translate the function well from the wasm, delete the
override.

## What a body may do

The contract keeps a body inside the wasm execution model:

- **Linear memory only, through the parameters.** The body receives the
  base of memory 0 (`byte* mem`) and its current size in bytes
  (`ulong size`). Every access range must be checked against the size
  before the first load or store of that range, and a miss must jump to
  the `ovr_oob` label (`goto ovr_oob;`), which wasm2cs appends: it
  throws the same `WasmTrap` the translated code raises. Nothing outside
  `[mem, mem+size)` may be read or written. Locals and `stackalloc`
  scratch are fine.
- **No calls into the module or the host.** The body gets no instance:
  no module functions, globals, tables or imports. Calls to
  `System.Runtime.Intrinsics`, `System.Numerics` and `Math` are the
  point of an override; nothing else should be called. wasm2cs does not
  parse C#, so this rule is the project's to keep.
- **Same meaning as the wasm function.** Under the module's own
  semantics, or under the rounding the project has explicitly accepted
  (fused multiply-add, accumulation order). The project's tests must
  check the override against the translated body.
- **A leaf with one entry that returns.** wasm2cs writes the method
  header; the body ends with `return` (falling off the end reaches
  `ovr_oob`).

## Manifest

```json
{
  "version": 1,
  "memory64": false,
  "functions": [
    {
      "export": "my_dot",
      "params": ["i32", "i32", "i32"],
      "result": "f32",
      "bodies": [
        {"feature": "avx2",      "file": "my_dot_avx2.cs"},
        {"feature": "dotprod",   "file": "my_dot_dotprod.cs"},
        {"feature": "vector128", "file": "my_dot_vector128.cs"}
      ]
    }
  ]
}
```

- `memory64` must match memory 0 of the module (it decides the width of
  address arguments).
- `export` must name an exported, module-defined function whose
  signature is exactly `params` / `result` (`result` omitted or `null`
  when there is none).
- `function`, in place of `export`, names a function that need not be
  exported by its name in the module's name section; exactly one
  function must have that name. It is for runtime helpers that a
  toolchain links into the module, such as compiler-rt's `__multi3`
  (a 128-bit multiply that some builds implement as a shift-and-add
  loop), where `Math.BigMul` is the whole body. Value types: `i32`, `i64`, `f32`, `f64`. The
  function must not make tail calls, and must not also be in
  `--table-calls`.
- `feature` is one of, in the order they are tried: x64 `avx512`
  (`Avx512BW`), `avx2`, `sse42` (`Sse42.X64`: the CRC-32C
  instruction), `sse4` (`Sse41`); arm64 `dotprod` (`Dp`), `crc32`
  (`Crc32.Arm64`), `neon` (`AdvSimd`); portable `vector256`, `vector128`
  (`Vector256`/`Vector128.IsHardwareAccelerated`); and `any`. A body
  listed for a feature runs only when the CPU reports it; an `any` body
  replaces the translated body entirely; otherwise the translated body
  remains the fallback.
- `file` is the body, resolved relative to the manifest.

Pass the manifest with `wasm2cs --cs-overrides <path>` (or
`TranslateOptions.CsOverrides`, built in code or with
`CsOverrideManifest.Load`). The exports it names are kept out of line
by the inliner so every call reaches the dispatching method.

## ABI

wasm2cs emits, per body:

```csharp
private static <result> F<index>_<name>__<feature>(byte* mem, ulong size, <params>)
{
    unchecked
    {
        <body>
    }
ovr_oob:
    throw new WasmTrap(WasmTrap.MemoryOutOfBounds);
}
```

Parameters are named `l0`, `l1`, ... after their position and have the
C# type of their value type (`int`, `long`, `float`, `double`). The
result is the method's return value. Pointer-typed parameters are wasm
addresses: add `mem` after checking the range. The file is in the
generated class, which is `unsafe` and imports `System`,
`System.Numerics`, `System.Runtime.Intrinsics` and `Wasm2Cs.Runtime`;
name `System.Runtime.Intrinsics.X86` and `.Arm` types in full or with
an alias.

Labels inside the body are method-local; `ovr_oob` is reserved for
wasm2cs.

## Dispatch

Under the function's own name wasm2cs emits a method that tests the
declared features in the order above (`IsSupported` and
`IsHardwareAccelerated` are constants to the JIT and cached flags under
NativeAOT) and calls the first body whose feature the CPU has; with
none it calls the translated body, emitted as `F<index>_<name>__Wasm`.
Calls inside the module, exports, `call_indirect` and the function's
`FuncRef` all go through that method. With `--step-budget` a call that
runs a body counts one step, as a function without loops does; the body
itself counts none, so keep bodies bounded by their input.

## Verification the project owes

wasm2cs validates structure, not meaning. The project that ships
overrides is responsible for:

- a numeric test of every body against a reference (and against the
  translated body `F<index>_<name>__Wasm`, so the override never
  drifts from the wasm), on every input length class the function
  handles (vector body, tails, zero);
- running that test on hardware that has the declared features, or
  skipping the level explicitly when it cannot;
- recording, per override, the wasm2cs issue that tracks translating
  the function from the wasm instead.

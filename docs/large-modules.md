# Large modules

A wasm build of a whole system holds tens of megabytes of code. A naive
translation produces one C# file that Roslyn compiles slowly, and
methods too large for the .NET JIT to optimize. wasm2cs shapes its
output so that the module builds, and so that it runs at full speed.

| Problem | What wasm2cs does |
|---|---|
| One huge source file is slow to edit, diff and compile | [splits the output into files of about 4 MiB](#split-files) |
| The functions are generated one by one | generates function bodies in parallel |
| The .NET JIT compiles very large methods without optimization (MinOpts) | [outlines large blocks and loops](#outlined-blocks), or precompiles with ReadyToRun or NativeAOT |
| Unused code is still compiled | not handled: [no dead-code elimination](#dead-code-elimination) yet |
| Data segments bloat the source | stores them in an embedded resource (`--data resource`) |

## Split files

Output is one class split across partial files (pass `-o`):

```
<output>/
├── <Class>.cs              imports, exports, constructor, tables, data
├── <Class>.Functions0.cs   function bodies, part 0
├── <Class>.Functions1.cs   function bodies, part 1
├── ...
└── <Class>.Wasi.cs         with --wasi
```

- Every part is in the same assembly, so calls between them are plain
  static method calls.
- `--max-file-size` sets the size of a part (4 MiB by default).
- unkernel's Linux kernel, 15,395 functions, is about 53 MB of C# that
  Roslyn compiles in about 75 seconds.

## Dead-code elimination

wasm2cs translates every function of the module. Unlike wasm2go it has
no roots option and does not drop unreachable functions.

## Outlined blocks

The .NET JIT compiles a method over its size limits without
optimization. `--outline <bytes>` moves large blocks and loops of
functions above that wasm size into methods of their own, so that no
method reaches the limits:

- Each call into an outlined region copies the variables it uses in and
  out of a frame struct.
- That costs more than it saves once the code is compiled ahead of
  time, so leave it off (the default) for ReadyToRun and NativeAOT
  builds; 16000 suits builds that run on the JIT only.
- The spec tests run once as is and once with every block and loop
  outlined.

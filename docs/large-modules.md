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
| Unused code is still compiled | [drops unreachable functions](#dead-code-elimination) |
| Data segments bloat the source | stores them in an embedded resource (`--data resource`) |
| A table of thousands of functions makes a huge constructor | [stores element segments as constant data](#element-segments) |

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

- Functions unreachable from the roots are not emitted. A function is
  reached by a direct call, a tail call or `ref.func` from a function
  that is.
- Roots are the start function, every function of an element segment
  (`call_indirect` can reach any table entry), every function a global
  refers to, and the exports.
- `--entry-exports a,b` narrows the export roots (`NONE` for none), and
  also limits the export members of the class.
- `--keep-dead-funcs` turns the elimination off.
- A module linked with `--gc-sections` has little left to drop:
  unkernel's Linux kernel loses none of its 15,395 functions, since
  8,621 of them are table entries and the rest are reached from those.

## Element segments

An element segment of function indices is one collection literal of
`int`s, a span over the assembly's image, that `Refs` turns into the
table entries in a loop:

```csharp
W.TableInitActive(Tab0, 1U, Refs([12, 13, 14, ...]));
```

- The constructor stays small. unkernel's Linux kernel has 8,621 table
  entries: its constructor was 156 KB of IL (one `Ref(i)` call per
  entry) and took 101 ms to JIT; it is now 1.6 KB and 1 ms.
- A segment of expressions (`ref.null`, `ref.func`, globals) is still an
  array of expressions.
- `Ref(i)` makes a function's reference once, in `MakeRef`: a switch on
  `i / 512` that calls `MakeRef0`, `MakeRef1`, ..., each a switch over
  512 function indices. One switch over every function was 1.3 MB of
  native code for the kernel, and NativeAOT on arm64 miscompiles a
  method that large (its jump table's address comes out wrong).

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

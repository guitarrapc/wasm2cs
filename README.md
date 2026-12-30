# wasm2cs

**Compile WebAssembly into plain C#: no wasm runtime, no native library, no code generated at run time.**

`wasm2cs` is an ahead-of-time compiler from a WebAssembly binary to C#
source, in the spirit of [wasm2go](https://github.com/goccy/wasm2go).
A module becomes a class that the .NET compiler and runtime optimize
like any other code: it is compiled with your project, precompiled by
ReadyToRun or NativeAOT, and reaches nothing of the host that you did
not hand it.

```mermaid
flowchart LR
    S["C / C++ / Rust"] -->|"wasi-sdk etc."| W["module.wasm"]
    W --> T(["wasm2cs"])
    T --> G["C# source<br/>+ Wasm2Cs.Runtime"]
    G -->|"dotnet publish"| B["ReadyToRun or NativeAOT binary"]
```

## Features

| Feature | What you get |
|---|---|
| **[Sandboxed memory](docs/security.md#memory-confinement)** | Linear memory lives in a guarded address-space reservation. An out-of-bounds access traps and never reaches host memory, with **zero per-access checks** for wasm32, also in a NativeAOT single binary. (64-bit Linux, macOS and Windows, JIT and NativeAOT; `--bounds-checks` checks every access instead) |
| **[Deny-by-default WASI](docs/wasi.md)** | `Wasm2Cs.Wasi` implements all 46 functions of WASI preview1, wasi-threads, memory64 guests and 74 of the 84 functions of wasm2go's POSIX extension (sockets, host commands, signals, FIFOs, `fork`). The guest starts with no arguments, no environment, no files, no network and no process spawn; each one is a property of `WasiConfig` you set. |
| **[Deterministic CPU limits](docs/security.md#cpu-limits)** | A step budget stops a runaway guest after an exact amount of work; `Interrupt()` stops it from any thread (`--step-budget`). |
| **[Call depth](docs/security.md#call-depth)** | A recursion without end is a trap, not a stack overflow that ends the process (`--stack-checks`). |
| **[Copy-on-write instances](docs/memory-sharing.md)** | Capture an initialized instance once with `MemoryImage`; every new instance maps it copy-on-write and re-runs nothing (`LinearMemory.Fork()`; Linux, a copy elsewhere). |
| **[Builds at any size](docs/large-modules.md)** | Output is split into files of about 4 MiB, and large blocks and loops can be outlined into methods of their own (`--outline`) to stay under the JIT's size limits. Functions nothing reaches are left out. A Linux kernel of 15,395 functions (about 53 MB of C#) compiles as one assembly. |
| **Plain C#, precompiled** | Each wasm function is a static method. `dotnet publish` compiles it ahead of time with ReadyToRun, or into one binary with NativeAOT. |
| **[Native speed, instant start](docs/performance.md)** | No engine compiles the module at start-up, and a call into it is a C# method call. Unkernel's Linux kernel, translated by each, runs a guest shell loop in 2.3 s under NativeAOT against 2.5 s for wasm2go. |
| **[Modern WebAssembly](docs/comparison/wasm2go-wasm2cs-features.md)** | SIMD, threads and atomics, exception handling (current and legacy), tail calls, multi-memory, memory64, bulk memory, reference types, extended constant expressions, function references, GC (structs, arrays, i31, casts). |
| **[Spec-tested](#development)** | 222 official spec scripts pass on guarded memories, with bounds checks, and with every block and loop outlined. |
| **Replaceable calls** | `--table-calls` routes direct calls to the functions you name through table slots, so a host can put its own code in front of them. |
| **Few dependencies** | Generated code references only `Wasm2Cs.Runtime`, plus `Wasm2Cs.Wasi` when translated with `--wasi`. |

## Motivation

.NET has no good way to embed a large native library: P/Invoke needs a
native build for every platform you ship, and a wasm runtime brings a
native engine of its own that compiles the module in each process.
wasm2cs moves that work to build time, so what ships is just .NET code.

| | Wasm runtime for .NET (e.g. Wasmtime) | wasm2cs |
|---|---|---|
| Start-up | the engine compiles (or loads) the module in every process | the module is already .NET code: ReadyToRun or NativeAOT compiled it |
| Calling the module | crosses a host/guest boundary | a C# method call |
| Native code | a native engine for each supported platform | wherever .NET runs, x64 and arm64 |
| Profiling and stack traces | guest code is outside .NET's view | guest functions are .NET methods, visible to `dotnet-trace` and the debugger |
| Loading a module at run time | **yes** | no: the module is fixed at build time |

Use a wasm runtime when modules arrive at run time. Use wasm2cs when
the module is part of your program.

## Built with wasm2cs

| Project | What it is |
|---|---|
| [cs-linux](https://github.com/guitarrapc/cs-linux) | A Linux machine inside a .NET process: unkernel's Linux kernel translated to C# |

## Related projects

[goccy/wasm2go](https://github.com/goccy/wasm2go) is the project wasm2cs
follows: the same idea, with Go as the output. Its own README compares
it with the other wasm-to-Go translator.

| | goccy/wasm2go | wasm2cs |
|---|:---:|:---:|
| Output | Go, plus amd64/arm64 assembly | C# |
| Out-of-bounds protection | guard pages, no per-access check (wasm32) | guard pages, no per-access check (wasm32); `--bounds-checks` for a check on every access |
| CPU limit / interruption | ✅ step budget, `Interrupt()` | ✅ step budget, `Interrupt()` |
| WASI | ✅ preview1, deny-by-default, POSIX extension (sockets, `fork`/`exec`, signals) | ✅ preview1 and wasi-threads, deny-by-default, POSIX extension (all 84 functions, `fork` included) |
| Copy-on-write snapshots and forks | ✅ | ✅ `MemoryImage`, `LinearMemory.Fork()` (Linux; a copy elsewhere), WASI `fork` |
| Large modules | ✅ automatic package chain | ✅ split files in one assembly, `--outline` |
| Dead-code elimination | ✅ | ✅ |
| Optimization passes at generation time | ✅ on SSA | ✅ on a tree form of the wasm: leaf inlining, constant and copy propagation, branch folding, dead code, local sharing, MemOpt within straight-line code, threaded dispatch loops |
| SIMD | ✅ | ✅ |
| Exception handling | legacy `try`/`catch` | ✅ legacy and `try_table`/`exnref` |
| Threads and atomics | ✅ | ✅ |
| memory64 | ✅ | ✅ one compare with each instance's reservation limit; the guard covers offset and width |
| Multi-value, multi-memory, reference types, function references, GC, tail calls, extended const | ❌ | ✅ |
| Official spec test suite | ❌ hand-written fixtures | ✅ |
| Library API | ✅ `transpile` package | ✅ `Translator` |

As of December 2026 (goccy/wasm2go v0.8.0). Every row, with notes, is in
[docs/comparison](docs/comparison/README.md).

## Install

No package is published yet. Build the command from source and install
it as a .NET tool:

```sh
git clone https://github.com/guitarrapc/wasm2cs
cd wasm2cs
dotnet pack src/Wasm2Cs.Cli -c Release -o nupkg
dotnet tool install --global --add-source nupkg Wasm2Cs.Cli
```

Or run it in place with `dotnet run --project src/Wasm2Cs.Cli --`.

Requirements: the .NET 11 SDK, on Linux, macOS or Windows, x64 or arm64.
Linear memory is reserved with mmap or VirtualAlloc.

## Usage

**1. Translate**

```sh
# writes Generated/Module.cs, plus Generated/Module.Functions{N}.cs parts for a large module
wasm2cs -i module.wasm -o Generated -n MyApp.Wasm -c Module
```

Compile `Generated/` into a project that references `src/Wasm2Cs.Runtime`
and sets `<AllowUnsafeBlocks>true</AllowUnsafeBlocks>`.

**2. Call it from C#**

```csharp
var m = new MyApp.Wasm.Module(new MyApp.Wasm.Module.Imports()); // nothing imported: the guest gets nothing of the host
int result = m.add(1, 2);                                        // every wasm export is a member
```

Each import module is an interface the host implements (`env` becomes
`Module.IEnv`, passed as `Imports.Env`).

**3. Grant only what the guest needs**

Translated with `--wasi`, a WASI module gets its imports from
`Wasm2Cs.Wasi`:

```csharp
using Wasm2Cs.Wasi;

using var wasi = new WasiPreview1(new WasiConfig
{
    Args = ["prog", "input.txt"],
    Stdout = Console.OpenStandardOutput(),
    Preopens = [WasiPreopen.HostDirectory("/data", "/srv/data")], // confined to this directory
});
var module = new MyApp.Wasm.Module(new MyApp.Wasm.Module.Imports
{
    WasiSnapshotPreview1 = new MyApp.Wasm.Module.WasiImports(wasi),
});
int exitCode = wasi.Run(module._start);
```

All flags: [docs/cli.md](docs/cli.md).

### As a library

```csharp
using Wasm2Cs;
using Wasm2Cs.CodeGen;

var wasm = File.ReadAllBytes("module.wasm");
Translator.TranslateToDirectory(wasm, "Generated", new TranslateOptions
{
    Namespace = "MyApp.Wasm",
    ClassName = "Module",
});
```

`TranslateOptions` mirrors the CLI flags. `Translator.Translate` returns
the sources in memory instead.

## Documentation

| Page | Covers |
|---|---|
| [Security model](docs/security.md) | memory confinement, host access, call depth, CPU limits |
| [Copy-on-write instances](docs/memory-sharing.md) | memory images, snapshots and forks |
| [Large modules](docs/large-modules.md) | split files, dead-code elimination, outlined blocks |
| [WASI runtime](docs/wasi.md) | `WasiConfig` reference |
| [Performance](docs/performance.md) | benchmarks and their conditions |
| [Command-line reference](docs/cli.md) | every flag |
| [C# overrides](docs/cs-overrides.md) | supplying a hand-written C# body for a function |
| [Comparison with wasm2go](docs/comparison/README.md) | features, implementation and WASI, row by row |
| [GitHub Actions](docs/github-actions.md) | the workflows, `actions.lock`, and how to update an action |

## Development

```sh
scripts/prepare-spectest.sh                                  # fetch and convert the spec tests into .cache/spectest (wabt, wasm-tools)
WASM2CS_SPECTEST_DIR=$PWD/.cache/spectest dotnet test Wasm2Cs.slnx   # run every test
scripts/build-wasi-fixture.sh                                # rebuild the WASI test guests (tests/Wasm2Cs.Tests/Fixtures/wasi)
scripts/aot-smoke.sh                                         # guard traps in a NativeAOT single binary and under the JIT
scripts/go-smoke.sh                                          # a Go program (GOOS=wasip1) against native Go; needs go
scripts/rust-smoke.sh                                        # a Rust program (wasm32-wasip1) against its native build; needs cargo
```

Without `WASM2CS_SPECTEST_DIR` the spec tests are skipped.

## License

MIT — see [LICENSE](LICENSE).

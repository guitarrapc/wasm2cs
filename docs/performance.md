# Performance

Generated code is .NET code compiled by Roslyn and by the .NET JIT,
ReadyToRun or NativeAOT. Compared with running the same module in a
wasm runtime, two costs disappear:

- **Cold start**: no compilation of the module when the program starts,
  once it is precompiled with ReadyToRun or NativeAOT.
- **Call overhead**: a call into the module is a C# method call.

## wasm2cs vs wasm2go

One wasm module, unkernel's Linux kernel with its emulated arm64
processor, translated by each and run by cs-linux and go-linux. Times
measured inside the guest, on x64.

| Workload | wasm2go (go-linux) | wasm2cs, `dotnet run` (JIT) | wasm2cs, ReadyToRun | wasm2cs, NativeAOT |
|---|---:|---:|---:|---:|
| shell loop, 20,000 iterations | 2.5 s | 3.5 s | **2.2 s** | 2.3 s |
| `dd 8M \| sha256sum` | 1.3 s | 1.8 s | **1.0 s** | **1.0 s** |

- Use ReadyToRun or NativeAOT: the emulator's dispatch functions are
  very large, and the JIT alone compiles them without optimization.
- No comparison with a wasm runtime for .NET has been measured yet.

## Generation-time optimization

On by default (`--no-opt` turns them off), and judged by NativeAOT:

- **Memory facts** (wasm2go's MemOpt): within straight-line code, a
  load of bytes that were just loaded or stored, at the same base,
  offset and width, takes the value it already has. A store through
  another base, a call, a label or any other memory operation forgets
  them. The .NET JIT cannot do this itself: it assumes any unsafe store
  may write any address.
- **Covered bounds checks**: with `--bounds-checks`, and in a guarded
  memory64, an access whose check an earlier check of the same address
  in straight-line code implies takes none (wasm2go's
  `memGuardCoverage`). A memory that is not shared keeps its size in a
  local, reread after calls, instead of reading it at every check.
- **Threaded dispatch loops**: a loop that starts with a `br_table` on a
  local, as Go's `GOOS=wasip1` output has in every function, jumps
  straight to a case when the local was just set to a constant, instead
  of through the switch.

A Go program (`GOOS=wasip1`, Go 1.24) run in NativeAOT, x64, median of
5 runs (`GO_SMOKE_BENCH=1 scripts/go-smoke.sh` runs a similar one, with
native Go beside it):

| Workload | `--no-opt` | default | Native Go |
|---|---:|---:|---:|
| `sort.Ints`, 300,000 | 49.2 ms | **39.3 ms** | 25 ms |
| `encoding/json` round trip, 5,000 records | 49.2 ms | **40.4 ms** | 14 ms |
| `compress/flate`, 1 MiB | 52.2 ms | **40.8 ms** | 26 ms |
| `crypto/sha256`, 4 MiB | 27.1 ms | 26.2 ms | 2.7 ms |
| map insert, 400,000 | 78.9 ms | 77.0 ms | 35 ms |

The kernel above is C compiled by LLVM, which has already removed what
these passes find: it runs the same with or without them.

## Build time

See [Large modules](large-modules.md#split-files).

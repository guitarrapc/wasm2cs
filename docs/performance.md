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

## Build time

See [Large modules](large-modules.md#split-files).

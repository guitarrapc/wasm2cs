# WASI runtime


`src/Wasm2Cs.Wasi` is an implementation of all 46 functions of WASI preview1
(`wasi_snapshot_preview1`). It is a library of its own: generated code depends on it only
when translated with `--wasi`. Without `--wasi` the host implements the generated
interface itself, as before.

```csharp
using Wasm2Cs.Wasi;

using var wasi = new WasiPreview1(new WasiConfig
{
    Args = ["prog", "input.txt"],
    Stdout = Console.OpenStandardOutput(),
    Preopens = [WasiPreopen.HostDirectory("/data", "/srv/data")],
});
var module = new MyApp.Wasm.Module(new MyApp.Wasm.Module.Imports
{
    WasiSnapshotPreview1 = new MyApp.Wasm.Module.WasiImports(wasi),
});
int exitCode = wasi.Run(module._start);
```

The guest gets nothing of the host unless the configuration gives it:

| | `new WasiConfig()` | to give it |
| --- | --- | --- |
| arguments, environment | none | `Args`, `Environment` |
| stdin | end of file | `Stdin` (a `Stream`) |
| stdout, stderr | discarded | `Stdout`, `Stderr` |
| files | none: no directory is preopened | `Preopens`: `MemoryFileSystem`, `HostFileSystem` (`WasiPreopen.HostDirectory`), or an `IWasiFileSystem` of your own |
| clocks | the system's (monotonic counts from the `WasiPreview1`'s creation) | `TimeProvider` |
| `random_get` | the cryptographic generator | `Random` (for repeatable runs) |
| sockets | none (preview1 cannot open one) | `Sockets`: sockets the host opened, such as a listener for `sock_accept` |

`WasiConfig.FromHost(args, preopens...)` gives the process's environment and standard
streams, and still no files but the preopens named.

- Paths: `WasiPreview1` resolves `.`, `..` and symbolic links itself, and refuses a path
  or link that leads out of a preopened directory (`ENOTCAPABLE`); absolute link targets
  are refused too. On Linux `HostFileSystem` also holds the root open and works with
  `openat`-style calls that never follow a link, so a directory swapped for a link while
  the guest runs cannot lead out; there hard links work and inode numbers are the host's.
  Elsewhere it uses full paths checked before each call (hard links with .NET 11's
  `File.CreateHardLink`): give a guest a directory that nothing else changes while it runs.
- `proc_exit` throws `WasiExitException`, which `Run` turns into the exit code.
- Every function is `virtual`, taking the guest's `LinearMemory` and its wasm arguments
  and returning the errno, so a host can derive from `WasiPreview1` and replace what it
  needs (a console, devices) and keep the rest.
- `poll_oneoff` waits for stdin and sockets to be ready, and a clock's wait never ends early.
- `proc_raise` takes the signal's default action: ignored ones do nothing, the others end
  the guest (`WasiSignalException`; `Run` returns 128 + the signal).
- wasi-threads: a module that imports `wasi.thread-spawn` also gets
  `{Class}.WasiThreadsImports`. Pass it `new WasiThreads(wasi)`: each thread is a new
  instance sharing the guest's memory, run on a .NET thread. An `exit` or trap in any thread
  ends the guest.
- memory64 guests: every function has a `*64` form taking its arguments as i64, with
  pointers and sizes of 8 bytes; `--wasi` binds such imports to it.
- wasm2go's own POSIX extension ABI (`wasip1_posix_extension`, for guests built with a C
  library that uses it): `--wasi` also generates `{Class}.WasiPosixImports`. 73 of its 84
  functions are implemented: dup and close-on-exec, pipes, FIFOs, modes and owners, flock, sockets
  the guest opens, commands of the host (spawn, exec, wait, kill), signal handlers and
  timers, ids, users, uname, syslog and time zones. Each reaches the host only when
  `WasiConfig` allows it (`AllowConnect`, `AllowListen`, `AllowResolve`, `AllowCommand`,
  `Users`, `System`, `Syslog`). A signal the guest handles interrupts a waiting `poll_oneoff`,
  `waitpid` or `flock` (EINTR). Not included: fork, setuid, System V IPC and
  syscall (ENOSYS). See [the WASI comparison](comparison/wasm2go-wasm2cs-wasi.md)
  (in Japanese).


# WASI runtime

When the input wasm imports `wasi_snapshot_preview1` and is translated
with `--wasi`, `wasm2cs` emits the bindings that connect the module to
`Wasm2Cs.Wasi`, a .NET implementation of every preview1 call. This page
is the reference for configuring it.

| | |
|---|---|
| Dependencies | `Wasm2Cs.Wasi` and the .NET base class library only |
| Platforms | every OS .NET runs on; on Linux, host directories are confined with `openat`-style calls |
| Default | the guest gets **nothing** of the host: see [Defaults](#defaults) |
| Entry points | `new WasiPreview1(WasiConfig)`, then `new Module.WasiImports(wasi)` and `wasi.Run(module._start)` |

Contents:

- [Quick start](#quick-start)
- [Generated files](#generated-files)
- [Defaults](#defaults)
- [`WasiConfig` at a glance](#wasiconfig-at-a-glance)
- [Opting in to host access](#opting-in-to-host-access)
- [Network and exec hooks](#network-and-exec-hooks)
- [Filesystem (`Preopens`)](#filesystem-preopens)
- [Process identity (`Identity`)](#process-identity-identity)
- [Clock (`TimeProvider`)](#clock-timeprovider)
- [Signals](#signals)
- [Children, fork and exec](#children-fork-and-exec)
- [Host databases and numbering](#host-databases-and-numbering)
- [File locks and FIFOs](#file-locks-and-fifos)
- [Terminals](#terminals)
- [Threads and memory64](#threads-and-memory64)

## Quick start

```csharp
using Wasm2Cs.Wasi;

using var wasi = new WasiPreview1(new WasiConfig
{
    Args = ["prog"],
    Stdout = Console.OpenStandardOutput(),
    Preopens = [WasiPreopen.HostDirectory("/data", "/srv/data")],
});
var module = new MyApp.Wasm.Module(new MyApp.Wasm.Module.Imports
{
    WasiSnapshotPreview1 = new MyApp.Wasm.Module.WasiImports(wasi),
});
int exitCode = wasi.Run(module._start);
```

`Run` calls the entry point and turns `proc_exit` (`WasiExitException`)
and a signal that ends the guest (`WasiSignalException`, 128 + the
signal) into the exit code.

## Generated files

`--wasi` writes `{Class}.Wasi.cs` next to the main file, with a class
for each import module the guest uses:

- `{Class}.WasiImports` for `wasi_snapshot_preview1`;
- `{Class}.WasiPosixImports` for wasm2go's POSIX extension
  (`wasip1_posix_extension`), for guests built with a C library that
  uses it;
- `{Class}.WasiThreadsImports` for wasi-threads (`wasi.thread-spawn`).

Without `--wasi` the host implements the generated import interfaces
itself.

## Defaults

The guest gets only what the configuration names. `new WasiConfig()`
gives it:

| Resource | Default configuration |
|---|---|
| Arguments, environment | none |
| stdin | end of file |
| stdout, stderr | discard what is written |
| Filesystem | none: no directory is preopened |
| Sockets | none: preview1 cannot open one, and the POSIX extension's `connect`, `bind` and `getaddrinfo` are refused |
| Process spawn | denied (`EACCES`) |
| `Identity` | pid 1, parent 0, user and group 0, no supplementary groups |
| Clocks | the system's; monotonic and CPU time count from the `WasiPreview1`'s creation |
| `random_get` | the host's cryptographic generator |
| `Users`, `System`, `Services`, `Syslog` | none: a lookup finds nobody, `uname` and `syslog` fail with `ENOSYS` |
| Time zone | UTC |

## `WasiConfig` at a glance

| Property | Controls | Host-backed value |
|---|---|---|
| `Args`, `Environment`, `Stdin`, `Stdout`, `Stderr` | arguments, environment, standard streams | `WasiConfig.FromHost(args)` |
| `Preopens` | the directories the guest finds open at fd 3 and up | `WasiPreopen.HostDirectory(guest, host)`, `MemoryFileSystem` |
| `Sockets` | sockets the guest finds open after the preopens (a listener for `sock_accept`, a connection) | sockets the host opened |
| `AllowConnect` | `connect` and datagram sends to an address | a delegate of the embedder |
| `AllowListen` | `bind`, and `listen` of a socket that was not bound | a delegate of the embedder |
| `AllowResolve` | `getaddrinfo` of a host name | a delegate of the embedder |
| `AllowCommand` | `posix_spawn` and `exec` of a host command | a delegate of the embedder |
| `InProcessCommand` | commands that run in this process instead of as a host program | a delegate of the embedder |
| `AllowFork` | `fork` (`proc_fork`): a copy of the instance | `true` |
| `Identity` | `getpid`, `getuid`, `getgroups`, ... | supplied by the embedder |
| `ProcessChanges` | `setuid` family, `setgroups`, `setpriority` | `WasiProcessChanges.GuestOnly`, or the embedder's |
| `Ipc` | System V message queues, semaphores, shared memory | `WasiIpc.Host` |
| `Syscalls` | the raw `syscall(2)` | `WasiSyscalls.Host` |
| `Errors` | host errors the guest's call cannot be given (EIO, failures on the runtime's threads) | a delegate of the embedder (logging) |
| `System` | `uname`, `gethostname` | `WasiSystem.Host()` |
| `Users` | `getpwnam`, `getgrgid`, `getpwent`, ... | a `WasiUserDatabase` |
| `Services` | `getservbyname`, `getservbyport` | `WasiServices.Host()` |
| `Syslog` | `openlog`, `syslog` | a delegate of the embedder |
| `TimeZone` | the zone of a guest with no `TZ` | `TimeZoneInfo.Local` |
| `TimeProvider` | `CLOCK_REALTIME`, the monotonic clocks, `poll_oneoff` waits | `TimeProvider.System` |
| `Random` | `random_get` | null (the cryptographic generator) |

## Opting in to host access

Host access is opt-in, one property at a time, or with
`WasiConfig.FromHost(args, preopens...)` for the host process's
environment and standard streams, which still gives no files but the
preopens named and no network or commands.

`WasiPreopen.HostDirectory(guestPath, hostPath)`:

- The guest sees the host directory as `guestPath`, and can change what
  is in it.
- `WasiPreview1` resolves `.`, `..` and symbolic links itself, and
  refuses a path or link that leads out of the preopened directory with
  `ENOTCAPABLE`. A link's absolute target is a path of the guest: it is
  followed when it is inside the same preopened directory (a link to
  `/work/data` under the preopen `/work`, any absolute target under the
  preopen `/`), and refused otherwise.
- On Linux `HostFileSystem` also holds the root open and works with
  `openat`-style calls that never follow a link, so a directory swapped
  for a link while the guest runs cannot lead out; there hard links
  work and inode numbers are the host's.
- Elsewhere it uses full paths checked before each call (hard links
  with .NET 11's `File.CreateHardLink`): give a guest a directory that
  nothing else changes while it runs.

## Network and exec hooks

| Hook | Asked with | Refused with |
|---|---|---|
| `AllowConnect` | the `EndPoint` (`IPEndPoint`, or `UnixDomainSocketEndPoint` of a host path) | `EACCES` |
| `AllowListen` | the `EndPoint` the socket would take | `EACCES` |
| `AllowResolve` | the host name; addresses written in numbers need no lookup | `EACCES` |
| `AllowCommand` | a `WasiCommand`: path, arguments, environment and working directory | `EACCES` |

A null hook, the default, refuses every request. `Sockets` the host
opened are the guest's without asking.

## Filesystem (`Preopens`)

Each preopen is a `WasiPreopen(guestPath, IWasiFileSystem)`:

| File system | What it is |
|---|---|
| `HostFileSystem` | a directory of the host (`WasiPreopen.HostDirectory`) |
| `MemoryFileSystem` | files in memory, with hard links; `AddFile` sets one up, and `AddSharedFile` gives the same array to many file systems (copied when the guest first writes to the file) |
| your own `IWasiFileSystem` | any policy: a wrapper that hides, logs or refuses |

Every function of `WasiPreview1` is `virtual`, taking the guest's
`LinearMemory` and its wasm arguments and returning the errno, so a
host can derive from it and replace what it needs (a console, devices)
and keep the rest.

## Process identity (`Identity`)

`Identity` is a `WasiIdentity(Pid, ParentPid, Uid, Gid)` with
`Groups`; the guest reads it and its own changes stay in the guest.

## Credential changes (`ProcessChanges`)

The `setuid` family, `setgroups` and `setpriority` return `ENOSYS`
unless `ProcessChanges` is set. With an `IWasiProcessChanges`, the
instance keeps the guest's real, effective and saved ids, its groups
and its nice value (starting from `Identity` and 0), decides each
change by Linux's rules (an effective uid of 0 may set any id;
otherwise only to the real, effective or saved one; lowering the nice
value needs uid 0), and then asks `SetIds`, `SetGroups` or
`SetPriority`, keeping the change only when it returns `Success`.
`WasiProcessChanges.GuestOnly` accepts every change, which then
stays in the guest; a host that wants to change its own process
implements the interface. A forked instance keeps its changes to
itself and does not call it.

## Clock (`TimeProvider`)

`CLOCK_REALTIME` is the provider's `GetUtcNow`; the monotonic and CPU
time clocks count its timestamps from the creation of the
`WasiPreview1`, and `poll_oneoff` waits by its timers. A clock's wait
never ends early. Pass a fake `TimeProvider` for repeatable runs.

## Signals

- `proc_raise` takes the signal's default action: ignored ones (CHLD,
  CONT, STOP, TSTP, TTIN, TTOU, URG, WINCH) do nothing, the others end
  the guest (`WasiSignalException`).
- With the POSIX extension, the guest's handlers, masks and timers
  work, and a signal it handles interrupts a waiting `poll_oneoff`,
  `waitpid`, `flock`, `fcntl` lock, blocking socket receive or
  `accept` (`EINTR`; a receive that waits for all its bytes returns
  what has come).
- `kill` reaches only the guest itself and the host commands it
  started.

## Children, fork and exec

- `posix_spawn` and `exec` start a host command when `AllowCommand`
  allows it; `waitpid` and `kill` work on it.
- `InProcessCommand` is asked first, with the same `WasiCommand`
  (`GuestWorkingDirectory` is the guest's path of the directory it
  starts in). For a command it returns a `WasiInProcessCommand` for,
  nothing of the host is started: the delegate runs on a thread of its
  own, its three streams read and write the descriptors the guest gave
  the command (pipes, files, sockets), and its result is the exit
  code. An embedder runs another translated module there (a compiler
  the guest's build tool starts), or code of its own. The guest waits
  for it and signals it as any command: a signal that ends a process
  cancels the delegate's token, and the command has ended by that
  signal when it then throws `OperationCanceledException`; any other
  exception ends it as `SIGABRT` does. `AllowCommand` is not asked
  about it. A null result leaves the command to `AllowCommand`.
- `fork` (`proc_fork`) works when `AllowFork` is set (`ENOSYS`
  otherwise) and the module exports
  `__wasip1_posix_extension_fork_child` (`() -> i32`). The child is a
  copy of the forking instance: its memories (`LinearMemory.Fork()`,
  copy-on-write on Linux), its globals and the data segments it has not
  dropped, with the parent's other imports. It runs the export on a
  thread of its own, whose result is its exit status. Its process
  shares the open file descriptions with the parent's (a descriptor
  closes when no process of the fork family has it), and starts with
  the parent's working directory, environment, umask, process group and
  signal dispositions. It has only the forking thread. The parent knows
  it by a pid token from 4194304 up, waits for it (`waitpid`), signals
  it (`kill`) and gets `SIGCHLD` when it ends. A trap ends it as
  `SIGABRT` does.
- wasi-threads is supported: see [Threads and memory64](#threads-and-memory64).

## Host databases and numbering

| Property | Answers |
|---|---|
| `Users` | the user and group database (`WasiUserDatabase` of `WasiUser` and `WasiGroup`, with overridable lookups) |
| `System` | `uname` and `gethostname` (`WasiSystem.Host()` for the host's) |
| `Services` | `getservbyname` and `getservbyport` (`IWasiServices`; `WasiServices.Host()` reads `/etc/services` anew for each lookup, `WasiServices.Of(...)` holds a list) |
| `Syslog` | each `WasiSyslogMessage` of the guest's `syslog` |
| `TimeZone` | the guest's local time when it names no `TZ` |

## System V IPC (`Ipc`)

`msgget`, `semget`, `shmget` and the rest reach the `IWasiIpc` in
`Ipc`, and return `ENOSYS` without one. `WasiIpc.Host` passes them to
the host's objects, which the host's other processes share, on Linux
x64 and arm64 (`ENOTSUP` elsewhere). The structures are Linux's for a
64-bit process, so a wasm32 guest gets only `msgget`, `semget`,
`shmget`, `semop` and the `*ctl` commands that pass no structure (as
in wasm2go); a memory64 guest gets them all. `shmat` attaches the
segment over the guest's own memory, at an address on a host page
boundary that the guest has set aside, and `shmdt` leaves zero pages
there. A blocking `semop` or `msgrcv` is not interrupted by a signal.

## Raw system calls (`Syscalls`)

`syscall(2)` reaches the `IWasiSyscalls` in `Syscalls`, and returns
`ENOSYS` without one. Numbers are the Linux ABI's (asm-generic, as on
arm64) on every host. `WasiSyscalls.Host` makes the call as the
host's call of the same name: as it is on Linux arm64, through a
table on Linux x64 (as wasm2go's `HostSyscalls`), and not at all
elsewhere. Arguments the guest marks as pointers become host
addresses of its bytes; nothing else is translated, and the call acts
on the host process, past every other limit of `WasiConfig`, so give
it only to a guest you trust with the host. A forked guest gets only
the calls that need no state of the process (`clock_gettime` of a
clock that is not a CPU-time one, `uname`, `getrandom` and a few
more).

## File locks and FIFOs

`flock` works, and its locks are released when the descriptor closes;
a wait is interrupted by a signal the guest handles (`EINTR`).
`fcntl`'s record locks (`F_GETLK`, `F_SETLK`, `F_SETLKW`) are the
instance's, as a process's are: the processes of a fork family exclude
each other, closing any descriptor of the file lets go of the
instance's locks of it, and a wait ends with `EINTR` too. On Linux,
the record locks of a file in a host directory are also taken at the
host (open file description locks of one description the fork family
opens for the file), so other processes of the host are excluded and
see them; `flock` locks exclude only the instance's own descriptors. Pipes and FIFOs (`mkfifo`)
work.

## Terminals

On Linux (x64, arm64 and the other architectures that number terminal
requests as asm-generic does), `tcgetattr`, `tcsetattr`, the window size
(`TIOCGWINSZ`, `TIOCSWINSZ`), `tcflush`, `tcdrain` and the pseudo-terminal
requests (`TIOCGPTN`, `TIOCSPTLCK`) are made of the host's terminal as the
guest makes them. A descriptor is a terminal when the host's descriptor
behind it is one: a standard stream of `WasiConfig.FromHost`, a
`FileStream`, or a character device opened in a host directory (`/dev/ptmx`,
`/dev/pts/N`; opened with `O_NOCTTY`). Such a descriptor is a character
device that cannot seek, so `isatty` is true. Job control requests
(`TIOCGPGRP`, `TIOCSPGRP`, `TIOCGSID`, `TIOCSCTTY`) fail with `ENOTTY`, as the
guest has no session of the host's. Elsewhere, and for any other
descriptor, the requests fail with `ENOTTY`.

## Threads and memory64

- wasi-threads: a module that imports `wasi.thread-spawn` also gets
  `{Class}.WasiThreadsImports`. Pass it `new WasiThreads(wasi)`: each
  thread is a new instance sharing the guest's memory, run on a .NET
  thread. An `exit` or trap in any thread ends the guest.
- The atomic wait and notify of a shared memory work across instances
  and threads (`Atomics`): a notify wakes only the waiters it names, the
  earliest first. An embedder's own thread can wait on a guest's address
  with `Atomics.WaitWhile(memory, address, condition, timeoutNs)`, its
  condition checked under the notify's lock (so an event of the host's
  that is followed by `Atomics.Notify` is never missed), and
  `Atomics.NotifyAll(memory)` wakes every waiter of a memory when the
  embedder stops the guest.
- memory64 guests: every function has a `*64` form taking its arguments
  as i64, with pointers and sizes of 8 bytes; `--wasi` binds such
  imports to it. A memory64 guest whose imports keep the wasm32
  signatures (its own code speaks the wasm32 ABI over a 64-bit memory)
  gets the wasm32 forms instead, with wasm32 record layouts; so does
  `thread-spawn` with an i32 start argument. Each import is bound by its
  own signature.

How each function compares with wasm2go's is in
[comparison/wasm2go-wasm2cs-wasi.md](comparison/wasm2go-wasm2cs-wasi.md).

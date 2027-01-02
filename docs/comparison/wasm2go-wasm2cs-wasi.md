# wasm2go and wasm2cs: WASI

Tables comparing the WASI implementations (the `WasiStubs` wasm2go writes with the generated code, and wasm2cs's `Wasm2Cs.Wasi`). The versions compared and the symbols are in the [README](README.md). The translators themselves are compared in [features](wasm2go-wasm2cs-features.md) and [implementation](wasm2go-wasm2cs-implementation.md).

## Scope

| ABI | What it is | wasm2go | wasm2cs |
| --- | --- | --- | --- |
| `wasi_snapshot_preview1` | the 46 functions of WASI preview1, used by the standard wasi-libc of wasi-sdk and others | ✅ every function | ✅ every function |
| `wasi.thread-spawn` | wasi-threads, used by the pthreads of `wasm32-wasip1-threads` | ✅ goroutines | ✅ .NET threads |
| `wasip1_posix_extension` | wasm2go's own POSIX extension ABI (84 functions, 9 of which can also be imported from `wasi_snapshot_preview1`); used only by guests whose libc is built for it | ✅ | ✅ all 84 functions (see "POSIX extension" below); `--wasi` writes `WasiPosixImports` |
| memory64 guests | WASI with every argument widened to i64 (the `*64` form of each function); pointers and `__wasi_size_t` are 8 bytes | ✅ | ✅ the `*64` forms such as `fd_write64`; an iovec is 16 bytes, and a prestat's name length starts at byte 8 |
| memory64 guests with the wasm32 ABI | imports that keep preview1's wasm32 signatures over a 64-bit memory | ✅ (the module's imports all bound to the wasm32 forms) | ✅ (each import bound by its own signature; `thread-spawn` with an i32 start argument too) |

## preview1 functions

wasm2go has every one (✅). The table gives wasm2cs's column and the differences in behavior.

| Function | wasm2cs | Notes (wasm2cs's behavior and how it differs from wasm2go) |
| --- | --- | --- |
| `args_get` / `args_sizes_get` | ✅ | `WasiConfig.Args`; none by default |
| `environ_get` / `environ_sizes_get` | ✅ | `WasiConfig.Environment`; none by default |
| `clock_res_get` | ✅ | 100 ns for all four clocks |
| `clock_time_get` | ✅ | REALTIME is `TimeProvider.GetUtcNow`; MONOTONIC and CPU time count from the creation of the `WasiPreview1`. wasm2go uses `Process` for CPU time and lets `MonotonicClock` replace MONOTONIC |
| `fd_advise` | ✅ | does nothing (checks the arguments only) |
| `fd_allocate` | ✅ | extends the file |
| `fd_close` | ✅ | |
| `fd_datasync` / `fd_sync` | ✅ | `Sync` for files, `Flush` for stdout/stderr |
| `fd_fdstat_get` | ✅ | |
| `fd_fdstat_set_flags` | ✅ | `APPEND` and `NONBLOCK` take effect: `NONBLOCK` on sockets, on reads of streams (stdin, pipes) and on writes to a guest's `pipe` (full at 65,536 bytes, as on Linux), which fail with `EAGAIN` instead of waiting |
| `fd_fdstat_set_rights` | ✅ | only lowering rights is allowed; rights do not restrict operations (as in wasm2go) |
| `fd_filestat_get` | ✅ | for the host FS on Linux, the host's inode, device and link count (`statx`); on other OSes the inode is a hash of the path |
| `fd_filestat_set_size` | ✅ | |
| `fd_filestat_set_times` | ✅ | does nothing for stdio |
| `fd_pread` / `fd_pwrite` | ✅ | |
| `fd_prestat_get` / `fd_prestat_dir_name` | ✅ | `WasiConfig.Preopens`; none by default |
| `fd_read` / `fd_write` | ✅ | files, stdio, sockets |
| `fd_readdir` | ✅ | `.` and `..`, then names in order; the cookie is the position |
| `fd_renumber` | ✅ | both fds must be open (as in wasmtime) |
| `fd_seek` / `fd_tell` | ✅ | |
| `path_create_directory` | ✅ | |
| `path_filestat_get` / `path_filestat_set_times` | ✅ | |
| `path_link` | ✅ | `MemoryFileSystem`, and `HostFileSystem` with `linkat` on Linux and .NET 11's `File.CreateHardLink` elsewhere |
| `path_open` | ✅ | `O_CREAT`/`O_EXCL`/`O_TRUNC`/`O_DIRECTORY`, `APPEND`, and not following links; with `O_CREAT` a missing name that ends in a slash is `EISDIR`, as on Linux |
| `path_readlink` / `path_symlink` | ✅ | a link's absolute target is a path of the guest: followed inside the same preopened directory, refused otherwise (`ENOTCAPABLE`) |
| `path_remove_directory` / `path_unlink_file` / `path_rename` | ✅ | |
| `poll_oneoff` | ✅ | clocks (relative and absolute) and fds; stdin waits for data or EOF, sockets for the host socket's state; a clock's wait does not end early; a signal the guest handles ends it with `EINTR`, as in wasm2go |
| `proc_exit` | ✅ | `WasiExitException`, which `Run` turns into the exit code |
| `proc_raise` | ✅ | pending and notified if the guest registered a handler with the POSIX extension; otherwise the default action: ignored signals (SIGCHLD and the like) and the stop signals do nothing, the others end the guest with `WasiSignalException` (`Run` returns 128 + the signal) |
| `sched_yield` | ✅ | |
| `random_get` | ✅ | the cryptographic generator by default; `WasiConfig.Random` makes it repeatable |
| `sock_accept` / `sock_recv` / `sock_send` / `sock_shutdown` | ✅ | the sockets passed in `WasiConfig.Sockets` and the connections accepted on them; none by default. wasm2go creates sockets with the POSIX extension and allows them with hooks such as `NetAccess` |

## Configuration and host access

Neither gives the guest anything of the host by default.

| Item | wasm2go (`WASIConfig`) | wasm2cs (`WasiConfig`) |
| --- | --- | --- |
| Arguments, environment | `Args`, `Env` | `Args`, `Environment` |
| Standard streams | `Stdin`, `Stdout`, `Stderr` | the same (`Stream`) |
| Everything of the host | `HostWASIConfig()` | `WasiConfig.FromHost(args, preopens...)` |
| File systems | `FS` (`HostFS(root)`, `NewMemFS`, wrapped in a policy) | `Preopens` (`HostFileSystem`, `MemoryFileSystem`, an `IWasiFileSystem` of your own); several directories can be preopened under different names |
| Network | `NetAccess`, `Dial`, `Listen`, `Resolve` (nil refuses) | `Sockets` (sockets the host opened); sockets the guest creates with the POSIX extension go through `AllowConnect`, `AllowListen`, `AllowResolve` (null refuses) |
| Child processes | `Exec` | `AllowCommand` (null refuses) |
| Clocks | `MonotonicClock` | `TimeProvider` (REALTIME, MONOTONIC, waits) |
| Randomness | ― | `Random` |
| Process attributes, signals, fork, user database and so on | `Process`, `ProcessChanges`, `Signals`, `Fork`, `Users`, `System`, `Services`, `Syslog`, `Numbering` | `Identity` (pid, uid and so on; pid 1 and uid 0 by default), `ProcessChanges`, `Users`, `System` (`WasiSystem.Host()`), `Services` (`WasiServices.Host()`), `Syslog`, `TimeZone` (UTC by default); none gives the host's by default. `AllowFork` (a bool, where wasm2go takes a `Forker`). No `Numbering` |
| Reporting host errors | `Errors` | ― |
| Replacing a part | pass your own implementation to `NewWithWASI` | derive from `WasiPreview1` and override its `virtual` functions |

## Implementation

| Item | wasm2go | wasm2cs |
| --- | --- | --- |
| Where it lives | the implementation of the imported functions is written with the generated code (`wasip1_native_*.go`, build constraints per OS) | a library apart from the translation, `Wasm2Cs.Wasi`; `--wasi` writes only `WasiImports` / `WasiThreadsImports`, which implement the generated interfaces |
| Dependencies of the generated code | the Go standard library only | `Wasm2Cs.Wasi`, only when translated with `--wasi` |
| Confining the host FS | `os.Root` (openat-style; a component swapped for a link midway does not lead out) | `WasiPreview1` resolves paths and links one component at a time and refuses what leads out of the root. On top of that, on Linux (x64, arm64) it holds a descriptor of the root, walks one component at a time with `openat(O_NOFOLLOW)` and works with `*at` calls, so a component swapped for a link midway does not lead out (`HostFileSystem.DescriptorRelative`). Other OSes get full paths, so a swap between resolution and the call is not caught |
| Polling stdin | the OS's poll | reads ahead on a thread of its own from the first poll, and judges by whether data or EOF has come |
| wasi-threads | the module is copied per thread, and `wasi_thread_start` runs on a goroutine | a new instance per thread (using the caller's shared memories), and `wasi_thread_start` runs on a .NET thread (8 MiB stack by default). An `exit`, signal or trap in any thread ends the whole guest; `Run` returns at once, and the other threads end at their next WASI call |
| How the end is reported | panics of `WasiExitError`, `WasiSignalError` | `WasiExitException`, `WasiSignalException`, which `Run` turns into the exit code |
| Tests | hand-written tests (per OS) | unit tests of each function (on both the memory FS and the host FS), and C programs built with wasi-sdk (stdio, files, directories, links, pthreads), translated and run |

## POSIX extension

`wasip1_posix_extension` is wasm2go's own import module, which the standard wasi-libc does not use. Only guests built with a libc made for this ABI import it. wasm2go's repository does not include that libc either, and wasm2go's tests are hand-written WAT. wasm2cs checks it with hand-written WAT too, and with unit tests that call the functions directly.

- The types follow each function's signature in wasm2go. In a memory64 guest only pointers become i64; lengths and descriptors stay i32 (in preview1's `*64` forms every argument is i64).
- Errors are returned as negative errnos (-ENOSYS is -52), except that `fd_dup`, `fd_dup2`, `fd_dupfd` and `fd_closefrom` return the errno as is, as in wasm2go.
- Paths are the guest's absolute paths. They are resolved in the preopened directory whose name matches longest, by the same rules as preview1 (`..` and links resolved, the outside refused).
- Functions that are not implemented return `ENOSYS`. Every function is `virtual`, so a host can override only what it needs.

| Group | wasm2cs | Notes |
| --- | --- | --- |
| File descriptors (`fd_dup`, `fd_dup2`, `fd_dupfd`, `fd_cloexec`, `fd_closefrom`, `fd_chmod`, `fd_chown`, `fd_path`, `fd_filestat_ext`, `fd_flock`, `pipe`) | ✅ | duplicated descriptors share the offset, and the file closes with the last one. Modes and owners are kept by an `IWasiPosixFileSystem` FS (`MemoryFileSystem`, `HostFileSystem` on Linux); other FSes report 0644 / 0755 and uid 0, and chmod and chown return ENOSYS. `flock` uses a lock table within the instance |
| `fd_lock` (fcntl record locks) | ✅ | `F_GETLK`, `F_SETLK`, `F_SETLKW` with POSIX semantics: the locks are the instance's, the processes of a fork family exclude each other, closing any descriptor of the file lets go of them, and a wait ends with `EINTR` on a handled signal. On Linux a host file's locks are also the host's (OFD locks of one description per file and family, as wasm2go), so other processes of the host are excluded; not yet on macOS |
| `fd_ioctl` (terminals) | ✅ | the host's terminal on Linux (asm-generic numbers and layouts, as in wasm2go): settings, window size, pseudo-terminals; `isatty` true. Job control requests fail with `ENOTTY` (wasm2go makes them with a host `Process`); no macOS translation yet |
| Paths (`path_access`, `path_chmod`, `path_chown`, `path_open_mode`, `path_create_directory_mode`, `path_filestat_ext`) | ✅ | the guest's umask is taken from the mode of files and directories it creates; `path_access` judges by the owner's bits |
| `path_mkfifo` | ✅ | `HostFileSystem` on Linux (`mknodat`); opening waits for the other end, and reads and writes are `read`/`write` without an offset. Other FSes return ENOTSUP |
| Working directory, environment, umask (`proc_chdir`, `proc_setenv`, `proc_umask`) | ✅ | readable as `WorkingDirectory`, `CurrentEnvironment`, `Umask`; passed on to the commands started |
| Sockets (`sock_open`, `sock_socket`, `sock_bind_addr`, `sock_listen`, `sock_connect`, `sock_connect_addr`, `sock_name`, `sock_sendto_addr`, `sock_recvfrom_addr`, `sock_getopt`, `sock_setopt`, `sock_timeout`, `sock_socketpair`, `sock_getaddrinfo`, `sock_resolve`, `sock_host_by_name`, `sock_reverse_addr`) | ✅ | IPv4, IPv6, Unix domain, stream and datagram. Destinations, listening and name resolution are refused by default by `AllowConnect`, `AllowListen`, `AllowResolve`. Unix-domain socket files only under a `HostFileSystem`. `socketpair` on Linux and macOS |
| `sock_service` | ✅ | `WasiConfig.Services` (`IWasiServices`); `WasiServices.Host()` reads `/etc/services` as wasm2go's `HostServices` does. ENOENT without it, as in wasm2go |
| Commands (`proc_spawn`, `proc_exec`, `proc_wait`, `proc_wait_any`, `proc_wait_group`, `proc_kill`) | ✅ | refused by default by `AllowCommand`. pids are tokens from 4194304. Standard streams are relayed to and from the guest's descriptors (pipes, files, sockets). `exec` waits for the command it started and ends the guest the way it ended (Cygwin-style, as in wasm2go). `InProcessCommand` runs a command in the host's process instead (another guest, or the embedder's code), with the guest's descriptors as its streams |
| `proc_fork` | ✅ | with `AllowFork`: the child is a copy of the instance (copy-on-write memory on Linux, where wasm2go copies the whole memory into the Go heap; globals; undropped data segments) that runs `__wasip1_posix_extension_fork_child` on a thread of its own. Descriptors share their open file descriptions; the parent waits for it, signals it and gets `SIGCHLD`. No process groups or sessions across the family beyond the parent's group |
| Signals (`proc_signal_register`, `proc_signal_dispositions`, `proc_signal_take`, `proc_signal_ignored`, `proc_terminate`, `proc_itimer`) | ✅ | a signal with a handler is made pending and the thread's notification word is set; one without takes its default action. `setitimer` sends SIGALRM with a `TimeProvider` timer. When a signal with a handler arrives, a waiting `poll_oneoff`, `waitpid`, `flock`, `fcntl` lock, socket receive or accept ends with `EINTR` |
| Ids, groups, times (`proc_ids`, `proc_groups`, `proc_getpgid`, `proc_setpgid`, `proc_setsid`, `proc_times`, `proc_priority`) | ✅ | ids start from `Identity`. Process groups and sessions are only recorded in the guest and do not change the host's. Setting the nice value goes through `ProcessChanges` |
| `proc_setids`, `proc_setgroups` | ✅ | with `ProcessChanges` (ENOSYS without, as in wasm2go): changes are decided by Linux's rules, kept by the instance and handed to `IWasiProcessChanges`; `WasiProcessChanges.GuestOnly` keeps them inside the guest. No ready-made host implementation (wasm2go's `HostProcessChanges`) |
| User database, system (`proc_user_*`, `proc_group_*`, `proc_uname`, `proc_syslog*`, `clock_zone`, `host_numbering`, `host_number_at`) | ✅ | ENOENT / ENOSYS without `Users`, `System`, `Syslog`. `clock_zone` uses .NET's `TimeZoneInfo`, with abbreviations in numeric form such as `+09` (except `UTC`). `host_numbering` is 0 (the guest libc's numbers are used as they are) |
| System V IPC (`ipc_get`, `ipc_ctl`, `ipc_semop`, `ipc_msgsnd`, `ipc_msgrcv`, `ipc_shmat`, `ipc_shmdt`) | ✅ | with `Ipc` (ENOSYS without, as in wasm2go without `IPC`). `WasiIpc.Host` reaches the host's objects on Linux x64 and arm64 (wasm2go's `HostIPC` also covers darwin). A wasm32 guest gets only the calls without structures, as in wasm2go. `shmat` maps the segment over the guest's memory. Blocking calls are not interrupted by signals |
| `sys_syscall` | ✅ | with `Syscalls` (ENOSYS without, as in wasm2go). `WasiSyscalls.Host` makes the host's call of the same name on Linux arm64 and x64 (x86-64 by wasm2go's table); wasm2go's darwin `gettimeofday`/`getrandom` are not provided. A forked guest gets the same short list of calls as in wasm2go |

## Progress and what remains

| Item | State | Notes |
| --- | --- | --- |
| All 46 preview1 functions | ✅ | |
| Deny-by-default configuration | ✅ | |
| The default action of `proc_raise` | ✅ | |
| Preopened sockets | ✅ | |
| Real waits in `poll_oneoff` (stdin, sockets) | ✅ | |
| wasi-threads | ✅ | |
| memory64 guests (`*64` forms) | ✅ | |
| `EINTR` on signals (interrupting waiting calls) | ✅ | `poll_oneoff`, `waitpid`, `flock`, `fcntl` record locks, blocking socket receives and accepts |
| openat-style confinement of the host FS | 🟡 | ✅ on Linux (libc's `*at` through P/Invoke); not on macOS and Windows |
| Hard links on the host | ✅ | `linkat` on Linux; .NET 11's `File.CreateHardLink` (by path) elsewhere |
| `Errors` (reporting host errors) | ✅ | `WasiConfig.Errors(op, exception)`: errors with no errno of their own (the call fails with EIO), including those of a `HostFileSystem` preopen, and failures on the runtime's threads (output relays of commands, `SIGCHLD` to a parent, killing children) |
| POSIX extension | ✅ | all 84 functions |

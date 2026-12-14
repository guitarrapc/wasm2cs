# wasm2cs

wasm2cs translates a WebAssembly module into C# source code, ahead of time, in the
spirit of [wasm2go](https://github.com/goccy/wasm2go). The output is plain C# that the
.NET compiler and runtime optimize like any other code: no interpreter and no runtime
code generation.

The main use is [cs-linux](https://github.com/guitarrapc/cs-linux). It translates
[unkernel](https://github.com/pithings/unkernel)'s Linux kernel, an arm64 Linux with an
emulated CPU built as WebAssembly, into C#, and boots it inside a .NET process, the way
[go-linux](https://github.com/goccy/go-linux) does for Go with wasm2go.

日本語の説明は[下](#日本語)にあります。

## Requirements

- .NET 11 SDK
- Linux, macOS or Windows on x64 or arm64. Linear memory is reserved with mmap or
  VirtualAlloc.

## wasm2cs

```
dotnet run --project src/Wasm2Cs.Cli -- -i module.wasm -o Generated -n MyApp.Wasm -c Module
```

| option | meaning |
| --- | --- |
| `-i <file>` | input `.wasm` |
| `-o <dir>` | output directory, one main file plus `{Class}.Functions{N}.cs` parts |
| `-n <ns>` / `-c <class>` | namespace and class name of the generated module |
| `--no-bounds-checks` | access memory without bounds checks; requires a guarded `LinearMemory` (reservation plus 4 GiB guard) |
| `--data inline\|resource` | data segments as base64 in source, or as an embedded resource `{Class}.data.bin` |
| `--custom-section name=file` | also write a custom section's bytes to a file |
| `--internal` | make the generated types internal |
| `--no-names` | do not use the name section for method names |
| `--max-file-size <MiB>` | split output files at about this size (default 4) |
| `--table-calls <f,...>` | put the named functions in table 0, past its entries, and route direct calls to them through those entries, so that a host can replace them (cs-linux puts its basic-block JIT in front of the kernel's `kw_run`) |
| `--wasi` | also write `{Class}.Wasi.cs`: `{Class}.WasiImports`, which implements the module's `wasi_snapshot_preview1` imports with `Wasm2Cs.Wasi`, `{Class}.WasiPosixImports` for wasm2go's POSIX extension, and `{Class}.WasiThreadsImports` for wasi-threads (see [WASI](#wasi)) |

The generated code references `Wasm2Cs.Runtime` (`src/Wasm2Cs.Runtime`), which provides
the following:

- linear memory
- tables and typed function references
- traps
- numeric helpers with wasm semantics

### WASI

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
  `Users`, `System`, `Syslog`). A signal the guest handles interrupts a waiting `poll_oneoff`, `waitpid` or
  `flock` (EINTR). Not included: fork, setuid, System V IPC and syscall (ENOSYS). See [the WASI comparison](docs/comparison/wasm2go-wasm2cs-wasi.md)
  (in Japanese).

### Supported features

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

### How it is translated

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

### Tests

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

## Comparison with wasm2go

Feature and implementation tables (in Japanese) are in [docs/comparison](docs/comparison/README.md). They are updated together with the code.

## Layout

| path | contents |
| --- | --- |
| `src/Wasm2Cs` | parser and C# code generator (library) |
| `src/Wasm2Cs.Cli` | `wasm2cs` command-line tool |
| `src/Wasm2Cs.Runtime` | runtime used by generated code |
| `src/Wasm2Cs.Wasi` | WASI preview1 implementation (optional, for `--wasi`) |
| `tests/Wasm2Cs.Tests` | spec test runner and WASI tests (guests `Fixtures/wasi/*.c`, rebuilt with `scripts/build-wasi-fixture.sh`) |

---

## 日本語

wasm2cs は WebAssembly モジュールを事前に C# ソースへ変換するツールです。発想は
[wasm2go](https://github.com/goccy/wasm2go) と同じです。生成されるのは普通の C# で、
.NET のコンパイラと JIT/AOT がそのまま最適化します。

wasm2cs の主な用途は [cs-linux](https://github.com/guitarrapc/cs-linux) です。
[unkernel](https://github.com/pithings/unkernel) の Linux カーネル（arm64 の CPU
エミュレータ込みの wasm）を C# に変換し、.NET プロセスの中で起動します（go-linux と
wasm2go の関係と同じです）。

`--table-calls <f,...>` は指定した関数をテーブル 0 の既存エントリの直後に置き、それらへの直接呼び出しをそのエントリ経由にします。ホストはエントリを差し替えて、元の関数を呼びつつ処理を前に挟めます（cs-linux はカーネルの `kw_run` の前に basic-block JIT を置くのに使います。go-linux の `kwslots` に相当します）。

### WASI

`src/Wasm2Cs.Wasi` は WASI preview1（`wasi_snapshot_preview1`）の全 46 関数の実装です。別ライブラリなので、生成コードがこれに依存するのは `--wasi` を付けて変換したときだけです。`--wasi` を付けると `{Class}.WasiImports` が生成され、`new Module.Imports { WasiSnapshotPreview1 = new Module.WasiImports(wasi) }` で接続できます。付けなければ従来どおりホストが interface を実装します。

wasi-threads（`wasi.thread-spawn`）を import するモジュールには `{Class}.WasiThreadsImports` も生成され、`new WasiThreads(wasi)` を渡すと各スレッドが共有メモリの新しいインスタンスとして .NET のスレッドで動きます。wasm2go との関数ごとの対比は [docs/comparison/wasm2go-wasm2cs-wasi.md](docs/comparison/wasm2go-wasm2cs-wasi.md) にあります。

既定（`new WasiConfig()`）ではゲストにホストのものを何も渡しません。引数と環境変数はなし、stdin は空、stdout と stderr は捨て、ディレクトリは preopen しません。`Args`、`Environment`、`Stdin`/`Stdout`/`Stderr`、`Preopens`（`MemoryFileSystem`、`HostFileSystem`、独自の `IWasiFileSystem`）で必要なものだけ明示的に渡します。パスの `..` とシンボリックリンクは `WasiPreview1` が解決し、preopen の外へ出るものは `ENOTCAPABLE` で拒否します。全関数が `virtual` なので、cs-linux のようなホストは派生クラスで必要な関数（コンソール、デバイスなど）だけ差し替えられます。

wasm2go 独自の POSIX 拡張（`wasip1_posix_extension`）を import するモジュールには `{Class}.WasiPosixImports` も生成されます。84 関数のうち 73 関数（dup、パイプ、FIFO、mode と所有者、flock、ゲストが作るソケット、ホストのコマンドの spawn/exec/wait/kill、シグナルハンドラとタイマー、ID、ユーザー DB、uname、syslog、時刻帯）を実装しています。ホストに届くものは `AllowConnect`、`AllowListen`、`AllowResolve`、`AllowCommand`、`Users`、`System`、`Syslog` で許可したときだけです。ハンドラのあるシグナルは、待っている `poll_oneoff`、`waitpid`、`flock` を EINTR で終えます。fork、setuid 系、System V IPC、syscall は ENOSYS です。

### wasm2go との対比

機能対比表と実装対比表を [docs/comparison](docs/comparison/README.md) に置いています。実装を進めるたびに更新します。

### テスト

```
scripts/prepare-spectest.sh
WASM2CS_SPECTEST_DIR=$PWD/.cache/spectest dotnet test Wasm2Cs.slnx
```

WebAssembly 2.0 コア仕様のテストスクリプト 90 本と SIMD の 58 本、WebAssembly/testsuite の
multi-memory（48 本）、memory64（8 本）、tail-call（2 本）、threads（4 本）、例外処理
（12 本、旧仕様を含む）がすべて通ります。どれも
そのままの変換と、すべての block / loop を切り出した変換の両方で実行します。対応する
機能は WebAssembly 2.0 に加えて multi-memory、memory64（常に境界チェック）、tail call
（モジュールをまたいでも一定のスタックで実行）、例外処理（`try_table` と旧仕様の
`try`/`catch`/`delegate`）、固定長 SIMD（`v128` は `Vector128<byte>`）、threads（共有
メモリ、atomic 命令、wait/notify。スレッドを起こすのはホスト）です。relaxed SIMD、GC、
function references は未対応です。

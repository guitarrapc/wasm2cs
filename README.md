# wasm2cs

wasm2cs translates a WebAssembly module into C# source code, ahead of time, in the
spirit of [wasm2go](https://github.com/goccy/wasm2go). The output is plain C# that the
.NET compiler and runtime optimize like any other code: no interpreter and no runtime
code generation.

The main use is **linux-dotnet**. It translates [unkernel](https://github.com/pithings/unkernel)'s
Linux kernel, an arm64 Linux with an emulated CPU built as WebAssembly, into C#. It then
boots that kernel inside a .NET process, the way
[go-linux](https://github.com/goccy/go-linux) does for Go.

```
$ linux-dotnet -c 'uname -a'
Linux unkernel 7.3.8+ #a9be400c86b1 Sun Dec  6 00:19:17 UTC 2026 aarch64 Linux
```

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

The generated code references `Wasm2Cs.Runtime` (`src/Wasm2Cs.Runtime`), which provides
the following:

- linear memory
- tables and typed function references
- traps
- numeric helpers with wasm semantics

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

## linux-dotnet

```
scripts/gen-kernel.sh                  # download unkernel (sha256 pinned), translate into src/LinuxDotnet.Kernel/Generated
dotnet publish src/LinuxDotnet.Cli -c Release -r linux-x64 --self-contained false -o out
out/linux-dotnet                       # interactive busybox shell; Ctrl-] stops the machine
```

| option | meaning |
| --- | --- |
| `-m <MiB>` | guest memory (default 256) |
| `--cmdline <text>` | kernel command line (default from the kernel bundle) |
| `--initrd <file>` | initramfs (cpio) instead of the bundled busybox one |
| `--disk <file>` / `--disk-ro <file>` | attach a block device |
| `-c, --command <cmd>` | run `sh -c <cmd>` in the guest; its stdout, stderr, stdin and exit code become linux-dotnet's |
| `-- <program> [args...]` | run a program in the guest the same way |
| `-e KEY=VALUE` / `-w <dir>` / `-u <user>` | environment, working directory and user of the command |
| `-t, --tty` | run the command on a terminal (pty) of the guest |
| `-v, --volume <host>:<guest>[:ro]` | mount a host directory at a guest path, read-only with `:ro` (repeatable) |
| `--put <host>:<dir>` / `--get <path>:<host>` | copy a host file or directory into the guest before the command, or out of it afterwards |
| `-p, --publish [<ip>:]<host port>:<guest port>` | carry TCP connections to a host port (127.0.0.1 unless `<ip>` is given) to a guest port (repeatable) |
| `--console` | with a command, also show the guest's console (boot log) on stderr |
| `--timeout <sec>` | stop the machine after this many seconds (exit code 124 with a command) |

The host library `src/LinuxDotnet` (`Machine`, `MachineConfig`) can be used directly:

```csharp
using LinuxDotnet;

using var machine = new Machine(new MachineConfig());
var run = machine.RunAsync();                       // boots; completes when the machine stops

var r = await machine.ExecAsync("uname", "-a");     // ExecResult(Stdout, Stderr, ExitCode, Signal)
Console.Write(r.Stdout);

// Streaming: stdin, stdout and stderr of a running program.
await using var p = await machine.StartProcessAsync(new GuestCommand("sh", "-c", "cat | wc -c") { Env = ["FOO=bar"], Dir = "/tmp" });
p.WriteStdin("hello"u8);
p.CloseStdin();
Console.Write(await new StreamReader(p.Stdout).ReadToEndAsync());
var status = await p.Exited;                        // GuestExitStatus(ExitCode, Signal)
```

Files go in and out as tar archives (`CopyToAsync`, `CopyFromAsync`), or one at a time
(`WriteFileAsync`, `ReadFileAsync`). `MachineConfig.ExecTimeout` and `MaxExecOutputBytes`
bound what `ExecAsync` runs. `GuestCommand.Terminal` runs a program on a pty.

Host directories are mounted with `MachineConfig.Mounts`
(`new Mount(hostPath, guestPath, readOnly)`, CLI `-v`). The host serves each one over
9P2000.L on vsock port 564 (a port of go-linux's `internal/p9` and `internal/hostfs`), and
the guest mounts it as root after boot, before the first program the host starts. A mount
that fails fails that first `ExecAsync` or `StartProcessAsync`. The guest sees every file as
owned by uid 1000. Nothing in a mount leads outside the host directory: paths are walked one
name at a time and a symbolic link on the way is refused, so a link is only ever resolved by
the guest, inside its own tree.

```
linux-dotnet -v ./src:/work -v ./data:/data:ro -w /work -c 'ls; wc -l /data/*.csv'
```

Commands go to the session service of the base system (kwtty, AF_VSOCK port 1022) over a
host-side virtio-vsock implementation, as in go-linux.

### Host side

The host implements the kernel's imports, the same ABI that go-linux implements:

- A WASI subset: console, clock, random, the initrd file, and idle poll.
- Context switches: one .NET thread per kernel stack, with a semaphore handoff in
  `wasm_switch_to`.
- An IRQ word that the host ORs bits into.
- Block devices.
- vsock: the host end of virtio-vsock, which carries the session protocol for commands.
- Absent devices answer `ENODEV`.

### Performance

The kernel is 15,395 wasm functions, about 53 MB of C#. Roslyn compiles it in about 75
seconds.

Use `dotnet publish` (ReadyToRun) rather than `dotnet run`. The emulator's
dispatch functions are very large, and the JIT compiles methods over its size limits
without optimization (MinOpts). ReadyToRun compiles them ahead of time with full
optimization. NativeAOT also works and produces a single binary of about 20 MB:

```
dotnet publish src/LinuxDotnet.Cli -c Release -r linux-x64 -p:PublishAot=true -o out-aot
```

wasm2cs can also split large blocks and loops of a function into methods of their own
(`--outline <bytes>`, off by default), so that no method reaches the JIT's limits.
`WASM2CS_OUTLINE=16000 scripts/gen-kernel.sh` generates the kernel that way. Each call into
an outlined region copies the variables it uses in and out of a frame struct, which costs
more than it saves once the code is compiled ahead of time (the shell loop takes 3.8 s
with ReadyToRun), so the published build does not use it.

`--table-calls <f,...>` puts the named functions in table 0, just past its existing entries,
and routes every direct call to them through those entries. A host can then replace an entry
with a function of its own (for example a JIT's run loop for the kernel's `kw_run`) and still
call the original through the function it replaced. This is what linuxwasm2go's `kwslots`
does for go-linux.

Times measured inside the guest:

| | shell loop, 20,000 iterations | `dd 8M \| sha256sum` |
| --- | --- | --- |
| linux-dotnet, `dotnet run` (JIT) | 3.5 s | 1.8 s |
| linux-dotnet, JIT, kernel generated with `WASM2CS_OUTLINE=16000` | 3.8 s | 1.2 s |
| linux-dotnet, published (ReadyToRun) | 2.2 s | 1.0 s |
| linux-dotnet, NativeAOT (`-p:PublishAot=true`) | 2.3 s | 1.0 s |
| go-linux (wasm2go, same kernel) | 2.5 s | 1.3 s |

## Comparison with wasm2go and go-linux

Feature and implementation tables (in Japanese) are in [docs/comparison](docs/comparison/README.md). They are updated together with the code.

## Layout

| path | contents |
| --- | --- |
| `src/Wasm2Cs` | parser and C# code generator (library) |
| `src/Wasm2Cs.Cli` | `wasm2cs` command-line tool |
| `src/Wasm2Cs.Runtime` | runtime used by generated code |
| `src/LinuxDotnet.Kernel` | the translated kernel (generated by `scripts/gen-kernel.sh`) |
| `src/LinuxDotnet` | host: devices, tasks, `Machine` |
| `src/LinuxDotnet.Cli` | `linux-dotnet` command |
| `tests/Wasm2Cs.Tests` | spec test runner |

---

## 日本語

wasm2cs は WebAssembly モジュールを事前に C# ソースへ変換するツールです。発想は
[wasm2go](https://github.com/goccy/wasm2go) と同じです。生成されるのは普通の C# で、
.NET のコンパイラと JIT/AOT がそのまま最適化します。

**linux-dotnet** は [go-linux](https://github.com/goccy/go-linux) の .NET 版です。
[unkernel](https://github.com/pithings/unkernel) の Linux カーネル（arm64 の CPU
エミュレータ込みの wasm）を wasm2cs で C# に変換し、.NET プロセスの中で起動します。

### 使い方

```
scripts/gen-kernel.sh            # カーネル wasm を取得（sha256 固定）して C# に変換
dotnet publish src/LinuxDotnet.Cli -c Release -r linux-x64 --self-contained false -o out
out/linux-dotnet                 # busybox シェル。Ctrl-] で停止
out/linux-dotnet -c 'uname -a'   # コマンドを実行して終了（stdout/stderr/終了コードを返す）
echo hi | out/linux-dotnet -- wc -c
out/linux-dotnet -v ./src:/work -v ./data:/data:ro -c 'ls /work /data'   # ホストのディレクトリをマウント（:ro で読み取り専用）
out/linux-dotnet -p 8080:80 -c 'httpd -f -p 80'   # ホストの 127.0.0.1:8080 をゲストの TCP 80 番へつなぐ
```

`-v <host>:<guest>[:ro]`（API では `MachineConfig.Mounts`）はホストのディレクトリを
ゲストにマウントします。ホストが vsock 564 番で 9P2000.L サーバーを動かし、起動後、
最初のコマンドの前にゲストの root が `kwbox 9p` でマウントします。ゲストからはすべて
uid 1000 の所有に見えます。パスは 1 要素ずつたどり、途中の symlink は拒否するので、
マウントからホストのディレクトリの外へは出られません。

性能を出すには `dotnet publish`（ReadyToRun）を使ってください。エミュレータの命令
デコード関数は巨大で、JIT はサイズ上限を超えたメソッドを最適化なし（MinOpts）で
コンパイルします。ReadyToRun なら事前コンパイル時に完全に最適化されます。この
構成では go-linux より速く動きます（上の表を参照）。

wasm2cs には大きなブロックやループを別メソッドに切り出す機能もあります（`--outline
<バイト数>`、既定は無効）。`WASM2CS_OUTLINE=16000 scripts/gen-kernel.sh` でカーネルを
生成すると JIT でも MinOpts のメソッドがなくなり、`dd` は 1.8 s から 1.2 s になります。
ただし切り出した領域を呼ぶたびに変数をフレーム構造体へ出し入れするため、シェルの
ループは 3.8 s と遅くなり、ReadyToRun でも 3.8 s になります。そのため公開ビルドでは
使いません。

`--table-calls <f,...>` は指定した関数をテーブル 0 の既存エントリの直後に置き、その関数への
直接呼び出しをすべてそのエントリ経由にします。ホストはエントリを自前の関数（たとえばカーネルの
`kw_run` に対する JIT の実行ループ）に差し替えつつ、差し替え前の関数を呼んで元の処理を
使えます。go-linux で linuxwasm2go の `kwslots` が行っているのと同じ処理です。

### wasm2go / go-linux との対比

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

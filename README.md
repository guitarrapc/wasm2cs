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

## Comparison with wasm2go

Feature and implementation tables (in Japanese) are in [docs/comparison](docs/comparison/README.md). They are updated together with the code.

## Layout

| path | contents |
| --- | --- |
| `src/Wasm2Cs` | parser and C# code generator (library) |
| `src/Wasm2Cs.Cli` | `wasm2cs` command-line tool |
| `src/Wasm2Cs.Runtime` | runtime used by generated code |
| `tests/Wasm2Cs.Tests` | spec test runner |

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

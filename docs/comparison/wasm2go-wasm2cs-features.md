# wasm2go と wasm2cs の機能対比

できることの比較です。仕組みは [wasm2go-wasm2cs-implementation.md](wasm2go-wasm2cs-implementation.md) を参照してください。基準の版と記号は [README](README.md) にあります。

## WebAssembly の機能

| 機能 | wasm2go | wasm2cs | 備考 |
| --- | --- | --- | --- |
| MVP (1.0) | ✅ | ✅ | |
| mutable globals の import/export | ✅ | ✅ | wasm2go は import した global を export できない |
| sign-extension | ✅ | ✅ | |
| non-trapping float-to-int | ✅ | ✅ | |
| multi-value | ❌ | ✅ | wasm2go は複数戻り値の call と型 index の blocktype を拒否する |
| bulk memory（メモリ操作） | ✅ | ✅ | |
| bulk memory（テーブル操作） | ❌ | ✅ | wasm2go は table.init/copy などをパースするが変換しない |
| reference types | ❌ | ✅ | funcref/externref、複数テーブル、table.get/set/grow/size/fill |
| 複数テーブル | ❌ | ✅ | wasm2go はテーブル 0 のみ |
| multi-memory | ❌ | ✅ | wasm2cs は multi-memory の spec テスト 48 本が通る |
| memory64 | ✅ | ✅ | wasm2cs は 64-bit メモリを常に境界チェックする（ガード領域を使わない）。spec テスト 8 本が通る |
| fixed-width SIMD (v128) | ✅ | ✅ | wasm2cs は `Vector128<byte>`。SIMD の spec テスト 58 本が通る。relaxed SIMD は両方とも未対応 |
| threads / atomics / shared memory | ✅ | ✅ | wasm2go は wasi-threads をゴルーチンで実行する。wasm2cs は atomic 命令と wait/notify を提供し、wasi-threads は `--wasi` と `Wasm2Cs.Wasi.WasiThreads` で .NET のスレッドとして実行する。threads の spec テスト 4 本が通る |
| 例外処理（旧 proposal: try/catch） | ✅ | ✅ | `try`/`catch`/`catch_all`/`rethrow`/`delegate`。wasm2cs は spec テスト（legacy 4 本）が通る |
| 例外処理（exnref / try_table） | ❌ | ✅ | `try_table`、`throw_ref`、`exnref`、tag の import/export、旧仕様の `try`/`catch`/`delegate`。wasm2cs は spec テスト 12 本が通る |
| tail calls | ❌ | ✅ | wasm2cs はトランポリンで実行し、`return_call_indirect` でモジュールをまたいでもスタックが伸びない |
| GC / function references / extended const | ❌ | ❌ | |

## 入出力と API

| 項目 | wasm2go | wasm2cs |
| --- | --- | --- |
| 出力言語 | Go（＋amd64/arm64 アセンブリ） | C# |
| CLI | `wasm2go` | `wasm2cs`（dotnet tool として pack 可能） |
| ライブラリ API | `transpile.Translate` / `Transpile` | `Translator.Translate` |
| 大きなモジュールの出力 | 本体が 1 MiB を超えるとパッケージを連鎖させる（`base/`、`p0/`…） | 約 4 MiB ごとに `{Class}.Functions{N}.cs` へ分割（1 アセンブリ） |
| データセグメント | `data.bin` を `//go:embed` で埋め込む | ソース内の base64、または埋め込みリソース `{Class}.data.bin` |
| name section | ❌（`FnN` で命名） | ✅（`F{index}_{name}`、`--no-names` で無効化） |
| カスタムセクションの取り出し | ❌ | ✅（`--custom-section name=file`） |
| import の受け渡し | Go の interface（関数 import のみ） | C# の interface と `Imports` クラス（関数・メモリ・テーブル・global） |
| export | メソッド、またはパッケージ関数 | `[WasmExport]` 付きメンバー、`ExportedFunction(name)` / `ExportedGlobal(name)` |
| 公開範囲の指定 | ― | `--internal` |
| デッドコード削除 | ✅（`-entry-exports`、`-keep-dead-funcs`） | ❌ |
| 実行ステップ上限・割り込み | ✅（`-step-budget`、`Interrupt()`） | ❌ |
| メモリの CoW スナップショット・fork | ✅ | ❌ |
| WASI 実装の同梱 | ✅（preview1 全関数、POSIX 拡張、host アクセスは既定で拒否） | ✅（`Wasm2Cs.Wasi`、preview1 全 46 関数と wasi-threads、host アクセスは既定で拒否。`--wasi` で接続クラスを生成し、付けなければホストが interface を実装する。memory64 のゲストにも対応。POSIX 拡張は 84 関数中 72 関数（fork、IPC などを除く）。詳細は [WASI の対比](wasm2go-wasm2cs-wasi.md)） |
| WASI のファイルシステム | `HostFS(root)`（`os.Root`）、`NewMemFS` | `HostFileSystem(root)`（パス解決を自前で行い、root の外へのリンクを拒否）、`MemoryFileSystem`、独自の `IWasiFileSystem` |

## 安全性

| 項目 | wasm2go | wasm2cs |
| --- | --- | --- |
| 境界チェックありのメモリアクセス | 64-bit Linux/macOS 以外ではチェックなし（Go ヒープ） | ✅ 既定（アクセスごとに `W.Ea` で検査） |
| ガードページで境界チェックを省く | ✅ 64-bit Linux/macOS では既定。フォールトを trap に変換 | 🟡 `--no-bounds-checks` で選べる。範囲外アクセスは trap にならずプロセスが落ちる |
| trap の型 | 文字列の panic と `memoryOutOfBounds` | `WasmTrap` 例外（spec の trap メッセージ付き） |

## 性能と最適化

| 項目 | wasm2go | wasm2cs |
| --- | --- | --- |
| 生成時の最適化パス | ✅ SSA 上で ConstProp、CSE、DCE、MemOpt、葉関数のインライン化など | ❌（Roslyn と JIT/AOT に任せる） |
| ループのアウトライン化 | ✅（`-outline N`） | ✅（`--outline N`、既定は無効。大きなブロックとループを別メソッドへ） |
| ネイティブコード | Go コンパイラの出力をアセンブリとして同梱（gcasm）、direct-asm バックエンド | ReadyToRun / NativeAOT で事前コンパイル |
| 生成の並列化 | ❌ | ✅（関数本体を並列に生成） |
| プロファイル | pprof（ゲスト関数が Go のシンボルになる） | dotnet-trace など（ゲスト関数が .NET のメソッドになる） |

## テスト

| 項目 | wasm2go | wasm2cs |
| --- | --- | --- |
| 公式 spec テスト | ❌（手書きの WAT フィクスチャ約 119 本） | ✅ WebAssembly 2.0（`wg-2.0`）の 90 本と SIMD 58 本、proposal（multi-memory 48 本、memory64 8 本、tail-call 2 本、threads 4 本、例外処理 12 本）がすべて通る。アウトライン化した変換でも同じテストを実行する |
| CI | Linux（amd64 v2）、arm64、カバレッジ 83% 以上 | Linux x64（spec テスト。カーネルの起動テストは cs-linux 側） |

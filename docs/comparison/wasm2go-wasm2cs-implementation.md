# wasm2go と wasm2cs の実装対比

仕組みの比較です。何ができるかは [wasm2go-wasm2cs-features.md](wasm2go-wasm2cs-features.md) を参照してください。基準の版は [README](README.md) にあります。

## 変換パイプライン

| 段階 | wasm2go | wasm2cs |
| --- | --- | --- |
| バイナリの読み込み | 手書きパーサ。関数本体はバイト列のまま持ち、後で `InstrReader` で読む（`internal/wasm`） | 手書きパーサ。関数本体は範囲（`BodyStart`/`BodyEnd`）だけ持つ（`src/Wasm2Cs/Wasm`） |
| 中間表現 | SSA。支配木と検証器がある（`internal/ssa`） | なし。命令列から C# を直接出力する（`FunctionEmitter`） |
| 最適化 | SSA パス群（ConstProp、BranchFold、CSE、MemOpt、DCE など）と葉関数のインライン化 | なし。Roslyn と RyuJIT/ILC に任せる |
| コードの出力 | SSA → `go/ast` → 整形して出力 | 文字列を組み立てて出力 |
| 並列化 | なし | 関数本体を `Parallel.For` で並列に生成 |
| ネイティブ化 | 生成時に `go build -gcflags=-S` を実行し、その出力を `.s` として同梱（gcasm）。独自のレジスタ割り当てを持つ direct-asm もある | 生成物は普通の C#。速度が要るときは ReadyToRun / NativeAOT で事前コンパイルする |

## 関数本体の変換

| 項目 | wasm2go | wasm2cs |
| --- | --- | --- |
| オペランドスタック | SSA 値にする。`vN` ローカルに置くか式に埋め込むかは `internal/emit/hoist.go` が決める | 式として畳み込む。副作用や trap があるものは深さごとの一時変数（`i{d}` `j{d}` `f{d}` `d{d}` `r{d}`）に置く |
| ローカル変数 | SSA 値 | `l{n}` |
| 制御構造 | if/else、ラベル付き `for`、`switch` に戻す。不可約な CFG や深いネストでは goto に落とす | すべてラベルと `goto`。`br_table` は `switch` |
| 分岐の値 | SSA の φ | 分岐先の深さの一時変数に代入してから `goto` |
| 関数の表現 | `FnN(m *Module, ...)` | 静的メソッド `F{index}_{name}(Class m, ...)` |
| SIMD | v128 は `[2]uint64`。命令はヘルパー関数の呼び出しで、amd64/arm64 ではアセンブリ実装（`internal/codegen/helpers`）、それ以外は Go のフォールバック。SSA 上で SIMD 命令の融合や展開もする（`simdfuse`、`simdunroll`） | `v128` は `Vector128<byte>`。命令はランタイムの `Simd` クラスのメソッド（`Simd.I32Add(a, b)` など）になり、意味が wasm と一致する .NET の `Vector128` API はそのまま使い、合わないもの（float の min/max と丸め、飽和演算、narrow、shuffle/swizzle など）はレーンごとに計算する。v128 の値は副作用がなければ式として畳み込む |
| tail call | 未対応 | トランポリン。`return_call` を含む関数は本体 `{関数}_tc` とラッパーに分ける。本体は呼び先と引数をスレッドごとの `TailCall` に置いて return し、ラッパーが保留中の呼び出しをループで実行する。呼び先には本体側（`FuncRef.TailFn`）を使うので、連鎖が何段でもスタックは伸びない。引数を読み戻して呼ぶのはシグネチャごとのサンク `TT_{sig}` |
| 整数の演算 | ヘルパー（`i32_div_s` など）でゼロ除算とオーバーフローを検査する。定数畳み込みを防ぐ恒等ヘルパーを挟む | `unchecked` の中で C# の演算子を使う。ゼロ除算とオーバーフローは .NET の例外になり、境界で trap に変換する。定数式は `W.DivZero32` などで回避する |
| 浮動小数→整数（飽和） | ヘルパー | .NET 9 以降の飽和変換をそのまま使う |
| 浮動小数→整数（trap） | ヘルパーで範囲を検査する | `W` のヘルパーで範囲を検査する |
| min/max、NaN | ヘルパーで NaN と -0 を扱う | `W.Min` / `W.Max` / `W.Promote` / `W.Demote` で sNaN を quiet にする |
| 大きな関数 | ループのアウトライン化、大きな定数オフセットを表にまとめる | `--outline N` で、wasm で N バイトを超える関数の大きな block / loop を `{関数}_o{n}(m, ref frame)` に切り出す。大きいものから貪欲に選び、領域は入れ子にしない。変数は関数ごとのフレーム構造体で受け渡し、領域内で使う変数だけを入れ、書いた変数のうち外で生きるもの（スタックの深さで判定）だけを出す。戻り値は 0＝通過、k＝k 番目の外側ラベルへ分岐、-1＝return。既定では無効で、MinOpts は ReadyToRun / NativeAOT で避ける（切り出しは事前コンパイル時には出し入れの分だけ遅い） |

## メモリ・テーブル・global

| 項目 | wasm2go | wasm2cs |
| --- | --- | --- |
| 線形メモリ | `[]byte` と、それを指す `unsafe.Pointer` | `LinearMemory`（mmap または VirtualAlloc で確保したネイティブ領域） |
| アクセス | `*(*T)(unsafe.Add(base, uintptr(uint32(addr)+off)))`。base はローカルに保持し、grow の後で読み直す | 境界チェックあり：`W.Ea(...)` で検査したアドレス。`--no-bounds-checks`：`*(T*)(M + (uint)a + off)`。memory64 は常に `W.Ea64(...)`（アドレス＋オフセットの桁あふれも検査） |
| atomic 命令 | `sync/atomic` を使うヘルパー（`atomicEA` で境界と整列を検査） | `Atomics` クラス。load/store は `Volatile`、32/64 ビットの read-modify-write は `Interlocked`、8/16 ビットは compare-and-swap のループ。アドレスが自然な境界にないと `unaligned atomic` で trap |
| wait / notify | モジュールごとの parking lot（アドレス → チャネル）。比較と登録を notify と同じロックの中で行う。共有でないメモリの wait は not-equal（1）を返す | アドレスごとの待ち行列（グローバルな `Monitor`）。比較と登録を notify と同じロックの中で行うので取りこぼさない。共有でないメモリでの wait は spec どおり trap |
| memory64 の予約 | ― | 上限は 2^48 ページ。予約は既定で最大 64 GiB で、それを超える grow は -1 を返す |
| ガード領域 | 上限まで PROT_NONE で予約し、さらに 4 GiB + 64 KiB のガードを付ける。フォールトを `debug.SetPanicOnFault` で trap にする | 予約に 4 GiB のガードを付ける。フォールトは trap に変換しない |
| メモリの拡張 | 予約の中でページを commit する（ヒープ版は配列を伸ばす） | 予約の中で `mprotect` する |
| テーブル | `[]any`（テーブル 0 のみ） | `Table`。要素は `TableEntry`（関数ポインタ、インスタンス、型 id） |
| call_indirect | `m.t0[idx].(func(*Module, …) …)(m, …)`。型の不一致は Go の型アサーションの panic | 型 id（`TypeRegistry`）を比べてから `delegate*<object, ...>` で呼ぶ。インスタンスをまたぐ呼び出しもできる |
| global | `Module` のフィールド `gN` | 普通のフィールド。import するものや、export される mutable なものは `GlobalCell<T>` |
| データの初期化 | `data.bin` を `//go:embed` | base64、または埋め込みリソースからコンストラクタでコピー |

## import / export と trap

| 項目 | wasm2go | wasm2cs |
| --- | --- | --- |
| import | import モジュールごとの interface（例 `EnvImports`）。関数 import のみ | import モジュールごとのネストした interface（例 `IUnkernel`）。メモリ・テーブル・global は `Imports` クラスのプロパティ |
| export | メソッド。エラーを返すラッパーは mutable global を退避・復元して `recover` する | `[WasmExport("name")]` 付きのインスタンスメンバー |
| WASI | import した preview1 関数の実装を生成コードと一緒に出力する（`wasip1_native_*.go`、OS ごとのビルド制約付き）。`NewWASI(WASIConfig)` → `NewWithWASI` | 実装は変換と無関係のライブラリ `Wasm2Cs.Wasi`（`WasiPreview1`、各関数は `LinearMemory` と wasm の引数を取って errno を返す virtual メソッド）。`--wasi` は生成 interface を実装して `m.Mem0` で転送する `WasiImports`（と wasi-threads の `WasiThreadsImports`）だけを生成する。型が preview1 と違う import は呼ぶと trap。詳細は [WASI の対比](wasm2go-wasm2cs-wasi.md) |
| trap の表現 | 文字列の panic、`memoryOutOfBounds{}` | `WasmTrap`。.NET の例外（ゼロ除算、オーバーフロー、範囲外）は呼び出し側が `WasmTrap.From` で変換する |
| 例外処理 | `panic(&wasmExc{...})` と保留フラグ | .NET の例外 `WasmException`（tag と値の配列）を投げる。`try_table` と旧 `try` は C# の `try`/`catch` にし、tag を例外フィルタ（`when`）で比べる。catch 節は値を分岐先の一時変数に入れて `goto` する。`exnref` は例外オブジェクトそのもの。旧 `delegate` は例外に行き先の try の id を書いて投げ直し、途中の try はフィルタで素通りさせる（呼び出し元への delegate は関数全体を try で囲んで id を消す）。trap は `WasmTrap` なので wasm の catch には掛からない。例外処理を含む関数はアウトライン化しない |

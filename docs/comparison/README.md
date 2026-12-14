# 対比ドキュメント

wasm2cs を、手本にしている [goccy/wasm2go](https://github.com/goccy/wasm2go) と比べた表です。go-linux と cs-linux の対比は [cs-linux の docs/comparison](https://github.com/guitarrapc/cs-linux/tree/main/docs/comparison) に移りました。
実装を進めるたびに更新します。

| ドキュメント | 内容 |
| --- | --- |
| [wasm2go-wasm2cs-features.md](wasm2go-wasm2cs-features.md) | wasm2go と wasm2cs の機能対比（できること） |
| [wasm2go-wasm2cs-implementation.md](wasm2go-wasm2cs-implementation.md) | wasm2go と wasm2cs の実装対比（どうやっているか） |
| [wasm2go-wasm2cs-wasi.md](wasm2go-wasm2cs-wasi.md) | WASI の実装の対比（関数ごと、設定、実装、残り） |

## 比較の基準

| プロジェクト | 版 |
| --- | --- |
| goccy/wasm2go | 540e546 (2026-12-09) |
| wasm2cs | このリポジトリの現行版 |

## 記号

- ✅ 対応
- 🟡 一部対応、または実装済みだがテストしていない
- ❌ 未対応
- ― 該当しない

## 更新のルール

- 機能を追加・変更したら、同じ PR で該当する行を更新します。
- 相手側の版を上げたら、上の「比較の基準」も更新します。

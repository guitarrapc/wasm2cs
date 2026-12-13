# 対比ドキュメント

wasm2cs と linux-dotnet を、手本にしている goccy のプロジェクトと比べた表です。
実装を進めるたびに更新します。

| ドキュメント | 内容 |
| --- | --- |
| [wasm2go-wasm2cs-features.md](wasm2go-wasm2cs-features.md) | wasm2go と wasm2cs の機能対比（できること） |
| [wasm2go-wasm2cs-implementation.md](wasm2go-wasm2cs-implementation.md) | wasm2go と wasm2cs の実装対比（どうやっているか） |
| [go-linux-linux-dotnet-features.md](go-linux-linux-dotnet-features.md) | go-linux と linux-dotnet の機能対比 |
| [go-linux-linux-dotnet-implementation.md](go-linux-linux-dotnet-implementation.md) | go-linux と linux-dotnet の実装対比 |

## 比較の基準

| プロジェクト | 版 |
| --- | --- |
| goccy/wasm2go | 540e546 (2026-12-09) |
| goccy/go-linux | 5ae4ccd (2026-12-13)、linuxwasm2go v0.2.0 |
| goccy/linux-wasm | 0fbefae (2026-12-12) |
| wasm2cs / linux-dotnet | このリポジトリの現行版 |

## 記号

- ✅ 対応
- 🟡 一部対応、または実装済みだがテストしていない
- ❌ 未対応
- ― 該当しない

## 更新のルール

- 機能を追加・変更したら、同じ PR で該当する行を更新します。
- 相手側の版を上げたら、上の「比較の基準」も更新します。

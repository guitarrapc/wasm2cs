# Comparison documents

Tables comparing wasm2cs with [goccy/wasm2go](https://github.com/goccy/wasm2go), the project it follows. The comparison of go-linux and cs-linux has moved to [cs-linux's docs/comparison](https://github.com/guitarrapc/cs-linux/tree/main/docs/comparison).
They are updated together with the code.

| Document | Covers |
| --- | --- |
| [wasm2go-wasm2cs-features.md](wasm2go-wasm2cs-features.md) | wasm2go and wasm2cs, feature by feature (what each can do) |
| [wasm2go-wasm2cs-implementation.md](wasm2go-wasm2cs-implementation.md) | wasm2go and wasm2cs, implementation by implementation (how each does it) |
| [wasm2go-wasm2cs-wasi.md](wasm2go-wasm2cs-wasi.md) | the WASI implementations (function by function, configuration, implementation, what remains) |
| [wasm2go-parity-plan.md](wasm2go-parity-plan.md) | the plan for the rows still behind wasm2go: optimization, guard pages that trap, CPU limits, copy-on-write snapshots and fork, with the measurements behind it |

## Versions compared

| Project | Version |
| --- | --- |
| goccy/wasm2go | 3b21217 (2026-12-31, after v0.9.1) |
| wasm2cs | this repository as it is |

## Symbols

- ✅ supported
- 🟡 partly supported, or implemented but not tested
- ❌ not supported
- ― not applicable

## How they are kept up to date

- A change that adds or changes a feature updates its rows in the same PR.
- Moving to a newer version of the other project updates "Versions compared" above.
- A scheduled review, twice a week, reads the pull requests merged into this repository since `reviewed.commit` in `upstream.json`, fixes the rows they made stale (and rows for features no table has yet) in one pull request, and moves `reviewed` on to the commit it checked.
- `upstream.json` records the upstream commit these documents were last checked against. When upstream moves, the `upstream-sync` workflow opens an issue labelled `upstream-sync` with the new commits; the pull request that closes it updates the rows they affect, `upstream.json` and "Versions compared" (see [docs/github-actions.md](../github-actions.md#following-upstream)). The issue asks for a record only: no upstream change is implemented unless the maintainer decides so.

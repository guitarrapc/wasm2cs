# GitHub Actions

The workflows live in `.github/workflows/`. Every action is referenced by an
exact release tag (for example `actions/checkout@v7.0.1`), and the commit each
tag resolved to is recorded in `.github/workflows/actions.lock`, GitHub's
[workflow dependency lockfile](https://docs.github.com/en/actions/concepts/security/workflow-dependency-lockfiles).
The runner executes the locked commits, so a moved or rewritten tag upstream
cannot change what runs here.

| Workflow | Runs on | Does |
|---|---|---|
| `ci.yml` | push, pull request | Builds and runs the unit tests and the WebAssembly spec tests (with bounds checks, outlined, and on guarded memories), then checks guard traps in a NativeAOT binary (`scripts/aot-smoke.sh`). A `go-smoke` job translates a Go program (`GOOS=wasip1`, the runner's Go) and compares its output in a NativeAOT binary with the native program's (`scripts/go-smoke.sh`), with default options and with bounds checks, step budget and outlining. A `rust-smoke` job does the same for a Rust program (`wasm32-wasip1`, the runner's Rust; `scripts/rust-smoke.sh`). A macOS job (arm64) runs the unit tests, the spec tests and the smoke (NativeAOT and JIT), and a `macos-intel` job (x64) the unit tests, whose guard tests trap under the JIT; both are skipped while the repository is private |
| `actions-lock.yml` | push to main, pull request | `gh actions-lock --verify`: fails when `actions.lock` is stale or does not match upstream |
| `tag.yml` | push to main, `workflow_dispatch`; pull request changing it, `scripts/release-tag.sh`, `scripts/release-history.txt` or `Directory.Build.props` (dry run) | `scripts/release-tag.sh`: tags the past releases listed in `scripts/release-history.txt` that have no tag yet; when the `<Version>` of `Directory.Build.props` has no `v<Version>` tag yet, tags main's commit with it and publishes a GitHub release with generated notes (see [releasing.md](releasing.md)). It refuses a version lower than the latest tag and tags only main. It uses no actions, so its `actions.lock` entry is empty; it needs only `GITHUB_TOKEN` (`contents: write`) |
| `upstream-sync.yml` | every 6 hours, `workflow_dispatch`; pull request changing it, `scripts/upstream-sync.sh` or `docs/comparison/upstream.json` (dry run) | `scripts/upstream-sync.sh`: compares the upstream commits recorded in `docs/comparison/upstream.json` with upstream's branch and, when upstream has moved, opens or updates one issue per upstream labelled `upstream-sync` listing the new commits, tags and changed files (see [Following upstream](#following-upstream)). It uses no actions, so its `actions.lock` entry is empty; it needs only `GITHUB_TOKEN` (`issues: write`) |

## macOS while the repository is private

macOS runner minutes count ten times against a private repository's Actions
quota, so the `macos` job runs only when the repository is public. Until then,
run the same steps on a Mac (arm64, with the .NET 11 SDK and Homebrew's `wabt`):

```sh
scripts/prepare-spectest.sh
WASM2CS_SPECTEST_DIR=$PWD/.cache/spectest WASM2CS_EXPECT_GUARD_TRAPS=1 dotnet test Wasm2Cs.slnx -c Release
scripts/aot-smoke.sh
```

## Following upstream

Each repository follows a goccy project: wasm2cs follows
[goccy/wasm2go](https://github.com/goccy/wasm2go), linuxwasm2cs follows
[goccy/linuxwasm2go](https://github.com/goccy/linuxwasm2go), and cs-linux
follows [goccy/go-linux](https://github.com/goccy/go-linux).
`docs/comparison/upstream.json` records the upstream commit the comparison
documents were last checked against. `upstream-sync.yml` checks upstream every
6 hours; when it has new commits, it opens an issue labelled `upstream-sync`
(or updates the open one in place) that lists them.

Upstream changes are not implemented on our own. The issue asks for a record:
what upstream added and how this repository differs, for the maintainer to decide
what to implement and how. The pull request that closes it changes no code: it
updates the rows in `docs/comparison/` the commits affect, `commit` in
`upstream.json` and "Versions compared" in `docs/comparison/README.md`.

To check by hand without touching issues: `scripts/upstream-sync.sh --dry-run`
(needs `gh` signed in and `jq`).

## Linting workflows

The workflows are checked with [seiton](https://github.com/guitarrapc/seiton),
configured by `.github/seiton.yaml`: each job sets its own `permissions:` and
`timeout-minutes`, `runs-on:` labels are versioned (`ubuntu-26.04`, `macos-26`; not
`-latest`), and `if:` conditions are wrapped in `${{ }}`. `uses:` refs stay
exact tags: seiton leaves the refs that `actions.lock` pins alone.

```sh
seiton --include-actions        # lint
seiton --fix --include-actions  # apply the safe fixes
```

A `# seiton: disable-step <rule>` comment marks an intentional exception, with
the reason above it.

## Updating an action

Dependabot (`.github/dependabot.yml`) opens a weekly pull request for new
action releases and regenerates the matching `actions.lock` entries in it.

To change a `uses:` by hand, or after adding a workflow:

```sh
gh extension install github/gh-actions-lock   # once
gh actions-lock                               # pin and rewrite actions.lock
gh actions-lock --verify                      # the same check CI runs
git add .github/workflows/
```

`actions.lock` is machine-generated; do not edit it by hand. Commit it together
with the workflow change. `gh actions-lock --verify-local` is an offline
coverage check for use before committing.

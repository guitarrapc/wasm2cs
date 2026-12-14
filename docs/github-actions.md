# GitHub Actions

The workflows live in `.github/workflows/`. Every action is referenced by an
exact release tag (for example `actions/checkout@v7.0.1`), and the commit each
tag resolved to is recorded in `.github/workflows/actions.lock`, GitHub's
[workflow dependency lockfile](https://docs.github.com/en/actions/concepts/security/workflow-dependency-lockfiles).
The runner executes the locked commits, so a moved or rewritten tag upstream
cannot change what runs here.

| Workflow | Runs on | Does |
|---|---|---|
| `ci.yml` | push, pull request | Builds and runs the unit tests and the WebAssembly spec tests (with bounds checks, outlined, and on guarded memories), then checks guard traps in a NativeAOT binary (`scripts/aot-smoke.sh`). A macOS job (arm64) runs the unit tests, the spec tests (with Homebrew's wabt) and the smoke, in a NativeAOT binary and under the JIT |
| `actions-lock.yml` | push to main, pull request | `gh actions-lock --verify`: fails when `actions.lock` is stale or does not match upstream |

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

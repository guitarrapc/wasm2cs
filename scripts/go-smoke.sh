#!/usr/bin/env bash
# A Go program translated by wasm2cs (tests/Wasm2Cs.GoSmoke): builds guest/ with GOOS=wasip1,
# translates it with the given wasm2cs options, publishes the host with PublishAot and checks that
# its output equals the native Go program's. Go's wasm (a dispatch loop per function, its stack in
# linear memory, goroutines switching stacks) exercises the code generator's optimizations.
#
#   scripts/go-smoke.sh [wasm2cs options...]          (needs go on PATH)
#   GO_SMOKE_BENCH=1 scripts/go-smoke.sh [options...]  also times each workload, translated and native
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dir="$root/tests/Wasm2Cs.GoSmoke"
command -v go >/dev/null || { echo "go-smoke: go not found" >&2; exit 1; }

tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
(cd "$dir/guest" && GOOS=wasip1 GOARCH=wasm go build -o "$tmp/guest.wasm" . && go build -o "$tmp/native" .)
rm -rf "$dir/Generated"
dotnet run --project "$root/src/Wasm2Cs.Cli" -c Release -- -i "$tmp/guest.wasm" -o "$dir/Generated" -n GoSmoke -c Module --wasi "$@"
dotnet publish "$dir" -c Release -o "$tmp/publish" -nologo -v quiet
"$tmp/native" > "$tmp/expected.txt"
"$tmp/publish/Wasm2Cs.GoSmoke" > "$tmp/actual.txt"
if ! diff -u "$tmp/expected.txt" "$tmp/actual.txt"; then
  echo "go-smoke: the translated program's output differs from native Go's ($*)" >&2
  exit 1
fi
echo "go-smoke: $(wc -l < "$tmp/actual.txt") checks match native Go (${*:-default options})"
if [ -n "${GO_SMOKE_BENCH:-}" ]; then
  echo "wasm2cs, NativeAOT:"; "$tmp/publish/Wasm2Cs.GoSmoke" bench
  echo "native Go:"; "$tmp/native" bench
fi

#!/usr/bin/env bash
# Guard traps in a NativeAOT single binary (tests/Wasm2Cs.AotSmoke): translates smoke.wat without
# bounds checks, publishes with PublishAot, and runs the binary with nothing beside it.
#
#   scripts/aot-smoke.sh        (needs wat2wasm on PATH, or .cache/wabt-* from prepare-spectest.sh)
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dir="$root/tests/Wasm2Cs.AotSmoke"
wat2wasm="$(command -v wat2wasm || ls "$root"/.cache/wabt-*/bin/wat2wasm 2>/dev/null | head -1)"
[ -x "$wat2wasm" ] || { echo "aot-smoke: wat2wasm not found: run scripts/prepare-spectest.sh" >&2; exit 1; }

tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
"$wat2wasm" "$dir/smoke.wat" -o "$tmp/smoke.wasm"
rm -rf "$dir/Generated"
dotnet run --project "$root/src/Wasm2Cs.Cli" -c Release -- -i "$tmp/smoke.wasm" -o "$dir/Generated" -n Smoke -c Module --no-bounds-checks
dotnet publish "$dir" -c Release -o "$tmp/publish" -nologo -v quiet
# The binary alone: wasm2cs_guard is linked into it.
mkdir "$tmp/alone"
cp "$tmp/publish/Wasm2Cs.AotSmoke" "$tmp/alone/"
"$tmp/alone/Wasm2Cs.AotSmoke"

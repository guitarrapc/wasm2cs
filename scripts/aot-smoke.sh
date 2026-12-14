#!/usr/bin/env bash
# Guard traps in a NativeAOT single binary (tests/Wasm2Cs.AotSmoke): translates smoke.wat and
# smoke64.wat without bounds checks, publishes with PublishAot, and runs the binary with nothing beside it;
# then runs the same program under the JIT.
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
# Newer wabt enables memory64 by default and no longer knows the flag.
"$wat2wasm" --enable-memory64 "$dir/smoke64.wat" -o "$tmp/smoke64.wasm" 2>/dev/null ||
	"$wat2wasm" "$dir/smoke64.wat" -o "$tmp/smoke64.wasm"
rm -rf "$dir/Generated"
dotnet run --project "$root/src/Wasm2Cs.Cli" -c Release -- -i "$tmp/smoke.wasm" -o "$dir/Generated/Smoke" -n Smoke -c Module
dotnet run --project "$root/src/Wasm2Cs.Cli" -c Release --no-build -- -i "$tmp/smoke64.wasm" -o "$dir/Generated/Smoke64" -n Smoke64 -c Module
dotnet publish "$dir" -c Release -o "$tmp/publish" -nologo -v quiet
# The binary alone: wasm2cs_guard is linked into it.
mkdir "$tmp/alone"
cp "$tmp/publish/Wasm2Cs.AotSmoke" "$tmp/alone/"
"$tmp/alone/Wasm2Cs.AotSmoke"
# The same checks under the JIT, with the helper's shared library beside the assembly (on macOS
# the JIT's runtime takes faults as Mach exceptions: the helper relays them).
echo "under the JIT:"
dotnet run --project "$dir" -c Release -p:PublishAot=false -nologo -v quiet

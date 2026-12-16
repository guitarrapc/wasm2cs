#!/usr/bin/env bash
# A Rust program translated by wasm2cs (tests/Wasm2Cs.RustSmoke): builds guest/ for wasm32-wasip1,
# translates it with the given wasm2cs options, publishes the host with PublishAot and checks that
# its output equals the native build's. LLVM's code (rotated loops, a shadow stack in linear memory,
# dlmalloc) exercises the code generator next to the Go smoke test.
#
#   scripts/rust-smoke.sh [wasm2cs options...]            (needs cargo and the wasm32-wasip1 target:
#                                                           rustup target add wasm32-wasip1)
#   RUST_SMOKE_BENCH=1 scripts/rust-smoke.sh [options...]  also times each workload, translated and native
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
dir="$root/tests/Wasm2Cs.RustSmoke"
command -v cargo >/dev/null || { echo "rust-smoke: cargo not found" >&2; exit 1; }

tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
(cd "$dir/guest" && cargo build --release --quiet --target wasm32-wasip1 --target-dir "$tmp/target" && cargo build --release --quiet --target-dir "$tmp/target")
rm -rf "$dir/Generated"
dotnet run --project "$root/src/Wasm2Cs.Cli" -c Release -- -i "$tmp/target/wasm32-wasip1/release/guest.wasm" -o "$dir/Generated" -n RustSmoke -c Module --wasi "$@"
dotnet publish "$dir" -c Release -o "$tmp/publish" -nologo -v quiet
"$tmp/target/release/guest" > "$tmp/expected.txt"
"$tmp/publish/Wasm2Cs.RustSmoke" > "$tmp/actual.txt"
if ! diff -u "$tmp/expected.txt" "$tmp/actual.txt"; then
  echo "rust-smoke: the translated program's output differs from the native build's ($*)" >&2
  exit 1
fi
echo "rust-smoke: $(wc -l < "$tmp/actual.txt") checks match the native build (${*:-default options})"
if [ -n "${RUST_SMOKE_BENCH:-}" ]; then
  echo "wasm2cs, NativeAOT:"; "$tmp/publish/Wasm2Cs.RustSmoke" bench
  echo "native Rust:"; "$tmp/target/release/guest" bench
fi

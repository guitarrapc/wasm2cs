#!/usr/bin/env bash
# Rebuilds tests/Wasm2Cs.Tests/Fixtures/wasi/libc.wasm from libc.c with wasi-sdk.
# The .wasm is committed, so the tests need no wasi-sdk.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
cache="$root/.cache"
ver="25"
os="$(uname -s | tr '[:upper:]' '[:lower:]')"
arch="$(uname -m)"
[ "$arch" = "aarch64" ] && arch="arm64"
sdk="$cache/wasi-sdk-$ver.0-$arch-$os"
if [ ! -x "$sdk/bin/clang" ]; then
  mkdir -p "$cache"
  curl -fsSL "https://github.com/WebAssembly/wasi-sdk/releases/download/wasi-sdk-$ver/wasi-sdk-$ver.0-$arch-$os.tar.gz" | tar xz -C "$cache"
fi
dir="$root/tests/Wasm2Cs.Tests/Fixtures/wasi"
"$sdk/bin/clang" --target=wasm32-wasip1 -Oz -Wl,--strip-debug -o "$dir/libc.wasm" "$dir/libc.c"
echo "wrote $dir/libc.wasm"

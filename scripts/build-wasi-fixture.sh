#!/usr/bin/env bash
# Rebuilds the guests of tests/Wasm2Cs.Tests/Fixtures/wasi (libc.wasm, threads.wasm) with wasi-sdk.
# The .wasm files are committed, so the tests need no wasi-sdk.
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
# wasi-threads: the memory is imported (shared), and each thread is an instance of its own.
"$sdk/bin/clang" --target=wasm32-wasip1-threads -pthread -Oz -Wl,--strip-debug -Wl,--max-memory=67108864 -o "$dir/threads.wasm" "$dir/threads.c"
echo "wrote $dir/libc.wasm $dir/threads.wasm"

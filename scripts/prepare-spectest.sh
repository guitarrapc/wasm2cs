#!/usr/bin/env bash
# Prepares the WebAssembly 2.0 core spec tests as JSON scripts for tests/Wasm2Cs.Tests.
#
#   scripts/prepare-spectest.sh [outdir]      (default: .cache/spectest)
#   WASM2CS_SPECTEST_DIR=.cache/spectest dotnet test Wasm2Cs.slnx
#
# Downloads wabt (wast2json) and the spec repository at tag wg-2.0, then converts
# every test/core/*.wast into outdir/<name>/<name>.json plus its modules.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
out="${1:-$root/.cache/spectest}"
cache="$root/.cache"
wabt_ver="1.0.37"
spec_tag="wg-2.0"

mkdir -p "$cache" "$out"

wast2json="$(command -v wast2json || true)"
if [ -z "$wast2json" ]; then
  if [ ! -x "$cache/wabt-$wabt_ver/bin/wast2json" ]; then
    echo "downloading wabt $wabt_ver"
    curl -fsSL "https://github.com/WebAssembly/wabt/releases/download/$wabt_ver/wabt-$wabt_ver-ubuntu-20.04.tar.gz" \
      | tar -xz -C "$cache"
  fi
  wast2json="$cache/wabt-$wabt_ver/bin/wast2json"
fi

if [ ! -d "$cache/spec-$spec_tag" ]; then
  echo "cloning spec $spec_tag"
  git clone --quiet --depth 1 --branch "$spec_tag" https://github.com/WebAssembly/spec.git "$cache/spec-$spec_tag"
fi

n=0
for wast in "$cache/spec-$spec_tag"/test/core/*.wast; do
  name="$(basename "$wast" .wast)"
  mkdir -p "$out/$name"
  "$wast2json" "$wast" -o "$out/$name/$name.json" >/dev/null
  n=$((n + 1))
done
echo "converted $n scripts into $out"

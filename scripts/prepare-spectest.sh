#!/usr/bin/env bash
# Prepares the WebAssembly 2.0 core spec tests as JSON scripts for tests/Wasm2Cs.Tests.
#
#   scripts/prepare-spectest.sh [outdir]      (default: .cache/spectest)
#   WASM2CS_SPECTEST_DIR=.cache/spectest dotnet test Wasm2Cs.slnx
#
# Downloads wabt (wast2json) and the spec repository at tag wg-2.0, then converts
# every test/core/*.wast into outdir/<name>/<name>.json plus its modules. Tests of later
# proposals come from WebAssembly/testsuite at the commit wabt pins, into
# outdir/<proposal>.<name>/.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
out="${1:-$root/.cache/spectest}"
cache="$root/.cache"
wabt_ver="1.0.37"
spec_tag="wg-2.0"
# wasm-tools converts the proposals wabt cannot parse (function references, GC)
wasm_tools_ver="1.264.0"
# third_party/testsuite of wabt 1.0.37
testsuite_rev="cbc54d77065e5202bcb69e0d1c53ceccc29a7984"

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

wasm_tools="$(command -v wasm-tools || true)"
if [ -z "$wasm_tools" ]; then
  case "$(uname -s)-$(uname -m)" in
    Linux-x86_64) wt_target=x86_64-linux ;;
    Linux-aarch64) wt_target=aarch64-linux ;;
    Darwin-arm64) wt_target=aarch64-macos ;;
    Darwin-x86_64) wt_target=x86_64-macos ;;
    *) echo "no wasm-tools release for $(uname -s)-$(uname -m): install wasm-tools (cargo install wasm-tools)" >&2; exit 1 ;;
  esac
  wt_dir="$cache/wasm-tools-$wasm_tools_ver-$wt_target"
  if [ ! -x "$wt_dir/wasm-tools" ]; then
    echo "downloading wasm-tools $wasm_tools_ver"
    curl -fsSL "https://github.com/bytecodealliance/wasm-tools/releases/download/v$wasm_tools_ver/wasm-tools-$wasm_tools_ver-$wt_target.tar.gz" \
      | tar -xz -C "$cache"
  fi
  wasm_tools="$wt_dir/wasm-tools"
fi

if [ ! -d "$cache/spec-$spec_tag" ]; then
  echo "cloning spec $spec_tag"
  git clone --quiet --depth 1 --branch "$spec_tag" https://github.com/WebAssembly/spec.git "$cache/spec-$spec_tag"
fi

n=0
for wast in "$cache/spec-$spec_tag"/test/core/*.wast "$cache/spec-$spec_tag"/test/core/simd/*.wast; do
  name="$(basename "$wast" .wast)"
  mkdir -p "$out/$name"
  "$wast2json" "$wast" -o "$out/$name/$name.json" >/dev/null
  n=$((n + 1))
done
if [ ! -d "$cache/testsuite-$testsuite_rev" ]; then
  echo "fetching testsuite $testsuite_rev"
  git init --quiet "$cache/testsuite-$testsuite_rev"
  git -C "$cache/testsuite-$testsuite_rev" fetch --quiet --depth 1 https://github.com/WebAssembly/testsuite.git "$testsuite_rev"
  git -C "$cache/testsuite-$testsuite_rev" checkout --quiet FETCH_HEAD
fi
proposals="$cache/testsuite-$testsuite_rev/proposals"

# convert <prefix> <wast> <wast2json flags...>
convert() {
  local prefix="$1" wast="$2"
  shift 2
  local name
  name="$prefix.$(basename "$wast" .wast)"
  mkdir -p "$out/$name"
  # Newer wabt (Homebrew on macOS) turns these proposals on by default and no longer knows the flags.
  "$wast2json" "$@" "$wast" -o "$out/$name/$name.json" >/dev/null 2>&1 ||
    "$wast2json" "$wast" -o "$out/$name/$name.json" >/dev/null
  n=$((n + 1))
}

for wast in "$proposals"/multi-memory/*.wast; do
  convert multi-memory "$wast" --enable-multi-memory
done
# memory64.wast uses "module definition", which wabt cannot parse.
for t in address64 align64 endianness64 float_memory64 load64 memory_grow64 memory_redundancy64 memory_trap64; do
  convert memory64 "$proposals/wasm-3.0/$t.wast" --enable-memory64
done
# table64 (memory64 proposal): the wasm-3.0 table tests, whose tables are also i64-indexed, and
# tests/spec/table64.wast (indices and lengths past 32 bits). wabt 1.0.37 cannot parse them.
for t in table table_copy table_copy_mixed table_fill table_get table_grow table_init table_set table_size call_indirect; do
  name="table64.$t"
  mkdir -p "$out/$name"
  "$wasm_tools" json-from-wast "$proposals/wasm-3.0/$t.wast" -o "$out/$name/$name.json" --wasm-dir "$out/$name"
  n=$((n + 1))
done
for wast in "$root"/tests/spec/*.wast; do
  name="wasm2cs.$(basename "$wast" .wast)"
  mkdir -p "$out/$name"
  "$wasm_tools" json-from-wast "$wast" -o "$out/$name/$name.json" --wasm-dir "$out/$name"
  n=$((n + 1))
done
for wast in "$proposals"/extended-const/*.wast; do
  convert extended-const "$wast" --enable-extended-const
done
# wast2json (wabt 1.0.37) cannot parse typed references or GC: wasm-tools writes the same JSON.
for proposal in function-references gc; do
  for wast in "$proposals/$proposal"/*.wast; do
    name="$proposal.$(basename "$wast" .wast)"
    mkdir -p "$out/$name"
    "$wasm_tools" json-from-wast "$wast" -o "$out/$name/$name.json" --wasm-dir "$out/$name"
    n=$((n + 1))
  done
done
for wast in "$proposals"/tail-call/*.wast; do
  convert tail-call "$wast" --enable-tail-call
done
for wast in "$proposals"/threads/*.wast; do
  convert threads "$wast" --enable-threads
done
for wast in "$proposals"/exception-handling/*.wast; do
  convert exception-handling "$wast" --enable-exceptions --enable-tail-call
done
for wast in "$proposals"/exception-handling/legacy/*.wast; do
  convert exception-handling.legacy "$wast" --enable-exceptions --enable-tail-call
done

echo "converted $n scripts into $out"

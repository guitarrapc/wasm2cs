#!/usr/bin/env bash
# Boots linux-dotnet a few times and checks commands run through the guest's session service.
#   scripts/smoke-test.sh <path to linux-dotnet>
set -euo pipefail
bin="${1:?usage: smoke-test.sh <linux-dotnet>}"
fail() { echo "smoke-test: $*" >&2; exit 1; }

out=$("$bin" --timeout 120 -c 'uname -m')
[ "$out" = aarch64 ] || fail "uname -m: got '$out'"

set +e
out=$("$bin" --timeout 120 -c 'echo out; echo err >&2; exit 3' 2>/tmp/smoke-stderr.$$)
code=$?
set -e
err=$(cat /tmp/smoke-stderr.$$); rm -f /tmp/smoke-stderr.$$
[ "$code" = 3 ] || fail "exit code: got $code"
[ "$out" = out ] || fail "stdout: got '$out'"
[ "$err" = err ] || fail "stderr: got '$err'"

out=$(head -c 1000000 /dev/zero | "$bin" --timeout 120 -- sha256sum)
[ "${out%% *}" = d29751f2649b32ff572b5e0a9f541ea660a50f94ff0beedfb0b692b924cc8025 ] || fail "stdin sha256: got '$out'"

out=$("$bin" --timeout 120 -e FOO=bar -w /tmp -c 'echo $FOO $(pwd)')
[ "$out" = "bar /tmp" ] || fail "env and workdir: got '$out'"

set +e
"$bin" --timeout 5 -c 'sleep 100' 2>/dev/null
code=$?
set -e
[ "$code" = 124 ] || fail "timeout: got exit code $code"

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
mkdir -p "$tmp/in/sub" "$tmp/out"
echo hello > "$tmp/in/sub/a.txt"
out=$("$bin" --timeout 120 --put "$tmp/in:/work" -c 'cat /work/in/sub/a.txt; echo made > /work/in/new.txt' --get "/work/in:$tmp/out")
[ "$out" = hello ] || fail "put: got '$out'"
[ "$(cat "$tmp/out/in/new.txt")" = made ] || fail "get: new.txt missing"
[ "$(cat "$tmp/out/in/sub/a.txt")" = hello ] || fail "get: a.txt missing"

out=$(echo 'stty size' | TERM=xterm "$bin" --timeout 120 -t -- sh | tr -d '\r' | grep -E '^[0-9]+ [0-9]+$' || true)
[ "$out" = "24 80" ] || fail "tty: got '$out'"

echo "smoke-test: ok"

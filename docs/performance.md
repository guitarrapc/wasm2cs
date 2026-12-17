# Performance

Generated code is .NET code compiled by Roslyn and by the .NET JIT,
ReadyToRun or NativeAOT. Compared with running the same module in a
wasm runtime, two costs disappear:

- **Cold start**: no compilation of the module when the program starts,
  once it is precompiled with ReadyToRun or NativeAOT.
- **Call overhead**: a call into the module is a C# method call.

## wasm2cs vs wasm2go

One wasm module, unkernel's Linux kernel with its emulated arm64
processor, translated by each and run by cs-linux and go-linux. Times
measured inside the guest, on x64.

| Workload | wasm2go (go-linux) | wasm2cs, `dotnet run` (JIT) | wasm2cs, ReadyToRun | wasm2cs, NativeAOT |
|---|---:|---:|---:|---:|
| shell loop, 20,000 iterations | 2.5 s | 3.5 s | **2.2 s** | 2.3 s |
| `dd 8M \| sha256sum` | 1.3 s | 1.8 s | **1.0 s** | **1.0 s** |

- Use ReadyToRun or NativeAOT: the emulator's dispatch functions are
  very large, and the JIT alone compiles them without optimization.
- No comparison with a wasm runtime for .NET has been measured yet.

## Generation-time optimization

On by default (`--no-opt` turns them off), and judged by NativeAOT.
Before a function is written as C#, its wasm goes through a tree form
(as Binaryen keeps one: an instruction's operands are its children,
branches name their target) and back, with these passes, repeated until
nothing changes:

- **Leaf-function inlining** (wasm2go's `lower/inline.go`, with its
  limits): a function with no call in its body, of at most 4 KiB of wasm,
  whose size times its call sites stays under 128 KiB, is spliced into
  its callers as a block. A call outside every loop of the caller is
  inlined only when the callee is at most 24 bytes (about the cost of
  the call); inside a loop the caller's budget applies: a quarter of its
  own size, at least 2 KiB and at most 64 KiB. Without these two limits
  the C# of the Linux kernel grew by 20% (60 MB to 72 MB) and the C#
  compiler's peak memory by a third; with them it grows by 6% (63 MB,
  peak 6.1 GB instead of 7.4 GB) at the same speed. Its parameters and
  locals become locals of the caller, shared by every inlined body, and
  a `return` becomes a branch out of the block. Functions named in
  `--table-calls` stay calls, and with `--step-budget` an inlined call
  still takes its step. `--no-inline` turns it off.
- **Accessors with a slow path inlined into loops**: inside a loop, a
  callee that makes calls is inlined too when it is at most 512 bytes,
  has no loop and has a way through that makes no call (a fast path,
  such as Lua's `lua_geti`, which calls `luaH_getint` or
  `luaV_finishget` only when the table lookup misses). Its calls stay
  calls: an inlined body is not inlined into again. A callee whose every
  way through calls (a wrapper, or a panic that never returns) or that
  starts with a `br_table` (Go's functions, whose resume entries skip
  the calls) is left alone. These draw on a budget of their own: a
  quarter of the caller's size, at least 8 KiB (a sort loop that reads
  and writes a table through six such calls needs it) and at most
  64 KiB. Lua 5.4's `table.sort` of 200,000 numbers: 72 ms to 64 ms (the
  Go compiler inlines the same calls in wasm2go's output: 56 ms). The C#
  grows by 7% for Lua and 6% for the Linux kernel (no change in its
  speed), not at all for Go's wasm. `--no-inline-calls` turns it off.
- **Constant and copy propagation, folding and branch folding**: facts
  about locals (a constant, or a copy of another local) flow forward
  through blocks, ifs and loops; integer instructions on constants are
  folded with wasm's semantics (a division that traps is left alone),
  `x + 0`, `x & -1`, `x != 0` of a comparison and the like are
  simplified, and an `if`, `br_if`, `br_table` or `select` on a constant
  keeps only the way it takes.
- **Dead code**: code after an unconditional branch, writes of locals
  nothing reads (the value stays if it has an effect), dropped pure
  values, and blocks no branch targets (their statements move into the
  enclosing block; loops stay under `--step-budget`, where each takes a
  step).
- **Kept conditions**: LLVM rotates a loop so that its exit test reads
  the counter before the counter advances, and keeps the test in a
  local: `x = i < n; i = i + 1; br_if x`. Kept in a local, the test is a
  `setcc`, a zero-extension and a `test` before the branch. The branch
  takes the comparison itself, and when the statements in between write
  a local the test reads, they run on both edges after the test:
  `if (i < n) { i = i + 1; goto top; } i = i + 1;`. A `br_if` on a
  `local.tee` of a comparison is split the same way. The local keeps its
  value on each edge (`x = 1` and `x = 0`), which the dead-store passes
  drop when nothing reads it. A Rust LZ77 compressor's match loop
  (`while ... && l < 258 && a[l] == b[l]`) ran 8% faster (101.1 to
  92.4 ms, NativeAOT, best of 9); the kernel's shell loops are
  unchanged within noise.
- **Byte idioms**: wasm has no byte swap, so LLVM writes `bswap` as
  `rotr(x & 0x00FF00FF, 8) | (rotl(x, 8) & 0x00FF00FF)`; the emitter
  writes it as `BinaryPrimitives.ReverseEndianness(x)` (one `bswap`, or a
  `movbe` with the load). An integer read byte by byte, little-endian
  (`b[p] | b[p+1] << 8 | ...`), is one load of its width. With memarg
  offsets the bytes cannot wrap and the load replaces them; with
  `i32.add` addresses (which wrap at 4 GiB) the load runs when
  `p + lowest <= 2^32 - width` and the bytes are read one by one
  otherwise, so results and traps stay the same. A Rust SHA-256 ran
  about 3% faster; the kernel has 374 byte swaps and 6 such loads.
- **Local sharing**: the values the tree had to put into locals of their
  own, and the locals of inlined bodies, share locals when their lives
  do not overlap, so a large function stays within the locals the .NET
  JIT tracks.

A function with SIMD, exception handling, tail calls or several
results is left as it is. Then, while the C# is written:

- **Selects as statements**: a `select` becomes a statement that puts
  its value in a temporary (`t = c ? a : b;`), never part of a larger
  expression. The .NET JIT spills every value an expression holds
  across a `?:` into a temporary of the frame, and turns into a
  conditional move only a `?:` whose value a local takes. In unkernel's
  CPU emulator (the flags of `adds`, `subs` and the like) the frame
  shrank from 0x778 to 0x528 bytes and a shell loop ran 4 to 9% faster.
- **Selects on data without a branch**: inside a loop the .NET JIT
  makes no conditional move at all (a loop-carried `cmov` can stall,
  it reasons), so a `?:` there is a branch. LLVM writes `select` where
  the native code is branch-free on purpose (`select_unpredictable` in
  Rust's sorts, sorting networks of min and max), and as branches these
  mispredict about half the time. A select inside a loop whose
  condition reads a variable the same loop loaded from memory or got
  from a call (or computed from one) is written
  `b ^ ((a ^ b) & -(c ? 1 : 0))`: a `setcc` and four operations, no
  branch. Selects on counters, bounds and values read before the loop
  stay `?:`, which the predictor gets right and which costs less than
  the arithmetic when it does. Rust's `sort_unstable` of a million
  `u64` and a `String` sort ran 22% faster (2,137 to 1,670 ms for 30
  rounds, NativeAOT), Go's map insert 13% (68.6 to 59.4 ms) and
  `encoding/json` 2.5%; a Rust text workload whose float parsing takes
  the min of lengths it loads ran about 2% slower; the kernel's shell,
  pipe, find and interpreter loops are unchanged within noise.

- **Memory facts** (wasm2go's MemOpt): within straight-line code, a
  load of bytes that were just loaded or stored, at the same base,
  offset and width, takes the value it already has. A store through
  another base, a call, a label or any other memory operation forgets
  them. The .NET JIT cannot do this itself: it assumes any unsafe store
  may write any address.
- **Covered bounds checks**: with `--bounds-checks`, and in a guarded
  memory64, an access whose check an earlier check of the same address
  in straight-line code implies takes none (wasm2go's
  `memGuardCoverage`). A memory that is not shared keeps its size in a
  local, reread after calls, instead of reading it at every check.
- **Threaded dispatch loops**: a loop that starts with a `br_table` on a
  local, as Go's `GOOS=wasip1` output has in every function, jumps
  straight to a case when the local was just set to a constant, instead
  of through the switch.

### Resume entries

Go's wasm code starts every function with a dispatch loop on its first
parameter: 0 starts the function, any other value resumes it at one of
its blocks (after a goroutine switch or a stack growth unwinds the wasm
stack). Once the jumps inside the function are threaded, the entry
`switch` is the only way into the middle of its loops, and a loop with
more than one entry is one the .NET JIT does not optimize as a loop:
values that should stay in registers through it are spilled. So a
function that starts with such a dispatch loop, whose label nothing else
jumps to, and that has an entry inside a loop gets two methods: the one
calls reach keeps the entries that start at the top, and hands any other
value of the parameter to a copy with every entry (`F12__resume`), before
it does anything else. A resumed frame runs in the copy until it
returns; the calls it makes start in the fast methods again.

The Go program above, NativeAOT, interleaved runs, best of 7:
`crypto/sha256` 21.4 to 18.0 ms, `encoding/json` 45.9 to 42.6,
`sort.Ints` 28.4 to 26.4, map insert 61.9 to 59.1, `compress/flate`
47.0 to 45.9. 741 of its 2,472 functions are split; the binary grows
from 14.8 to 16.4 MB. The kernel has no such functions and is
unchanged. `--no-resume-split` keeps one method per function.

Common subexpressions are left to the .NET JIT, which removes them
itself for pure expressions (it cannot for memory, hence the memory
facts above). The passes are checked against the plain translation on
random functions (`TreeOptimizerTests`), the spec tests, a Go program
and the kernel.

A Go program (`GOOS=wasip1`, Go 1.24) run in NativeAOT, x64, best of 5
runs on a 4-core cloud VM (`GO_SMOKE_BENCH=1 scripts/go-smoke.sh` runs
it, with native Go beside it):

| Workload | `--no-opt` | default | Native Go |
|---|---:|---:|---:|
| `sort.Ints`, 300,000 | 58.6 ms | **45.0 ms** | 28.9 ms |
| `encoding/json` round trip, 5,000 records | 89.5 ms | **68.7 ms** | 20.5 ms |
| `compress/flate`, 1 MiB | 96.2 ms | **70.0 ms** | 41.2 ms |
| `crypto/sha256`, 4 MiB | 34.7 ms | 31.6 ms | 3.0 ms |
| map insert, 400,000 | 114.3 ms | **91.7 ms** | 35.2 ms |

Go inlines its own small functions before it writes wasm, so inlining
changes these by 1 to 3%. The kernel above is C compiled by LLVM: the
memory facts and the folding find nothing left in it, but leaf
inlining makes an interpreted shell loop with `sha256sum` of 32 MiB
about 5% faster (16.8 s against 17.9 s, NativeAOT, mean of 3).

## SIMD

A `v128` is a `Vector128<byte>`, and each SIMD instruction is a method
of `Wasm2Cs.Runtime.Simd` that the .NET JIT inlines. Most are one
`Vector128` operation with wasm's semantics on every platform. The
others are built from them: `i8x16.shuffle` is one table lookup
(`pshufb`, `tbl`) when its lanes come from one operand, which the
generator sees from the constant lanes, and an OR of two otherwise;
`i8x16.popcnt` looks up each nibble; the saturating, narrowing,
pairwise, dot-product and float min/max/pmin/pmax instructions and the
`i32x4` conversions use `Vector128`'s own (or `pavgb`, `pmulhrsw`,
`pmaddwd`, `urhadd`, `sqrdmulh` where the platform has them, with a
portable form otherwise). The spec tests pass with hardware intrinsics
on and off (`DOTNET_EnableHWIntrinsic=0`, `DOTNET_EnableAVX=0`).

A Rust SHA-256 built with `-C target-feature=+simd128` (LLVM vectorizes
its message schedule with shuffles) ran in 101.8 ms when shuffles went
lane by lane, and in 15.8 ms with them as above (NativeAOT, best of 5),
against 16.9 ms for the same program built without SIMD.

## Build time

See [Large modules](large-modules.md#split-files).

using System.Reflection;
using Wasm2Cs.CodeGen;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasm;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>
/// The tree optimizer (constant and copy propagation, folding, branch folding, dead code, leaf
/// inlining) against the plain translation: random integer functions, with constants, locals, ifs,
/// br_ifs, selects, loops, traps and calls of small leaf helpers, must give the same results (or
/// trap alike) with and without it, with and without a step budget (which also counts the same).
/// </summary>
public sealed class TreeOptimizerTests
{
    private const int Mains = 48;
    private const int Helpers = 8;

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    // Seeds that found bugs: a constant divisor C# folds (12), a dropped signed division by -1 (63),
    // a tee of a local whose read waits below it (109), a function's value read from a recomputed local (3029).
    [InlineData(12, false)]
    [InlineData(63, true)]
    [InlineData(109, false)]
    [InlineData(557, false)]
    // .NET 11's JIT folding a rotate of constants into an int it takes for non-negative (the
    // unoptimized output was wrong; rotates are written as shifts now): 1139, 4306, 4924.
    [InlineData(1139, false)]
    [InlineData(4306, true)]
    [InlineData(4924, true)]
    [InlineData(3020, true)]
    [InlineData(3029, false)]
    public void RandomFunctionsGiveTheSameResults(int seed, bool stepBudget) => Compare(seed, stepBudget, memory: false);

    /// <summary>The same with loads and stores (always in bounds: a dead load may go, as in wasm2go).</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(4, true)]
    [InlineData(6, false)]
    // A size reread put between an if's header and its body (--bounds-checks): 3078, 3114.
    [InlineData(3078, true)]
    [InlineData(3114, true)]
    public void RandomFunctionsWithMemoryGiveTheSameResults(int seed, bool stepBudget) => Compare(seed, stepBudget, memory: true);

    /// <summary>The same with memory.grow and memory.size too (at most 4 pages; accesses stay in the first).</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(3, true)]
    [InlineData(6, false)]
    public void RandomFunctionsThatGrowMemoryGiveTheSameResults(int seed, bool stepBudget) => Compare(seed, stepBudget, memory: true, grow: true);

    /// <summary>The same with globals and dispatch loops (a loop that starts with a br_table on a state local, as Go writes them).</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public void RandomDispatchLoopsGiveTheSameResults(int seed, bool stepBudget) => Compare(seed, stepBudget, memory: true, control: true);

    /// <summary>The same with helpers that always return one constant (their callers' tests of it fold).</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public void RandomConstantReturnsGiveTheSameResults(int seed, bool stepBudget) => Compare(seed, stepBudget, memory: true, control: true, constant: true);

    /// <summary>The same with tests kept in a local for a later branch (loop latches as LLVM rotates them).</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public void RandomKeptConditionsGiveTheSameResults(int seed, bool stepBudget) => Compare(seed, stepBudget, memory: true, control: true, conditions: true);

    /// <summary>The same with helpers that call a later helper on a slow path (inlined into loops with their calls).</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public void RandomInlinedCallsGiveTheSameResults(int seed, bool stepBudget) => Compare(seed, stepBudget, memory: true, control: true, calls: true);

    /// <summary>
    /// Accesses that may leave the memory (addresses up to 128 KiB in a 64 KiB memory), with
    /// --bounds-checks: the optimized build with the checks an earlier access covers left out
    /// against the same build with every check, so both trap at the same access.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void CoveredChecksTrapTheSame(int seed)
    {
        var wasm = new Generator(seed, memory: true, control: true, oob: true).Module();
        var checkedAll = New(wasm, optimize: true, stepBudget: false, boundsChecks: true, elide: false);
        var elided = New(wasm, optimize: true, stepBudget: false, boundsChecks: true);
        var rng = new Random(seed * 7919);
        long[] interesting = [0, 1, -1, 2, 7, 31, 32, 63, 64, int.MinValue, int.MaxValue, uint.MaxValue, long.MinValue, long.MaxValue];
        long Arg() => rng.Next(3) == 0 ? interesting[rng.Next(interesting.Length)] : rng.NextInt64(long.MinValue, long.MaxValue);
        for (int f = 0; f < Mains; f++)
            for (int k = 0; k < 40; k++)
            {
                object[] args = [(int)Arg(), (int)Arg(), Arg(), Arg()];
                var a = Run(checkedAll, "f" + f, args);
                var b = Run(elided, "f" + f, args);
                Assert.True(Equals(a, b), $"seed {seed}, f{f}({string.Join(", ", args)}): {a} with every check, {b} with covered ones left out");
                Assert.True(Memory(checkedAll).SequenceEqual(Memory(elided)), $"seed {seed}, f{f}({string.Join(", ", args)}): the memories differ");
            }
    }

    private static void Compare(int seed, bool stepBudget, bool memory, bool grow = false, bool control = false, bool constant = false, bool conditions = false, bool calls = false)
    {
        var wasm = new Generator(seed, memory, grow, control, constant: constant, conditions: conditions, calls: calls).Module();
        // Explicit bounds checks for a third of the memory seeds (sizes kept in locals, covered checks left out).
        bool checks = memory && seed % 3 == 0;
        // A fifth of the seeds also move blocks and loops of the optimized build into methods of their own.
        int outline = seed % 5 == 1 ? 40 : 0;
        // With a step budget, even seeds take steps at loop headers only (both builds).
        bool loopsOnly = stepBudget && seed % 2 == 0;
        var plain = New(wasm, optimize: false, stepBudget, checks, loopsOnly: loopsOnly);
        // Without a step budget, odd seeds check for interrupts at the loop headers of the optimized build.
        var fast = New(wasm, optimize: true, stepBudget, checks, outline, interruptChecks: !stepBudget && seed % 2 == 1, loopsOnly: loopsOnly);
        var rng = new Random(seed * 7919);
        long[] interesting = [0, 1, -1, 2, 7, 31, 32, 63, 64, int.MinValue, int.MaxValue, uint.MaxValue, long.MinValue, long.MaxValue];
        long Arg() => rng.Next(3) == 0 ? interesting[rng.Next(interesting.Length)] : rng.NextInt64(long.MinValue, long.MaxValue);
        for (int f = 0; f < Mains; f++)
        {
            for (int k = 0; k < 40; k++)
            {
                object[] args = [(int)Arg(), (int)Arg(), Arg(), Arg()];
                ulong p0 = stepBudget ? Steps(plain) : 0, f0 = stepBudget ? Steps(fast) : 0;
                var a = Run(plain, "f" + f, args);
                var b = Run(fast, "f" + f, args);
                Assert.True(Equals(a, b), $"seed {seed}, f{f}({string.Join(", ", args)}): {a} without the optimizer, {b} with it");
                if (memory)
                    Assert.True(Memory(plain).SequenceEqual(Memory(fast)), $"seed {seed}, f{f}({string.Join(", ", args)}): the memories differ");
                // A trap leaves out the steps a function kept in a local, so only calls that return are compared.
                if (stepBudget && a is not "trap")
                {
                    ulong dp = Steps(plain) - p0, df = Steps(fast) - f0;
                    Assert.True(dp == df, $"seed {seed}, f{f}({string.Join(", ", args)}): {dp} steps without the optimizer, {df} with it");
                }
            }
        }
    }

    [Fact]
    public void LeafFunctionsAreInlined()
    {
        // The generated helpers are within the limits and every call of f0.. is in a loop or not:
        // without --no-inline some of their calls are spliced in.
        var wasm = new Generator(1, memory: false).Module();
        string Source(bool inline) => string.Concat(ModuleEmitter.Translate(Parser.Parse(wasm),
            new TranslateOptions { Namespace = "T", ClassName = "M", Inline = inline }).Sources.Values);
        int Calls(string s) => System.Text.RegularExpressions.Regex.Matches(s, "F" + Mains + "[0-9]*\\(m, ").Count;
        Assert.True(Calls(Source(true)) < Calls(Source(false)));
    }

    // (func $tiny (param i32) (result i32) (i32.add (local.get 0) (i32.const 1)))           ;; 7 bytes
    // (func $big (param i32) (result i32) ... 30 bytes of arithmetic on the parameter ...)
    // (func (export "outside") (param i32) (result i32) (i32.add (call $tiny ..) (call $big ..)))
    // (func (export "inside") (param $n i32) (result i32) (local $s i32)
    //   (loop $l (local.set $s (i32.add (local.get $s) (call $big (local.get $n))))
    //     (br_if $l (local.tee $n (i32.sub (local.get $n) (i32.const 1))))) (local.get $s))
    private static readonly byte[] s_placement =
    [
        0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00, 0x01, 0x06, 0x01, 0x60, 0x01, 0x7f, 0x01, 0x7f,
        0x03, 0x05, 0x04, 0x00, 0x00, 0x00, 0x00, 0x07, 0x14, 0x02, 0x07, 0x6f, 0x75, 0x74, 0x73, 0x69,
        0x64, 0x65, 0x00, 0x02, 0x06, 0x69, 0x6e, 0x73, 0x69, 0x64, 0x65, 0x00, 0x03, 0x0a, 0x50, 0x04,
        0x07, 0x00, 0x20, 0x00, 0x41, 0x01, 0x6a, 0x0b, 0x1e, 0x00, 0x20, 0x00, 0x41, 0xb9, 0xe0, 0x00,
        0x6a, 0x41, 0xa6, 0x05, 0x73, 0x20, 0x00, 0x41, 0x03, 0x74, 0x20, 0x00, 0x41, 0x07, 0x77, 0x6a,
        0x6c, 0x41, 0x9f, 0x8d, 0x06, 0x73, 0x0b, 0x0b, 0x00, 0x20, 0x00, 0x10, 0x00, 0x20, 0x00, 0x10,
        0x01, 0x6a, 0x0b, 0x1b, 0x01, 0x01, 0x7f, 0x03, 0x40, 0x20, 0x01, 0x20, 0x00, 0x10, 0x01, 0x6a,
        0x21, 0x01, 0x20, 0x00, 0x41, 0x01, 0x6b, 0x22, 0x00, 0x0d, 0x00, 0x0b, 0x20, 0x01, 0x0b,
    ];

    [Fact]
    public void OnlyTinyCalleesAreInlinedOutsideLoops()
    {
        var t = ModuleEmitter.Translate(Parser.Parse(s_placement), new TranslateOptions { Namespace = "T", ClassName = "M" });
        string src = string.Concat(t.Sources.Values);
        string Method(string name)
        {
            int i = src.IndexOf("internal static int " + name + "(", StringComparison.Ordinal);
            return src[i..src.IndexOf("\n    }\n", i, StringComparison.Ordinal)];
        }
        Assert.DoesNotContain("F0(m, ", Method("F2"));  // tiny: inlined
        Assert.Contains("F1(m, ", Method("F2"));        // big, outside any loop: a call
        Assert.DoesNotContain("F1(m, ", Method("F3"));  // big, in a loop: inlined
        Assert.Equal(1, t.DeadFunctions);               // tiny has no caller left
    }

    // (memory 1)
    // (func (export "f") (param $p i32) (result i32) (local $x i32)
    //   (local.set $x (i32.load offset=8 (local.get $p)))    ;; overwritten before any read
    //   (local.set $x (i32.load offset=16 (local.get $p))) (local.get $x))
    // (func (export "g") (param $n i32) (result i32) (local $s i32)
    //   (local.set $s (i32.const 5))                         ;; read by the loop
    //   (loop $l (local.set $s (i32.add (local.get $s) (i32.const 1)))
    //     (br_if $l (local.tee $n (i32.sub (local.get $n) (i32.const 1))))) (local.get $s))
    private static readonly byte[] s_overwritten =
    [
        0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00, 0x01, 0x06, 0x01, 0x60, 0x01, 0x7f, 0x01, 0x7f,
        0x03, 0x03, 0x02, 0x00, 0x00, 0x05, 0x03, 0x01, 0x00, 0x01, 0x07, 0x09, 0x02, 0x01, 0x66, 0x00,
        0x00, 0x01, 0x67, 0x00, 0x01, 0x0a, 0x34, 0x02, 0x14, 0x01, 0x01, 0x7f, 0x20, 0x00, 0x28, 0x02,
        0x08, 0x21, 0x01, 0x20, 0x00, 0x28, 0x02, 0x10, 0x21, 0x01, 0x20, 0x01, 0x0b, 0x1d, 0x01, 0x01,
        0x7f, 0x41, 0x05, 0x21, 0x01, 0x03, 0x40, 0x20, 0x01, 0x41, 0x01, 0x6a, 0x21, 0x01, 0x20, 0x00,
        0x41, 0x01, 0x6b, 0x22, 0x00, 0x0d, 0x00, 0x0b, 0x20, 0x01, 0x0b,
    ];

    [Fact]
    public void OverwrittenWritesAndTheirLoadsAreRemoved()
    {
        var t = ModuleEmitter.Translate(Parser.Parse(s_overwritten), new TranslateOptions { Namespace = "T", ClassName = "M" });
        string src = string.Concat(t.Sources.Values);
        Assert.DoesNotContain("8UL)", src);   // the overwritten load is gone
        Assert.Contains("16UL)", src);
        var inst = New(s_overwritten, optimize: true, stepBudget: false);
        Assert.Equal(0, Run(inst, "f", [0]));
        Assert.Equal(8, Run(inst, "g", [3])); // the write before the loop stays
    }

    // (func (export "f") (param $p i32) (result i32) (local $x i32)
    //   (local.set $x (i32.and (i32.shr_u (local.get $p) (i32.const 4)) (i32.const 15)))
    //   (i32.add (local.get $x) (local.get $x)))
    private static readonly byte[] s_cheap =
    [
        0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00, 0x01, 0x06, 0x01, 0x60, 0x01, 0x7f, 0x01, 0x7f,
        0x03, 0x02, 0x01, 0x00, 0x07, 0x05, 0x01, 0x01, 0x66, 0x00, 0x00, 0x0a, 0x15, 0x01, 0x13, 0x01,
        0x01, 0x7f, 0x20, 0x00, 0x41, 0x04, 0x76, 0x41, 0x0f, 0x71, 0x21, 0x01, 0x20, 0x01, 0x20, 0x01,
        0x6a, 0x0b,
    ];

    [Fact]
    public void CheapValuesOfParametersAreComputedWhereTheyAreRead()
    {
        var t = ModuleEmitter.Translate(Parser.Parse(s_cheap), new TranslateOptions { Namespace = "T", ClassName = "M" });
        string src = string.Concat(t.Sources.Values);
        Assert.DoesNotContain("l1 =", src);
        var inst = New(s_cheap, optimize: true, stepBudget: false);
        Assert.Equal(2 * ((0x1234 >>> 4) & 15), Run(inst, "f", [0x1234]));
    }

    private static object Run(object inst, string name, object[] args)
    {
        var m = inst.GetType().GetMembers(BindingFlags.Public | BindingFlags.Instance).OfType<MethodInfo>()
            .First(m => m.GetCustomAttribute<WasmExportAttribute>()?.Name == name);
        try { return m.Invoke(inst, args)!; }
        catch (TargetInvocationException) { return "trap"; }
    }

    private static byte[] Memory(object m) =>
        ((LinearMemory)m.GetType().GetField("Mem0", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(m)!).Span.ToArray();

    private static ulong Steps(object m) => (ulong)m.GetType().GetProperty("Steps")!.GetValue(m)!;

    private static object New(byte[] wasm, bool optimize, bool stepBudget, bool boundsChecks = false, int outline = 0, bool elide = true, bool interruptChecks = false, bool loopsOnly = false)
    {
        var t = ModuleEmitter.Translate(Parser.Parse(wasm), new TranslateOptions { Namespace = "T", ClassName = "M", Optimize = optimize, StepBudget = stepBudget, InterruptChecks = interruptChecks, StepsAtLoopsOnly = loopsOnly, BoundsChecks = boundsChecks, OutlineThreshold = outline, ElideCoveredChecks = elide });
        // Optimized IL, as a build of the module would be: the .NET JIT's unoptimized code of some
        // of these functions throws NullReferenceException where it should not (seed 557).
        var asm = Harness.CSharpCompiler.Compile("tree_" + Guid.NewGuid().ToString("N")[..8], t.Sources.Select(s => (s.Key, s.Value)), optimize: true);
        var type = asm.GetType("T.M", throwOnError: true)!;
        return Activator.CreateInstance(type, Activator.CreateInstance(type.GetNestedType("Imports")!))!;
    }

    /// <summary>
    /// Writes a module of <see cref="Mains"/> exported functions f0.. and <see cref="Helpers"/>
    /// helpers, all (i32, i32, i64, i64) -> i64 with locals 4, 5 (i32) and 6, 7 (i64).
    /// </summary>
    private sealed class Generator(int seed, bool memory, bool grow = false, bool control = false, bool oob = false, bool constant = false, bool conditions = false, bool calls = false)
    {
        private readonly Random _r = new(seed);
        // Draws for memory.grow and memory.size come from their own source, so the rest of a seed's module stays as it was.
        private readonly Random _g = new(seed ^ 0x5BD1E995);
        private readonly Random _c = new(seed ^ 0x27D4EB2F);
        private readonly Random _o = new(seed ^ 0x165667B1);
        private readonly Random _k = new(seed ^ 0x61C88647);
        private readonly Random _q = new(seed ^ 0x3C6EF372);
        private readonly Random _a = new(seed ^ 0x7F4A7C15);
        private List<byte> _b = [];
        private bool _helper;
        private int _depth;

        private static readonly long[] s_consts = [0, 1, -1, 2, 3, 8, 31, 32, 33, 63, 64, 255, 0x7FFFFFFF, -0x80000000L, 0xFFFFFFFFL, 0x100000000L, long.MinValue, long.MaxValue];

        public byte[] Module()
        {
            var bodies = new List<byte[]>();
            for (int i = 0; i < Mains + Helpers; i++)
            {
                _helper = i >= Mains;
                _b = [];
                _b.AddRange([0x02, 0x02, 0x7F, 0x02, 0x7E]); // locals: 2 x i32, 2 x i64
                // Some helpers return one constant whatever happens (as Go's panic functions return 1):
                // by return, by a branch to the function's label and by falling off its end.
                long? k = constant && _helper && _k.Next(2) == 0 ? s_consts[_k.Next(s_consts.Length)] : null;
                if (k is { } c0 && _k.Next(2) == 0)
                {
                    Expr(false, 2);
                    _b.AddRange([0x04, 0x40, 0x42]);
                    S(_b, c0);
                    if (_k.Next(2) == 0) _b.Add(0x0F);
                    else _b.AddRange([0x0C, 0x01]);
                    _b.Add(0x0B);
                }
                // Some helpers call a later helper (so no recursion) when a test holds: a slow path,
                // with the result in local 6, or returned.
                if (calls && _helper && i < Mains + Helpers - 1 && _a.Next(2) == 0)
                {
                    Expr(false, 2);
                    _b.AddRange([0x04, 0x40]);
                    Expr(false, 2);
                    Expr(false, 2);
                    Expr(true, 2);
                    Expr(true, 2);
                    _b.Add(0x10);
                    U(_b, i + 1 + _a.Next(Mains + Helpers - 1 - i));
                    _b.AddRange(_a.Next(2) == 0 ? [0x0F] : [0x21, 0x06]);
                    _b.Add(0x0B);
                }
                int stmts = _r.Next(1, 5);
                for (int s = 0; s < stmts; s++) Statement();
                Expr(true, 4);
                if (k is { } c1)
                {
                    _b.AddRange([0x1A, 0x42]);
                    S(_b, c1);
                }
                _b.Add(0x0B);
                bodies.Add([.. _b]);
            }
            var m = new List<byte> { 0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00 };
            Section(m, 1, new List<byte> { 0x01, 0x60, 0x04, 0x7F, 0x7F, 0x7E, 0x7E, 0x01, 0x7E });
            var funcs = new List<byte>();
            U(funcs, Mains + Helpers);
            for (int i = 0; i < Mains + Helpers; i++) funcs.Add(0x00);
            Section(m, 3, funcs);
            if (memory) Section(m, 5, grow ? new List<byte> { 0x01, 0x01, 0x01, 0x04 } : new List<byte> { 0x01, 0x00, 0x01 }); // one page (up to 4)
            // Two mutable globals: i32 and i64.
            if (control) Section(m, 6, new List<byte> { 0x02, 0x7F, 0x01, 0x41, 0x07, 0x0B, 0x7E, 0x01, 0x42, 0x05, 0x0B });
            var exports = new List<byte>();
            U(exports, Mains);
            for (int i = 0; i < Mains; i++)
            {
                var name = System.Text.Encoding.ASCII.GetBytes("f" + i);
                U(exports, name.Length);
                exports.AddRange(name);
                exports.Add(0x00);
                U(exports, i);
            }
            Section(m, 7, exports);
            var code = new List<byte>();
            U(code, bodies.Count);
            foreach (var body in bodies)
            {
                U(code, body.Length);
                code.AddRange(body);
            }
            Section(m, 10, code);
            return [.. m];
        }

        private static void Section(List<byte> m, byte id, List<byte> content)
        {
            m.Add(id);
            U(m, content.Count);
            m.AddRange(content);
        }

        private static void U(List<byte> b, long v)
        {
            ulong x = (ulong)v;
            do
            {
                byte c = (byte)(x & 0x7F);
                x >>= 7;
                b.Add(x != 0 ? (byte)(c | 0x80) : c);
            } while (x != 0);
        }

        private static void S(List<byte> b, long v)
        {
            while (true)
            {
                byte c = (byte)(v & 0x7F);
                v >>= 7;
                if ((v == 0 && (c & 0x40) == 0) || (v == -1 && (c & 0x40) != 0)) { b.Add(c); return; }
                b.Add((byte)(c | 0x80));
            }
        }

        private void Const(bool i64)
        {
            long v = _r.Next(3) == 0 ? _r.NextInt64() : s_consts[_r.Next(s_consts.Length)];
            _b.Add(i64 ? (byte)0x42 : (byte)0x41);
            S(_b, i64 ? v : (int)v);
        }

        private void Statement()
        {
            if (oob && _o.Next(2) == 0)
            {
                // More accesses, and writes of local 4 between them.
                if (_o.Next(2) == 0) Store();
                else { Expr(false, 2); _b.AddRange([0x21, 0x04]); }
                return;
            }
            if (control && _depth == 0 && _c.Next(4) == 0)
            {
                Dispatch();
                return;
            }
            if (conditions && _q.Next(3) == 0)
            {
                if (_q.Next(2) == 0) Latch(); else Forward();
                return;
            }
            if (control && _c.Next(6) == 0)
            {
                // global.set
                bool g64 = _c.Next(2) == 0;
                Expr(g64, 2);
                _b.AddRange([0x24, g64 ? (byte)1 : (byte)0]);
                return;
            }
            if (grow && _g.Next(6) == 0)
            {
                // memory.grow by 0 or 1 page (fails with -1 at the maximum), its result kept or dropped.
                _b.AddRange([0x41, (byte)_g.Next(2), 0x40, 0x00]);
                if (_g.Next(2) == 0) _b.Add(0x1A); else _b.AddRange([0x21, 0x04]);
                return;
            }
            int k = _r.Next(memory ? 6 : 5);
            if (k == 5)
            {
                Store();
                return;
            }
            switch (k)
            {
                case 0:
                case 1:
                    {
                        bool i64 = _r.Next(2) == 0;
                        Expr(i64, 3);
                        _b.Add(0x21);
                        _b.Add(i64 ? (byte)(6 + _r.Next(2)) : (byte)(4 + _r.Next(2)));
                        break;
                    }
                case 2:
                    {
                        // A short counted loop that adds to local 6.
                        _b.AddRange([0x41, (byte)_r.Next(1, 5), 0x21, 0x05, 0x03, 0x40]);
                        _b.AddRange([0x20, 0x06]);
                        Expr(true, 2);
                        _b.AddRange([0x7C, 0x21, 0x06]);
                        _b.AddRange([0x20, 0x05, 0x41, 0x01, 0x6B, 0x22, 0x05, 0x0D, 0x00, 0x0B]);
                        break;
                    }
                case 3:
                    {
                        // if/else of statements, often on a constant.
                        if (_r.Next(2) == 0) Const(false); else Expr(false, 2);
                        _b.AddRange([0x04, 0x40]);
                        Expr(true, 2);
                        _b.AddRange([0x21, 0x07]);
                        _b.Add(0x05);
                        Expr(false, 2);
                        _b.AddRange([0x21, 0x04]);
                        _b.Add(0x0B);
                        break;
                    }
                default:
                    {
                        // block with a br_if out of it, on a constant or not.
                        _b.AddRange([0x02, 0x40]);
                        Expr(true, 2);
                        _b.AddRange([0x21, 0x06]);
                        if (_r.Next(2) == 0) Const(false); else Expr(false, 2);
                        _b.AddRange([0x0D, 0x00]);
                        Expr(false, 2);
                        _b.AddRange([0x21, 0x05]);
                        _b.Add(0x0B);
                        break;
                    }
            }
        }

        /// <summary>
        /// A loop that tests its counter (local 5) into local 4, then counts down, then branches on
        /// the test, as LLVM rotates loops: <c>x = i &gt; 0; i = i - 1; br_if x</c>. Or tests
        /// with a tee after the count, or the eqz of the test.
        /// </summary>
        private void Latch()
        {
            _b.AddRange([0x41, (byte)_q.Next(0, 5), 0x21, 0x05, 0x03, 0x40]);
            _b.AddRange([0x20, 0x06]);
            Expr(true, 2);
            _b.AddRange([0x7C, 0x21, 0x06]);
            switch (_q.Next(4))
            {
                case 0: // x = i > 0; i = i - 1; [l7 = ..]; br_if x
                case 1: // x = i <= 0; i = i - 1; [l7 = ..]; br_if (eqz x)
                    bool eqz = _q.Next(2) == 1;
                    _b.AddRange([0x20, 0x05, 0x41, 0x00, eqz ? (byte)0x4C : (byte)0x4A, 0x21, 0x04]);
                    _b.AddRange([0x20, 0x05, 0x41, 0x01, 0x6B, 0x21, 0x05]);
                    // At times a write in between too (of locals the test does not read: an
                    // expression could write the test's local 4 and never end the loop).
                    if (_q.Next(2) == 0) _b.AddRange([0x20, 0x06, 0x20, 0x07, new byte[] { 0x7C, 0x85, 0x7E }[_q.Next(3)], 0x21, 0x07]);
                    _b.AddRange([0x20, 0x04]);
                    if (eqz) _b.Add(0x45);
                    _b.AddRange([0x0D, 0x00]);
                    break;
                case 2: // i = i - 1; br_if (tee x (i > 0))
                    _b.AddRange([0x20, 0x05, 0x41, 0x01, 0x6B, 0x21, 0x05]);
                    _b.AddRange([0x20, 0x05, 0x41, 0x00, 0x4A, 0x22, 0x04, 0x0D, 0x00]);
                    break;
                default: // i = i - 1; br_if (eqz (tee x (i <= 0)))
                    _b.AddRange([0x20, 0x05, 0x41, 0x01, 0x6B, 0x21, 0x05]);
                    _b.AddRange([0x20, 0x05, 0x41, 0x00, 0x4C, 0x22, 0x04, 0x45, 0x0D, 0x00]);
                    break;
            }
            _b.Add(0x0B);
        }

        /// <summary>
        /// A test kept in local 4, statements in between (at times writing a local the test reads),
        /// then a br_if out of a block or an if/else on it; local 4 at times read after.
        /// </summary>
        private void Forward()
        {
            bool viaIf = _q.Next(3) == 0;
            if (!viaIf) _b.AddRange([0x02, 0x40]);
            // The test: an i64 comparison of local 6 or 7 with an expression, or eqz of an i32.
            byte t = (byte)(6 + _q.Next(2));
            if (_q.Next(4) == 0) { Expr(false, 2); _b.Add(0x45); }
            else { _b.AddRange([0x20, t]); Expr(true, 1); _b.Add((byte)(0x51 + _q.Next(10))); }
            _b.AddRange([0x21, 0x04]);
            int between = _q.Next(4);
            for (int i = 0; i < between; i++)
            {
                byte l = _q.Next(3) == 0 ? t : (byte)(6 + _q.Next(2));
                Expr(true, 2);
                _b.AddRange([0x21, l]);
            }
            int form = _q.Next(4);
            _b.AddRange([0x20, 0x04]);
            if (form == 1) _b.Add(0x45);
            else if (form >= 2) _b.AddRange([0x41, 0x00, form == 2 ? (byte)0x47 : (byte)0x46]);
            if (viaIf)
            {
                _b.AddRange([0x04, 0x40]);
                Expr(true, 2);
                _b.AddRange([0x21, 0x07]);
                _b.Add(0x05);
                Expr(true, 2);
                _b.AddRange([0x21, 0x06]);
                _b.Add(0x0B);
            }
            else
            {
                _b.AddRange([0x0D, 0x00]);
                Expr(true, 2);
                _b.AddRange([0x21, 0x06]);
                _b.Add(0x0B);
            }
            // The test read after it at times: the local stays live.
            if (_q.Next(2) == 0) _b.AddRange([0x20, 0x06, 0x20, 0x04, 0xAD, 0x7C, 0x21, 0x06]);
        }

        // An address in the page, 16-byte aligned: with an offset of at most 8 an 8-byte access stays in it.
        private void Address(int depth)
        {
            if (oob && _o.Next(2) == 0)
            {
                // A local itself (an i32 parameter or local 4), at times plus a constant: the
                // addresses the covered-check pass reasons about.
                _b.AddRange([0x20, new byte[] { 0, 1, 4, 4, 4 }[_o.Next(5)]]);
                if (_o.Next(3) == 0) { _b.Add(0x41); S(_b, _o.Next(0, 40)); _b.Add(0x6A); }
                return;
            }
            Expr(false, depth - 1);
            _b.Add(0x41);
            S(_b, oob ? 0x1FFF0 : 0xFFF0);
            _b.Add(0x71);
        }

        private void MemArg(int align)
        {
            _b.Add((byte)_r.Next(align + 1));
            _b.Add((byte)_r.Next(9));
        }

        private void Load(bool i64, int depth)
        {
            Address(depth);
            if (i64)
            {
                // i64.load, load8_s/u, load16_s/u, load32_s/u
                int op = new[] { 0x29, 0x30, 0x31, 0x32, 0x33, 0x34, 0x35 }[_r.Next(7)];
                _b.Add((byte)op);
                MemArg(op switch { 0x29 => 3, 0x30 or 0x31 => 0, 0x32 or 0x33 => 1, _ => 2 });
            }
            else
            {
                // i32.load, load8_s/u, load16_s/u
                int op = new[] { 0x28, 0x2C, 0x2D, 0x2E, 0x2F }[_r.Next(5)];
                _b.Add((byte)op);
                MemArg(op switch { 0x28 => 2, 0x2C or 0x2D => 0, _ => 1 });
            }
        }

        private void Store()
        {
            Address(3);
            bool i64 = _r.Next(2) == 0;
            Expr(i64, 3);
            // i32.store, store8, store16; i64.store, store8, store16, store32
            int op = i64 ? new[] { 0x37, 0x3C, 0x3D, 0x3E }[_r.Next(4)] : new[] { 0x36, 0x3A, 0x3B }[_r.Next(3)];
            _b.Add((byte)op);
            MemArg(op switch { 0x37 => 3, 0x36 or 0x3E => 2, 0x3B or 0x3D => 1, _ => 0 });
        }

        /// <summary>
        /// A dispatch loop: a loop that starts with a br_table on local 4 (its state), cases that
        /// set the state (often to a constant) and branch back, counted down in local 5 so it ends.
        /// (block $exit (loop $top (block $c2 (block $c1 (block $c0 (br_table $c0 $c1 $c2 $exit (state)))
        ///   case 0) case 1) case 2)))
        /// </summary>
        private void Dispatch()
        {
            _depth++;
            _b.AddRange([0x41, (byte)_c.Next(1, 9), 0x21, 0x05]);
            _b.AddRange([0x02, 0x40, 0x03, 0x40, 0x02, 0x40, 0x02, 0x40, 0x02, 0x40]);
            // The state: local 4, or an expression of it.
            _b.AddRange([0x20, 0x04]);
            if (_c.Next(2) == 0) { _b.AddRange([0x41, 0x03, 0x71]); }
            _b.AddRange([0x0E, 0x03, 0x00, 0x01, 0x02, 0x04]);
            for (int c = 0; c < 3; c++)
            {
                _b.Add(0x0B); // end of block $c<c>: case c's code follows
                // Inside: the blocks of the later cases, $top, $exit.
                int top = 2 - c, exit = 3 - c;
                Expr(_c.Next(2) == 0, 2);
                _b.Add(0x1A);
                if (_c.Next(2) == 0) { bool w = _c.Next(2) == 0; Expr(w, 2); _b.AddRange([0x21, w ? (byte)(6 + _c.Next(2)) : (byte)4]); }
                if (c == 2 && _c.Next(2) == 0) continue; // the last case may fall out of the loop
                // Next state: a constant (a direct jump once threaded) or computed.
                if (_c.Next(3) != 0) { _b.Add(0x41); S(_b, _c.Next(-1, 5)); } else Expr(false, 2);
                _b.AddRange([0x21, 0x04]);
                // Count down; leave at zero.
                _b.AddRange([0x20, 0x05, 0x45, 0x0D, (byte)exit]);
                _b.AddRange([0x20, 0x05, 0x41, 0x01, 0x6B, 0x21, 0x05]);
                _b.AddRange([0x0C, (byte)top]);
            }
            _b.AddRange([0x0B, 0x0B]); // end loop, end block $exit
            _depth--;
        }

        private void Expr(bool i64, int depth)
        {
            if (control && _c.Next(10) == 0)
            {
                _b.AddRange([0x23, i64 ? (byte)1 : (byte)0]); // global.get
                return;
            }
            if (grow && !i64 && _g.Next(12) == 0)
            {
                _b.AddRange([0x3F, 0x00]); // memory.size
                return;
            }
            if (depth <= 0 || _r.Next(5) == 0)
            {
                if (_r.Next(2) == 0) Const(i64);
                else { _b.Add(0x20); _b.Add(i64 ? (byte)(_r.Next(2) == 0 ? 2 + _r.Next(2) : 6 + _r.Next(2)) : (byte)(_r.Next(2) == 0 ? _r.Next(2) : 4 + _r.Next(2))); }
                return;
            }
            _depth++;
            int n = _helper ? 10 : 11;
            int k = _r.Next(memory ? n + 1 : n);
            if (k == n)
            {
                Load(i64, depth);
                _depth--;
                return;
            }
            switch (k)
            {
                case 0 or 1 or 2:
                    Expr(i64, depth - 1);
                    Expr(i64, depth - 1);
                    _b.Add(i64 ? (byte)(0x7C + _r.Next(15)) : (byte)(0x6A + _r.Next(15)));
                    break;
                case 3:
                    if (i64)
                    {
                        Expr(true, depth - 1);
                        _b.Add(new byte[] { 0x79, 0x7A, 0x7B, 0xC2, 0xC3, 0xC4 }[_r.Next(6)]);
                    }
                    else
                    {
                        Expr(false, depth - 1);
                        _b.Add(new byte[] { 0x67, 0x68, 0x69, 0xC0, 0xC1, 0x45 }[_r.Next(6)]);
                    }
                    break;
                case 4:
                    if (i64) { Expr(false, depth - 1); _b.Add(_r.Next(2) == 0 ? (byte)0xAC : (byte)0xAD); }
                    else if (_r.Next(2) == 0) { Expr(true, depth - 1); _b.Add(0xA7); }
                    else { Expr(true, depth - 1); _b.Add(0x50); }
                    break;
                case 5:
                    {
                        // A comparison of either width.
                        bool w = _r.Next(2) == 0;
                        Expr(w, depth - 1);
                        Expr(w, depth - 1);
                        _b.Add(w ? (byte)(0x51 + _r.Next(10)) : (byte)(0x46 + _r.Next(10)));
                        if (i64) _b.Add(0xAD);
                        break;
                    }
                case 6:
                    Expr(i64, depth - 1);
                    Expr(i64, depth - 1);
                    if (_r.Next(2) == 0) Const(false); else Expr(false, depth - 1);
                    _b.Add(0x1B);
                    break;
                case 7:
                    if (_r.Next(2) == 0) Const(false); else Expr(false, depth - 1);
                    _b.AddRange([0x04, i64 ? (byte)0x7E : (byte)0x7F]);
                    Expr(i64, depth - 1);
                    _b.Add(0x05);
                    Expr(i64, depth - 1);
                    _b.Add(0x0B);
                    break;
                case 8:
                    // block (result) with a br_if carrying a value.
                    _b.AddRange([0x02, i64 ? (byte)0x7E : (byte)0x7F]);
                    Expr(i64, depth - 1);
                    if (_r.Next(2) == 0) Const(false); else Expr(false, depth - 1);
                    _b.AddRange([0x0D, 0x00, 0x1A]);
                    Expr(i64, depth - 1);
                    _b.Add(0x0B);
                    break;
                case 9:
                    Expr(i64, depth - 1);
                    _b.Add(0x22);
                    // Not local 5: the loops count with it.
                    _b.Add(i64 ? (byte)(6 + _r.Next(2)) : (byte)4);
                    break;
                default:
                    // A helper (a leaf), so the inliner has something to do.
                    Expr(false, depth - 1);
                    Expr(false, depth - 1);
                    Expr(true, depth - 1);
                    Expr(true, depth - 1);
                    _b.Add(0x10);
                    U(_b, Mains + _r.Next(Helpers));
                    if (!i64) _b.Add(0xA7);
                    break;
            }
            _depth--;
        }
    }
}

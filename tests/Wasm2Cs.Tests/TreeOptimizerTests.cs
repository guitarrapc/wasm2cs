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
    public void RandomFunctionsGiveTheSameResults(int seed, bool stepBudget)
    {
        var wasm = new Generator(seed).Module();
        var plain = New(wasm, optimize: false, stepBudget);
        var fast = New(wasm, optimize: true, stepBudget);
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
        var wasm = new Generator(1).Module();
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

    private static ulong Steps(object m) => (ulong)m.GetType().GetProperty("Steps")!.GetValue(m)!;

    private static object New(byte[] wasm, bool optimize, bool stepBudget)
    {
        var t = ModuleEmitter.Translate(Parser.Parse(wasm), new TranslateOptions { Namespace = "T", ClassName = "M", Optimize = optimize, StepBudget = stepBudget });
        // Optimized IL, as a build of the module would be: the .NET JIT's unoptimized code of some
        // of these functions throws NullReferenceException where it should not (seed 557).
        var asm = Harness.CSharpCompiler.Compile("tree_" + Guid.NewGuid().ToString("N")[..8], t.Sources.Select(s => (s.Key, s.Value)), optimize: true);
        var type = asm.GetType("T.M", throwOnError: true)!;
        return Activator.CreateInstance(type, Activator.CreateInstance(type.GetNestedType("Imports")!))!;
    }

    /// <summary>
    /// Writes a module of <see cref="Mains"/> exported functions f0.. and <see cref="Helpers"/> leaf
    /// helpers, all (i32, i32, i64, i64) -> i64 with locals 4, 5 (i32) and 6, 7 (i64).
    /// </summary>
    private sealed class Generator(int seed)
    {
        private readonly Random _r = new(seed);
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
                int stmts = _r.Next(1, 5);
                for (int s = 0; s < stmts; s++) Statement();
                Expr(true, 4);
                _b.Add(0x0B);
                bodies.Add([.. _b]);
            }
            var m = new List<byte> { 0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00 };
            Section(m, 1, new List<byte> { 0x01, 0x60, 0x04, 0x7F, 0x7F, 0x7E, 0x7E, 0x01, 0x7E });
            var funcs = new List<byte>();
            U(funcs, Mains + Helpers);
            for (int i = 0; i < Mains + Helpers; i++) funcs.Add(0x00);
            Section(m, 3, funcs);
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
            switch (_r.Next(5))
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

        private void Expr(bool i64, int depth)
        {
            if (depth <= 0 || _r.Next(5) == 0)
            {
                if (_r.Next(2) == 0) Const(i64);
                else { _b.Add(0x20); _b.Add(i64 ? (byte)(_r.Next(2) == 0 ? 2 + _r.Next(2) : 6 + _r.Next(2)) : (byte)(_r.Next(2) == 0 ? _r.Next(2) : 4 + _r.Next(2))); }
                return;
            }
            _depth++;
            int k = _r.Next(_helper ? 10 : 11);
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

using System.Reflection;
using Wasm2Cs.CodeGen;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasm;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary><see cref="TranslateOptions.CsOverrides"/>: C# bodies that replace exported functions.</summary>
public sealed class CsOverridesTests
{
    // (memory (export "mem") 1)
    // (func $sum (export "sum") (param $p i32) (param $n i32) (result i32) (local $s i32)
    //   (block $done (loop $l (br_if $done (i32.eqz (local.get $n)))
    //     (local.set $s (i32.add (local.get $s) (i32.load8_u (local.get $p))))
    //     (local.set $p (i32.add (local.get $p) (i32.const 1)))
    //     (local.set $n (i32.sub (local.get $n) (i32.const 1))) (br $l)))
    //   (local.get $s))
    // (func (export "twice") (param $p i32) (param $n i32) (result i32)
    //   (i32.add (call $sum (local.get $p) (local.get $n)) (call $sum (local.get $p) (local.get $n))))
    // (wat2wasm 1.0.37)
    private static readonly byte[] s_module =
    [
        0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00, 0x01, 0x07, 0x01, 0x60, 0x02, 0x7f, 0x7f, 0x01,
        0x7f, 0x03, 0x03, 0x02, 0x00, 0x00, 0x05, 0x03, 0x01, 0x00, 0x01, 0x07, 0x15, 0x03, 0x03, 0x6d,
        0x65, 0x6d, 0x02, 0x00, 0x03, 0x73, 0x75, 0x6d, 0x00, 0x00, 0x05, 0x74, 0x77, 0x69, 0x63, 0x65,
        0x00, 0x01, 0x0a, 0x3d, 0x02, 0x2b, 0x01, 0x01, 0x7f, 0x02, 0x40, 0x03, 0x40, 0x20, 0x01, 0x45,
        0x0d, 0x01, 0x20, 0x02, 0x20, 0x00, 0x2d, 0x00, 0x00, 0x6a, 0x21, 0x02, 0x20, 0x00, 0x41, 0x01,
        0x6a, 0x21, 0x00, 0x20, 0x01, 0x41, 0x01, 0x6b, 0x21, 0x01, 0x0c, 0x00, 0x0b, 0x0b, 0x20, 0x02,
        0x0b, 0x0f, 0x00, 0x20, 0x00, 0x20, 0x01, 0x10, 0x00, 0x20, 0x00, 0x20, 0x01, 0x10, 0x00, 0x6a,
        0x0b,
    ];

    /// <summary>
    /// The module with a name section that names function 0 <c>sum</c> and function 1 <c>twice</c>
    /// (custom section "name", function names subsection).
    /// </summary>
    private static readonly byte[] s_named =
    [
        .. s_module,
        0x00, 0x14, 0x04, 0x6e, 0x61, 0x6d, 0x65, 0x01, 0x0d, 0x02,
        0x00, 0x03, 0x73, 0x75, 0x6d, 0x01, 0x05, 0x74, 0x77, 0x69, 0x63, 0x65,
    ];

    /// <summary>The sum of the bytes with portable vectors, checking the range first.</summary>
    private const string VectorSum = """
        uint n = (uint)l1;
        if ((ulong)(uint)l0 + n > size) goto ovr_oob;
        byte* p = mem + (uint)l0;
        var acc = Vector128<uint>.Zero;
        uint i = 0;
        for (; i + 16 <= n; i += 16)
        {
            var (lo, hi) = Vector128.Widen(Vector128.Load(p + i));
            var (a, b) = Vector128.Widen(lo);
            var (c, d) = Vector128.Widen(hi);
            acc += a + b + c + d;
        }
        uint s = Vector128.Sum(acc);
        for (; i < n; i++) s += p[i];
        return (int)s;
        """;

    private static CsOverrideManifest Manifest(params (string Feature, string Code)[] bodies) => new()
    {
        Functions =
        [
            new CsOverrideFunction
            {
                Export = "sum",
                Params = ["i32", "i32"],
                Result = "i32",
                Bodies = [.. bodies.Select(b => new CsOverrideBody { Feature = b.Feature, Code = b.Code })],
            },
        ],
    };

    private static (Type Type, object Inst) Build(CsOverrideManifest manifest, bool steps = false, byte[]? module = null)
    {
        var t = ModuleEmitter.Translate(Parser.Parse(module ?? s_module), new TranslateOptions { Namespace = "OV", ClassName = "M", CsOverrides = manifest, StepBudget = steps });
        var asm = Harness.CSharpCompiler.Compile("ovr_" + Guid.NewGuid().ToString("N")[..8], t.Sources.Select(s => (s.Key, s.Value)), optimize: true);
        var type = asm.GetType("OV.M", throwOnError: true)!;
        return (type, Activator.CreateInstance(type, Activator.CreateInstance(type.GetNestedType("Imports")!))!);
    }

    [Fact]
    public void EveryCallReachesTheOverride()
    {
        // A body that does not compute the sum shows which method ran, also for the calls inside the module.
        var (type, inst) = Build(Manifest(("any", "return -7;")));
        Assert.Equal(-7, Call(inst, "sum", 0, 4));
        Assert.Equal(-14, Call(inst, "twice", 0, 4));
        // The translated body stays, under its own name.
        var mem = Memory(inst);
        mem.Span[..4].Fill(3);
        Assert.Equal(12, (int)type.GetMethod("F0__Wasm", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [inst, 0, 4])!);
    }

    [Fact]
    public void FeatureBodyMatchesTheTranslatedBody()
    {
        var (type, inst) = Build(Manifest(("vector128", VectorSum)));
        var wasm = type.GetMethod("F0__Wasm", BindingFlags.NonPublic | BindingFlags.Static)!;
        var mem = Memory(inst);
        new Random(5).NextBytes(mem.Span[..4096]);
        foreach (int start in (int[])[0, 1, 7, 100])
        {
            for (int n = 0; n < 80; n++)
                Assert.Equal((int)wasm.Invoke(null, [inst, start, n])!, Call(inst, "sum", start, n));
        }
        Assert.Equal((int)wasm.Invoke(null, [inst, 3, 4000])!, Call(inst, "twice", 3, 4000) / 2);

        // An access past the end is the same trap as the translated body's.
        var ex = Assert.Throws<TargetInvocationException>(() => Call(inst, "sum", 65530, 10));
        Assert.Equal(WasmTrap.MemoryOutOfBounds, Assert.IsType<WasmTrap>(ex.InnerException).Message);
    }

    [Fact]
    public void EveryFeatureCompiles()
    {
        // The first feature this CPU has runs; without any, the translated body.
        var (_, inst) = Build(Manifest([.. ((string[])["avx512", "avx2", "sse42", "sse4", "dotprod", "crc32", "neon", "vector256", "vector128"]).Select(f => (f, "return l1 + 1;"))]));
        Assert.Equal(5, Call(inst, "sum", 0, 4));
    }

    [Fact]
    public void StepBudgetCountsOneStepPerCall()
    {
        var (type, inst) = Build(Manifest(("any", "return l1;")), steps: true);
        ulong before = (ulong)type.GetProperty("Steps")!.GetValue(inst)!;
        Assert.Equal(20, Call(inst, "twice", 0, 10));
        Assert.Equal(3UL, (ulong)type.GetProperty("Steps")!.GetValue(inst)! - before);
    }

    [Fact]
    public void FunctionIsNamedByTheNameSection()
    {
        // "function" names a function by the name section, for one that need not be exported.
        var manifest = new CsOverrideManifest
        {
            Functions = [new CsOverrideFunction { Function = "sum", Params = ["i32", "i32"], Result = "i32", Bodies = [new CsOverrideBody { Feature = "any", Code = "return -7;" }] }],
        };
        var (_, inst) = Build(manifest, module: s_named);
        Assert.Equal(-14, Call(inst, "twice", 0, 4));
        var module = Parser.Parse(s_named);
        Assert.Throws<WasmFormatException>(() => ModuleEmitter.Translate(module, new TranslateOptions
        {
            CsOverrides = new CsOverrideManifest { Functions = [new CsOverrideFunction { Function = "nope", Params = ["i32", "i32"], Result = "i32", Bodies = [new CsOverrideBody { Feature = "any", Code = "return 0;" }] }] },
        }));
        // Without a name section there is nothing to name it by.
        Assert.Throws<WasmFormatException>(() => ModuleEmitter.Translate(Parser.Parse(s_module), new TranslateOptions { CsOverrides = manifest }));
    }

    [Fact]
    public void ManifestNeedsExportOrFunction()
    {
        string dir = Directory.CreateTempSubdirectory("wasm2cs-ovr").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.cs"), "return 0;");
            File.WriteAllText(Path.Combine(dir, "both.json"), """
                {"version": 1, "functions": [{"export": "sum", "function": "sum", "params": ["i32", "i32"], "result": "i32",
                  "bodies": [{"feature": "any", "file": "a.cs"}]}]}
                """);
            File.WriteAllText(Path.Combine(dir, "none.json"), """
                {"version": 1, "functions": [{"params": ["i32", "i32"], "result": "i32", "bodies": [{"feature": "any", "file": "a.cs"}]}]}
                """);
            File.WriteAllText(Path.Combine(dir, "fn.json"), """
                {"version": 1, "functions": [{"function": "sum", "params": ["i32", "i32"], "result": "i32", "bodies": [{"feature": "any", "file": "a.cs"}]}]}
                """);
            Assert.Throws<WasmFormatException>(() => CsOverrideManifest.Load(Path.Combine(dir, "both.json")));
            Assert.Throws<WasmFormatException>(() => CsOverrideManifest.Load(Path.Combine(dir, "none.json")));
            var f = Assert.Single(CsOverrideManifest.Load(Path.Combine(dir, "fn.json")).Functions);
            Assert.Null(f.Export);
            Assert.Equal("sum", f.Function);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ManifestIsCheckedAgainstTheModule()
    {
        var module = Parser.Parse(s_module);
        void Refused(CsOverrideManifest m) =>
            Assert.Throws<WasmFormatException>(() => ModuleEmitter.Translate(module, new TranslateOptions { CsOverrides = m }));
        Refused(new CsOverrideManifest { Functions = [new CsOverrideFunction { Export = "nope", Params = ["i32", "i32"], Result = "i32", Bodies = [new CsOverrideBody { Feature = "any", Code = "return 0;" }] }] });
        Refused(new CsOverrideManifest { Functions = [new CsOverrideFunction { Export = "sum", Params = ["i32"], Result = "i32", Bodies = [new CsOverrideBody { Feature = "any", Code = "return 0;" }] }] });
        Refused(new CsOverrideManifest { Functions = [new CsOverrideFunction { Export = "sum", Params = ["i32", "i32"], Bodies = [new CsOverrideBody { Feature = "any", Code = "return 0;" }] }] });
        Refused(Manifest(("avx3", "return 0;")));
        Refused(Manifest(("any", "return 0;"), ("any", "return 1;")));
        Refused(Manifest());
        Refused(new CsOverrideManifest { Memory64 = true, Functions = Manifest(("any", "return 0;")).Functions });
        Refused(new CsOverrideManifest { Version = 2 });
        Assert.Throws<WasmFormatException>(() => ModuleEmitter.Translate(module, new TranslateOptions { CsOverrides = Manifest(("any", "return 0;")), TableCalls = ["sum"] }));
    }

    [Fact]
    public void ManifestLoadsBodiesNextToIt()
    {
        string dir = Directory.CreateTempSubdirectory("wasm2cs-ovr").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "sum.cs"), VectorSum);
            File.WriteAllText(Path.Combine(dir, "o.json"), """
                {"version": 1, "memory64": false, "functions": [
                  {"export": "sum", "params": ["i32", "i32"], "result": "i32",
                   "bodies": [{"feature": "vector128", "file": "sum.cs"}]}]}
                """);
            var m = CsOverrideManifest.Load(Path.Combine(dir, "o.json"));
            var f = Assert.Single(m.Functions);
            Assert.Equal("i32", f.Result);
            Assert.Equal(VectorSum, Assert.Single(f.Bodies).Code);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static LinearMemory Memory(object inst) =>
        (LinearMemory)inst.GetType().GetMembers(BindingFlags.Public | BindingFlags.Instance).OfType<PropertyInfo>()
            .First(m => m.GetCustomAttribute<WasmExportAttribute>()?.Name == "mem").GetValue(inst)!;

    private static int Call(object inst, string name, int p, int n) =>
        (int)inst.GetType().GetMembers(BindingFlags.Public | BindingFlags.Instance).OfType<MethodInfo>()
            .First(m => m.GetCustomAttribute<WasmExportAttribute>()?.Name == name).Invoke(inst, [p, n])!;
}

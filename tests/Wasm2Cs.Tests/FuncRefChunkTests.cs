using System.Reflection;
using Wasm2Cs.CodeGen;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasm;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>
/// Function references of a module with many functions in its table: the generated MakeRef is split
/// into methods of a bounded size (a single switch over thousands of functions is miscompiled by
/// NativeAOT on arm64), and every function still gets its reference.
/// </summary>
public sealed class FuncRefChunkTests
{
    private const int Count = 1300;

    [Fact]
    public void EveryFunctionOfALargeTableIsReachable()
    {
        var module = Parser.Parse(Module(Count));
        var t = ModuleEmitter.Translate(module, new TranslateOptions { Namespace = "FR", ClassName = "M" });
        string all = string.Concat(t.Sources.Values);
        Assert.Contains("private FuncRef MakeRef0(int index)", all);
        Assert.Contains("private FuncRef MakeRef2(int index)", all);

        var asm = Harness.CSharpCompiler.Compile("funcrefs_" + Guid.NewGuid().ToString("N")[..8], t.Sources.Select(s => (s.Key, s.Value)));
        var type = asm.GetType("FR.M", throwOnError: true)!;
        var inst = Activator.CreateInstance(type, Activator.CreateInstance(type.GetNestedType("Imports")!))!;
        var call = inst.GetType().GetMembers(BindingFlags.Public | BindingFlags.Instance).OfType<MethodInfo>()
            .First(m => m.GetCustomAttribute<WasmExportAttribute>()?.Name == "call");
        foreach (int i in new[] { 0, 1, 511, 512, 513, 1023, 1024, Count - 1 })
            Assert.Equal(i * 3, (int)call.Invoke(inst, [i])!);
    }

    // Functions 0..n-1 of type () -> i32 return 3*i; function n, "call" (i32) -> i32, is
    // call_indirect through table 0, whose element segment holds functions 0..n-1 in order.
    private static byte[] Module(int n)
    {
        var b = new List<byte> { 0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00 };
        void Section(byte id, List<byte> body) { b.Add(id); b.AddRange(U(body.Count)); b.AddRange(body); }

        Section(1, [0x02, 0x60, 0x00, 0x01, 0x7f, 0x60, 0x01, 0x7f, 0x01, 0x7f]);
        var funcs = new List<byte>(U(n + 1));
        for (int i = 0; i < n; i++) funcs.Add(0x00);
        funcs.Add(0x01);
        Section(3, funcs);
        Section(4, [0x01, 0x70, 0x00, .. U(n)]);
        Section(7, [0x01, 0x04, (byte)'c', (byte)'a', (byte)'l', (byte)'l', 0x00, .. U(n)]);
        var elem = new List<byte> { 0x01, 0x00, 0x41, 0x00, 0x0b };
        elem.AddRange(U(n));
        for (int i = 0; i < n; i++) elem.AddRange(U(i));
        Section(9, elem);
        var code = new List<byte>(U(n + 1));
        for (int i = 0; i < n; i++)
        {
            List<byte> body = [0x00, 0x41, .. S(i * 3), 0x0b];
            code.AddRange(U(body.Count));
            code.AddRange(body);
        }
        List<byte> callBody = [0x00, 0x20, 0x00, 0x11, 0x00, 0x00, 0x0b];
        code.AddRange(U(callBody.Count));
        code.AddRange(callBody);
        Section(10, code);
        return [.. b];
    }

    private static List<byte> U(int v)
    {
        var r = new List<byte>();
        uint x = (uint)v;
        do { byte c = (byte)(x & 0x7f); x >>= 7; r.Add(x != 0 ? (byte)(c | 0x80) : c); } while (x != 0);
        return r;
    }

    private static List<byte> S(int v)
    {
        var r = new List<byte>();
        while (true)
        {
            byte c = (byte)(v & 0x7f);
            v >>= 7;
            bool done = (v == 0 && (c & 0x40) == 0) || (v == -1 && (c & 0x40) != 0);
            r.Add(done ? c : (byte)(c | 0x80));
            if (done) return r;
        }
    }
}

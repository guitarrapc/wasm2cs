using System.Reflection;
using Wasm2Cs.CodeGen;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasm;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>
/// A <c>br_table</c> of more cases than one C# switch statement takes
/// (<see cref="FunctionEmitter.MaxSwitchCases"/>): a switch on the index's high bits over switches
/// of 256 cases. The C# compiler's time and memory for one switch grow with the square of its
/// cases; a Go function with 12,000 resume points did not compile.
/// </summary>
public sealed class LargeBranchTableTests
{
    private const int Cases = 3000;

    private static void Leb(List<byte> to, uint v)
    {
        do
        {
            byte b = (byte)(v & 0x7F);
            v >>= 7;
            to.Add(v != 0 ? (byte)(b | 0x80) : b);
        } while (v != 0);
    }

    /// <summary>The target of case <paramref name="i"/>: one of three blocks, or the default's (3) for every seventh.</summary>
    private static uint Depth(int i) => i % 7 == 6 ? 3u : (uint)(i % 3);

    /// <summary>
    /// <c>(func (export "f") (param i32) (result i32)</c>: four nested blocks and a
    /// <c>br_table</c> of <see cref="Cases"/> cases in the innermost; leaving block <c>k</c>
    /// returns <c>10 + k</c>, the default's (the outermost) 13.
    /// </summary>
    private static byte[] Module()
    {
        var body = new List<byte> { 0x00 }; // no locals
        for (int i = 0; i < 4; i++) { body.Add(0x02); body.Add(0x40); } // block
        body.Add(0x20); body.Add(0x00); // local.get 0
        body.Add(0x0E); // br_table
        Leb(body, Cases);
        for (int i = 0; i < Cases; i++) Leb(body, Depth(i));
        Leb(body, 3);
        for (int k = 0; k < 3; k++)
        {
            body.Add(0x0B); // end
            body.Add(0x41); body.Add((byte)(10 + k)); // i32.const
            body.Add(0x0F); // return
        }
        body.Add(0x0B);
        body.Add(0x41); body.Add(13);
        body.Add(0x0B); // end of the function

        var m = new List<byte> { 0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00 };
        m.AddRange([0x01, 0x06, 0x01, 0x60, 0x01, 0x7F, 0x01, 0x7F]); // type: (i32) -> i32
        m.AddRange([0x03, 0x02, 0x01, 0x00]); // function 0 of type 0
        m.AddRange([0x07, 0x05, 0x01, 0x01, (byte)'f', 0x00, 0x00]); // export "f"
        var code = new List<byte> { 0x01 };
        Leb(code, (uint)body.Count);
        code.AddRange(body);
        m.Add(0x0A);
        Leb(m, (uint)code.Count);
        m.AddRange(code);
        return [.. m];
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EveryCaseTakesItsTarget(bool optimize)
    {
        var options = new TranslateOptions { Namespace = "Bt", ClassName = "M", Optimize = optimize };
        var t = ModuleEmitter.Translate(Parser.Parse(Module()), options);
        string source = string.Concat(t.Sources.Values);
        Assert.Contains(" >> 8)", source);
        var asm = Harness.CSharpCompiler.Compile("bt_" + Guid.NewGuid().ToString("N")[..8], t.Sources.Select(s => (s.Key, s.Value)));
        var type = asm.GetType("Bt.M", throwOnError: true)!;
        var inst = Activator.CreateInstance(type, Activator.CreateInstance(type.GetNestedType("Imports")!))!;
        var f = type.GetMembers(BindingFlags.Public | BindingFlags.Instance).OfType<MethodInfo>()
            .First(x => x.GetCustomAttribute<WasmExportAttribute>()?.Name == "f");
        int Call(int i) => (int)f.Invoke(inst, [i])!;
        for (int i = 0; i < Cases; i++) Assert.Equal(10 + (int)Depth(i), Call(i));
        foreach (int i in (int[])[Cases, Cases + 1, 4096, 1 << 20, int.MaxValue, -1, int.MinValue]) Assert.Equal(13, Call(i));
    }
}

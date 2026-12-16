using System.Reflection;
using Wasm2Cs.CodeGen;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasm;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary><see cref="TranslateOptions.DataMode"/>: where the data segments go, and passive segments shared between instances.</summary>
public sealed class DataModeTests
{
    // (memory 1) (data (i32.const 0) "abc") (data "xyz")
    // (func (export "init") (param i32) (memory.init 1 (local.get 0) (i32.const 0) (i32.const 3)))
    // (func (export "drop") (data.drop 1))
    // (func (export "load") (param i32) (result i32) (i32.load8_u (local.get 0)))
    private static readonly byte[] s_module =
    [
        0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00, 0x01, 0x0d, 0x03, 0x60, 0x01, 0x7f, 0x00, 0x60,
        0x00, 0x00, 0x60, 0x01, 0x7f, 0x01, 0x7f, 0x03, 0x04, 0x03, 0x00, 0x01, 0x02, 0x05, 0x03, 0x01,
        0x00, 0x01, 0x07, 0x16, 0x03, 0x04, 0x69, 0x6e, 0x69, 0x74, 0x00, 0x00, 0x04, 0x64, 0x72, 0x6f,
        0x70, 0x00, 0x01, 0x04, 0x6c, 0x6f, 0x61, 0x64, 0x00, 0x02, 0x0c, 0x01, 0x02, 0x0a, 0x1c, 0x03,
        0x0c, 0x00, 0x20, 0x00, 0x41, 0x00, 0x41, 0x03, 0xfc, 0x08, 0x01, 0x00, 0x0b, 0x05, 0x00, 0xfc,
        0x09, 0x01, 0x0b, 0x07, 0x00, 0x20, 0x00, 0x2d, 0x00, 0x00, 0x0b, 0x0b, 0x0e, 0x02, 0x00, 0x41,
        0x00, 0x0b, 0x03, 0x61, 0x62, 0x63, 0x01, 0x03, 0x78, 0x79, 0x7a,
    ];

    [Theory]
    [InlineData(DataMode.Inline, null)]
    [InlineData(DataMode.Resource, "M.data.bin")]
    [InlineData(DataMode.CompressedResource, "M.data.deflate")]
    public void SegmentsInitAndDrop(DataMode mode, string? resource)
    {
        var t = ModuleEmitter.Translate(Parser.Parse(s_module), new TranslateOptions { Namespace = "D", ClassName = "M", DataMode = mode });
        Assert.Equal(resource == null ? [] : [resource], t.Binaries.Keys);
        var asm = Harness.CSharpCompiler.Compile("data_" + Guid.NewGuid().ToString("N")[..8], t.Sources.Select(s => (s.Key, s.Value)),
            t.Binaries.Select(b => (b.Key, b.Value)));
        var type = asm.GetType("D.M", throwOnError: true)!;
        object New() => Activator.CreateInstance(type, Activator.CreateInstance(type.GetNestedType("Imports")!))!;
        var a = New();
        var b = New();
        Assert.Equal((int)'a', Invoke(a, "load", 0));
        Invoke(a, "init", 10);
        Assert.Equal((int)'x', Invoke(a, "load", 10));
        Assert.Equal((int)'z', Invoke(a, "load", 12));
        // Dropped in a only: b's segment (a slice of the same bytes) stays.
        Invoke(a, "drop");
        Assert.Equal(WasmTrap.MemoryOutOfBounds, Assert.Throws<WasmTrap>(() => Invoke(a, "init", 20)).Message);
        Invoke(b, "init", 30);
        Assert.Equal((int)'y', Invoke(b, "load", 31));
        Assert.Equal(0, Invoke(a, "load", 31));
    }

    private static object? Invoke(object inst, string name, params object[] args)
    {
        var m = inst.GetType().GetMembers(BindingFlags.Public | BindingFlags.Instance).OfType<MethodInfo>()
            .First(m => m.GetCustomAttribute<WasmExportAttribute>()?.Name == name);
        try { return m.Invoke(inst, args); }
        catch (TargetInvocationException e) { throw e.InnerException!; }
    }
}

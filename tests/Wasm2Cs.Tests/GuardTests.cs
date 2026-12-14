using System.Reflection;
using Wasm2Cs.CodeGen;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasm;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>Guarded memories (the default): accesses carry no check, and faults are traps.</summary>
public sealed class GuardTests
{
    // (memory 1 1)
    // (func (export "far") (param i32) (result i64) (i64.load offset=0xfffffff8 (local.get 0)))
    // (func (export "near") (param i32) (result i32) (i32.load (local.get 0)))
    private static readonly byte[] s_module =
    [
        0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00, 0x01, 0x0b, 0x02, 0x60, 0x01, 0x7f, 0x01, 0x7e,
        0x60, 0x01, 0x7f, 0x01, 0x7f, 0x03, 0x03, 0x02, 0x00, 0x01, 0x05, 0x04, 0x01, 0x01, 0x01, 0x01,
        0x07, 0x0e, 0x02, 0x03, 0x66, 0x61, 0x72, 0x00, 0x00, 0x04, 0x6e, 0x65, 0x61, 0x72, 0x00, 0x01,
        0x0a, 0x15, 0x02, 0x0b, 0x00, 0x20, 0x00, 0x29, 0x03, 0xf8, 0xff, 0xff, 0xff, 0x0f, 0x0b, 0x07,
        0x00, 0x20, 0x00, 0x28, 0x02, 0x00, 0x0b,
    ];

    [Fact]
    public void GuardedByDefault()
    {
        var t = ModuleEmitter.Translate(Parser.Parse(s_module), new TranslateOptions { Namespace = "G", ClassName = "M" });
        Assert.Contains("guarded: true", t.Sources["M.cs"]);
        Assert.DoesNotContain("W.Ea(", string.Concat(t.Sources.Values));
    }

    [Fact]
    public void FarthestAccessOfASmallMemoryStaysInTheReservation()
    {
        if (!GuardTraps.Available) return;
        var inst = New();
        Assert.Equal(0, Call<int>(inst, "near", 65532));
        // Address and offset both near 4 GiB, against a memory of one page: the access lands in
        // the guard, not past the reservation.
        Assert.Equal(WasmTrap.MemoryOutOfBounds, Assert.Throws<WasmTrap>(() => Call<long>(inst, "far", -1)).Message);
        Assert.Equal(WasmTrap.MemoryOutOfBounds, Assert.Throws<WasmTrap>(() => Call<int>(inst, "near", 65533)).Message);
        Assert.Equal(0, Call<int>(inst, "near", 0));
    }

    private static object New()
    {
        var t = ModuleEmitter.Translate(Parser.Parse(s_module), new TranslateOptions { Namespace = "G", ClassName = "M" });
        var asm = Harness.CSharpCompiler.Compile("guard_" + Guid.NewGuid().ToString("N")[..8], t.Sources.Select(s => (s.Key, s.Value)));
        var type = asm.GetType("G.M", throwOnError: true)!;
        return Activator.CreateInstance(type, Activator.CreateInstance(type.GetNestedType("Imports")!))!;
    }

    private static T Call<T>(object inst, string name, int arg)
    {
        var m = inst.GetType().GetMembers(BindingFlags.Public | BindingFlags.Instance).OfType<MethodInfo>()
            .First(m => m.GetCustomAttribute<WasmExportAttribute>()?.Name == name);
        try { return (T)m.Invoke(inst, [arg])!; }
        catch (TargetInvocationException e) { throw e.InnerException!; }
    }
}

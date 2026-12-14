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
    public void GuardTrapsAreAvailableWhereCiExpectsThem()
    {
        // CI sets this on 64-bit Linux and macOS, where the helper must load and install.
        if (Environment.GetEnvironmentVariable("WASM2CS_EXPECT_GUARD_TRAPS") == "1")
            Assert.True(GuardTraps.Available);
    }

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

    [Fact]
    public void FaultsTrapOnAThreadOtherThanTheOneThatMadeTheMemory()
    {
        // Under the JIT on macOS the helper readies each thread as it enters an export.
        if (!GuardTraps.Available) return;
        var inst = New();
        string? result = null;
        var t = new Thread(() =>
        {
            try { Call<int>(inst, "near", 65533); result = "none"; }
            catch (WasmTrap e) { result = e.Message; }
            catch (Exception e) { result = e.GetType().Name; }
        });
        t.Start();
        t.Join();
        Assert.Equal(WasmTrap.MemoryOutOfBounds, result);
        Assert.Equal(0, Call<int>(inst, "near", 0));
    }

    // (memory i64 1 2)
    // (func (export "load") (param i64) (result i32) (i32.load (local.get 0)))
    // (func (export "far") (param i64) (result i64) (i64.load offset=0xfffffffffffffff0 (local.get 0)))
    // (func (export "mid") (param i64) (result i32) (i32.load offset=0x100000000 (local.get 0)))
    // (func (export "grow") (result i64) (memory.grow (i64.const 1)))
    private static readonly byte[] s_module64 =
    [
        0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00, 0x01, 0x0f, 0x03, 0x60, 0x01, 0x7e, 0x01, 0x7f,
        0x60, 0x01, 0x7e, 0x01, 0x7e, 0x60, 0x00, 0x01, 0x7e, 0x03, 0x05, 0x04, 0x00, 0x01, 0x00, 0x02,
        0x05, 0x04, 0x01, 0x05, 0x01, 0x02, 0x07, 0x1b, 0x04, 0x04, 0x6c, 0x6f, 0x61, 0x64, 0x00, 0x00,
        0x03, 0x66, 0x61, 0x72, 0x00, 0x01, 0x03, 0x6d, 0x69, 0x64, 0x00, 0x02, 0x04, 0x67, 0x72, 0x6f,
        0x77, 0x00, 0x03, 0x0a, 0x2d, 0x04, 0x07, 0x00, 0x20, 0x00, 0x28, 0x02, 0x00, 0x0b, 0x10, 0x00,
        0x20, 0x00, 0x29, 0x03, 0xf0, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0x01, 0x0b, 0x0b,
        0x00, 0x20, 0x00, 0x28, 0x02, 0x80, 0x80, 0x80, 0x80, 0x10, 0x0b, 0x06, 0x00, 0x42, 0x01, 0x40,
        0x00, 0x0b,
    ];

    [Fact]
    public void Memory64IsGuardedByDefault()
    {
        var t = ModuleEmitter.Translate(Parser.Parse(s_module64), new TranslateOptions { Namespace = "G", ClassName = "M" });
        string all = string.Concat(t.Sources.Values);
        Assert.Contains("guarded: true", all);
        Assert.Contains("W.Ea64G(", all);
        Assert.DoesNotContain("W.Ea64(", all);
    }

    [Fact]
    public void Memory64AccessesTrapPastTheSizeTheLimitAndTheGuard()
    {
        if (!GuardTraps.Available) return;
        var inst = New(s_module64);
        Assert.Equal(0, Call<int>(inst, "load", 65532L));
        // Past the committed size, inside the reservation: the fault is the trap.
        Assert.Equal(WasmTrap.MemoryOutOfBounds, Assert.Throws<WasmTrap>(() => Call<int>(inst, "load", 65533L)).Message);
        Assert.Equal(1L, Call<long>(inst, "grow"));
        Assert.Equal(0, Call<int>(inst, "load", 131068L));
        // Straddles the limit: lands in the guard.
        Assert.Equal(WasmTrap.MemoryOutOfBounds, Assert.Throws<WasmTrap>(() => Call<int>(inst, "load", 131069L)).Message);
        // At or past the limit: the one compare.
        Assert.Equal(WasmTrap.MemoryOutOfBounds, Assert.Throws<WasmTrap>(() => Call<int>(inst, "load", -1L)).Message);
        Assert.Equal(WasmTrap.MemoryOutOfBounds, Assert.Throws<WasmTrap>(() => Call<int>(inst, "load", 1L << 40)).Message);
        // An offset of 4 GiB: covered by the guard.
        Assert.Equal(WasmTrap.MemoryOutOfBounds, Assert.Throws<WasmTrap>(() => Call<int>(inst, "mid", 0L)).Message);
        // An offset the guard cannot cover, and one that wraps: the exact check.
        Assert.Equal(WasmTrap.MemoryOutOfBounds, Assert.Throws<WasmTrap>(() => Call<long>(inst, "far", 0L)).Message);
        Assert.Equal(WasmTrap.MemoryOutOfBounds, Assert.Throws<WasmTrap>(() => Call<long>(inst, "far", 0x20L)).Message);
        Assert.Equal(0, Call<int>(inst, "load", 0L));
    }

    private static object New() => New(s_module);

    private static object New(byte[] module)
    {
        var t = ModuleEmitter.Translate(Parser.Parse(module), new TranslateOptions { Namespace = "G", ClassName = "M" });
        var asm = Harness.CSharpCompiler.Compile("guard_" + Guid.NewGuid().ToString("N")[..8], t.Sources.Select(s => (s.Key, s.Value)));
        var type = asm.GetType("G.M", throwOnError: true)!;
        return Activator.CreateInstance(type, Activator.CreateInstance(type.GetNestedType("Imports")!))!;
    }

    private static T Call<T>(object inst, string name, params object[] args)
    {
        var m = inst.GetType().GetMembers(BindingFlags.Public | BindingFlags.Instance).OfType<MethodInfo>()
            .First(m => m.GetCustomAttribute<WasmExportAttribute>()?.Name == name);
        try { return (T)m.Invoke(inst, args)!; }
        catch (TargetInvocationException e) { throw e.InnerException!; }
    }
}

using System.Reflection;
using Wasm2Cs.CodeGen;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasm;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary><see cref="TranslateOptions.StepBudget"/>: steps counted, limited and interrupted.</summary>
public sealed class StepBudgetTests
{
    // (func $leaf (result i32) i32.const 1)
    // (func (export "spin") (param i32) (result i32): n passes through a loop, each calling $leaf;
    //   steps: 1 (entry) + n + 1 (loop header) + n ($leaf) = 2n + 2
    // (func (export "forever") (loop $l (br $l)))
    private static readonly byte[] s_module =
    [
        0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00, 0x01, 0x0d, 0x03, 0x60, 0x00, 0x01, 0x7f, 0x60,
        0x01, 0x7f, 0x01, 0x7f, 0x60, 0x00, 0x00, 0x03, 0x04, 0x03, 0x00, 0x01, 0x02, 0x07, 0x12, 0x02,
        0x04, 0x73, 0x70, 0x69, 0x6e, 0x00, 0x01, 0x07, 0x66, 0x6f, 0x72, 0x65, 0x76, 0x65, 0x72, 0x00,
        0x02, 0x0a, 0x30, 0x03, 0x04, 0x00, 0x41, 0x01, 0x0b, 0x21, 0x01, 0x01, 0x7f, 0x02, 0x40, 0x03,
        0x40, 0x20, 0x00, 0x45, 0x0d, 0x01, 0x20, 0x01, 0x10, 0x00, 0x6a, 0x21, 0x01, 0x20, 0x00, 0x41,
        0x01, 0x6b, 0x21, 0x00, 0x0c, 0x00, 0x0b, 0x0b, 0x20, 0x01, 0x0b, 0x07, 0x00, 0x03, 0x40, 0x0c,
        0x00, 0x0b, 0x0b,
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StepsAreCountedExactly(bool outline)
    {
        var m = New(outline);
        Assert.Equal(0UL, Steps(m));
        Assert.Equal(10, Spin(m, 10));
        Assert.Equal(22UL, Steps(m));
        Spin(m, 100_000); // across slices
        Assert.Equal(22UL + 200_002UL, Steps(m));
    }

    [Fact]
    public void LimitStopsAtTheExactStep()
    {
        var m = New(false);
        SetStepLimit(m, 100UL);
        Assert.Equal(10, Spin(m, 10));
        Assert.Equal(WasmTrap.StepLimit, Assert.Throws<WasmTrap>(() => Spin(m, 100)).Message);
        Assert.Equal(100UL, Steps(m));
        Assert.Equal(WasmTrap.StepLimit, Assert.Throws<WasmTrap>(() => Spin(m, 1)).Message);
        Assert.Equal(100UL, Steps(m));
        SetStepLimit(m, 0UL);
        Assert.Equal(1, Spin(m, 1));
        Assert.Equal(104UL, Steps(m));
    }

    [Fact]
    public void LimitStopsAnEndlessLoopAcrossSlices()
    {
        var m = New(false);
        SetStepLimit(m, 1_000_000UL);
        Assert.Equal(WasmTrap.StepLimit, Assert.Throws<WasmTrap>(() => Forever(m)).Message);
        Assert.Equal(1_000_000UL, Steps(m));
    }

    [Fact]
    public void InterruptStopsAnEndlessLoopFromAnotherThread()
    {
        var m = New(false);
        var run = Task.Run(() => Assert.Throws<WasmTrap>(() => Forever(m)).Message);
        Thread.Sleep(50);
        m.GetType().GetMethod("Interrupt")!.Invoke(m, null);
        Assert.True(run.Wait(TimeSpan.FromSeconds(10)), "the interrupt was not noticed");
        Assert.Equal(WasmTrap.Interrupted, run.Result);
        // Consumed by the stop: the code runs on.
        Assert.Equal(3, Spin(m, 3));
    }

    [Fact]
    public void WithoutTheOptionNothingIsCounted()
    {
        var t = ModuleEmitter.Translate(Parser.Parse(s_module), new TranslateOptions { Namespace = "S", ClassName = "M" });
        Assert.DoesNotContain("__steps", string.Concat(t.Sources.Values));
    }

    private static object New(bool outline)
    {
        var t = ModuleEmitter.Translate(Parser.Parse(s_module), new TranslateOptions { Namespace = "S", ClassName = "M", StepBudget = true, OutlineThreshold = outline ? 1 : 0 });
        var asm = Harness.CSharpCompiler.Compile("steps_" + Guid.NewGuid().ToString("N")[..8], t.Sources.Select(s => (s.Key, s.Value)));
        var type = asm.GetType("S.M", throwOnError: true)!;
        return Activator.CreateInstance(type, Activator.CreateInstance(type.GetNestedType("Imports")!))!;
    }

    private static ulong Steps(object m) => (ulong)m.GetType().GetProperty("Steps")!.GetValue(m)!;

    private static void SetStepLimit(object m, ulong n) => m.GetType().GetMethod("SetStepLimit")!.Invoke(m, [n]);

    private static int Spin(object inst, int n) => (int)Invoke(inst, "spin", n)!;

    private static void Forever(object inst) => Invoke(inst, "forever");

    private static object? Invoke(object inst, string name, params object[] args)
    {
        var m = inst.GetType().GetMembers(BindingFlags.Public | BindingFlags.Instance).OfType<MethodInfo>()
            .First(m => m.GetCustomAttribute<WasmExportAttribute>()?.Name == name);
        try { return m.Invoke(inst, args); }
        catch (TargetInvocationException e) { throw e.InnerException!; }
    }
}

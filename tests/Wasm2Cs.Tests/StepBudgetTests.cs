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
    public void SliceEndIsCalledAtEachSlice()
    {
        var m = New(false);
        var steps = (StepBudget)m.GetType().GetProperty("StepBudget")!.GetValue(m)!;
        int calls = 0;
        steps.SliceEnd = () => calls++;
        Spin(m, 3 * (int)StepBudget.SliceSize); // 6 slices of steps and some
        Assert.InRange(calls, 6, 7);
        steps.SliceEnd = () => steps.Interrupt();
        Assert.Equal(WasmTrap.Interrupted, Assert.Throws<WasmTrap>(() => Forever(m)).Message);
    }

    [Fact]
    public void WithoutTheOptionNothingIsCounted()
    {
        var t = ModuleEmitter.Translate(Parser.Parse(s_module), new TranslateOptions { Namespace = "S", ClassName = "M" });
        Assert.DoesNotContain("__steps", string.Concat(t.Sources.Values));
    }

    // (func (export "nest") (param $n i32) (param $m i32) (result i32): a loop of $n passes, each
    //   running an inner loop of $m passes; returns n*m. Steps: 1 (entry) + n + 1 (outer header)
    //   + n * (m + 1) (inner header), or without the inner loop's: n + 2.
    private static readonly byte[] s_nested =
    [
        0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00, 0x01, 0x07, 0x01, 0x60, 0x02, 0x7f, 0x7f, 0x01,
        0x7f, 0x03, 0x02, 0x01, 0x00, 0x07, 0x08, 0x01, 0x04, 0x6e, 0x65, 0x73, 0x74, 0x00, 0x00, 0x0a,
        0x3b, 0x01, 0x39, 0x01, 0x02, 0x7f, 0x02, 0x40, 0x03, 0x40, 0x20, 0x00, 0x45, 0x0d, 0x01, 0x20,
        0x01, 0x21, 0x03, 0x02, 0x40, 0x03, 0x40, 0x20, 0x03, 0x45, 0x0d, 0x01, 0x20, 0x02, 0x41, 0x01,
        0x6a, 0x21, 0x02, 0x20, 0x03, 0x41, 0x01, 0x6b, 0x21, 0x03, 0x0c, 0x00, 0x0b, 0x0b, 0x20, 0x00,
        0x41, 0x01, 0x6b, 0x21, 0x00, 0x0c, 0x00, 0x0b, 0x0b, 0x20, 0x02, 0x0b,
    ];

    [Theory]
    [InlineData(false, false, 1UL + 4 + 1 + 4 * (5 + 1))]
    [InlineData(true, false, 4UL + 2)]
    [InlineData(true, true, 4UL + 2)]
    public void OuterLoopStepsLeaveOutNestedLoops(bool outerOnly, bool outline, ulong steps)
    {
        var m = New(outline, s_nested, outerOnly ? ["nest"] : []);
        Assert.Equal(20, (int)Invoke(m, "nest", 4, 5)!);
        Assert.Equal(steps, Steps(m));
    }

    [Fact]
    public void OuterLoopStepsNeedAKnownFunction()
    {
        var e = Assert.Throws<WasmFormatException>(() => ModuleEmitter.Translate(Parser.Parse(s_nested),
            new TranslateOptions { Namespace = "S", ClassName = "M", StepBudget = true, OuterLoopSteps = ["nope"] }));
        Assert.Contains("nope", e.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptChecksStopAnEndlessLoop(bool outline)
    {
        var (m, source) = NewChecked(outline);
        Assert.Contains("InterruptPending", source);
        Assert.DoesNotContain("__stepsLeft", source);
        Assert.Null(m.GetType().GetProperty("Steps"));
        Assert.Null(m.GetType().GetMethod("SetStepLimit"));
        Assert.Equal(10, Spin(m, 10));
        var run = Task.Run(() => Assert.Throws<WasmTrap>(() => Forever(m)).Message);
        Thread.Sleep(50);
        m.GetType().GetMethod("Interrupt")!.Invoke(m, null);
        Assert.True(run.Wait(TimeSpan.FromSeconds(10)), "the interrupt was not noticed");
        Assert.Equal(WasmTrap.Interrupted, run.Result);
        // Consumed by the stop: the code runs on.
        Assert.Equal(3, Spin(m, 3));
    }

    [Fact]
    public void InterruptChecksStopAtTheNextLoopHeader()
    {
        var (m, _) = NewChecked(false);
        m.GetType().GetMethod("Interrupt")!.Invoke(m, null);
        Assert.Equal(WasmTrap.Interrupted, Assert.Throws<WasmTrap>(() => Spin(m, 5)).Message);
        Assert.Equal(5, Spin(m, 5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptChecksKeepOuterLoopsOnly(bool outerOnly)
    {
        var (m, source) = NewChecked(false, s_nested, outerOnly ? ["nest"] : []);
        Assert.Equal(20, (int)Invoke(m, "nest", 4, 5)!);
        // The outer loop's check, and the inner loop's unless left out.
        Assert.Equal(outerOnly ? 1 : 2, source.Split("InterruptPending)").Length - 1);
    }

    [Fact]
    public void InterruptChecksAndAStepBudgetDoNotMix()
    {
        Assert.Throws<ArgumentException>(() => ModuleEmitter.Translate(Parser.Parse(s_module),
            new TranslateOptions { Namespace = "S", ClassName = "M", StepBudget = true, InterruptChecks = true }));
    }

    private static (object Instance, string Source) NewChecked(bool outline, byte[]? module = null, string[]? outerLoopSteps = null)
    {
        var t = ModuleEmitter.Translate(Parser.Parse(module ?? s_module), new TranslateOptions
        {
            Namespace = "S", ClassName = "M", InterruptChecks = true, OutlineThreshold = outline ? 1 : 0, OuterLoopSteps = outerLoopSteps ?? [],
        });
        var asm = Harness.CSharpCompiler.Compile("intr_" + Guid.NewGuid().ToString("N")[..8], t.Sources.Select(s => (s.Key, s.Value)));
        var type = asm.GetType("S.M", throwOnError: true)!;
        return (Activator.CreateInstance(type, Activator.CreateInstance(type.GetNestedType("Imports")!))!, string.Concat(t.Sources.Values));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LoopStepsOnlyCountLoopPasses(bool outline)
    {
        var m = New(outline, loopsOnly: true);
        // spin(n): n + 1 passes through its loop header; the entries of spin and $leaf take none.
        Assert.Equal(10, Spin(m, 10));
        Assert.Equal(11UL, Steps(m));
        Spin(m, 100_000); // across slices
        Assert.Equal(11UL + 100_001UL, Steps(m));
        SetStepLimit(m, 50);
        Assert.Equal(WasmTrap.StepLimit, Assert.Throws<WasmTrap>(() => Spin(m, 100)).Message);
        Assert.Equal(11UL + 100_001UL + 50UL, Steps(m));
        SetStepLimit(m, 1_000);
        Assert.Equal(WasmTrap.StepLimit, Assert.Throws<WasmTrap>(() => Forever(m)).Message);
        Assert.Equal(11UL + 100_001UL + 1_050UL, Steps(m));
    }

    [Fact]
    public void LoopStepsOnlyNoticeAnInterrupt()
    {
        var m = New(false, loopsOnly: true);
        var run = Task.Run(() => Assert.Throws<WasmTrap>(() => Forever(m)).Message);
        Thread.Sleep(50);
        m.GetType().GetMethod("Interrupt")!.Invoke(m, null);
        Assert.True(run.Wait(TimeSpan.FromSeconds(10)), "the interrupt was not noticed");
        Assert.Equal(WasmTrap.Interrupted, run.Result);
    }

    [Theory]
    // Outer loop: n + 1 passes; inner: n * (m + 1). With the function in OuterLoopSteps it keeps a local count.
    [InlineData(false, false, 4UL + 1 + 4 * (5 + 1))]
    [InlineData(true, false, 4UL + 1)]
    [InlineData(true, true, 4UL + 1)]
    public void LoopStepsOnlyWithOuterLoopSteps(bool outerOnly, bool outline, ulong steps)
    {
        var m = New(outline, s_nested, outerOnly ? ["nest"] : [], loopsOnly: true);
        Assert.Equal(20, (int)Invoke(m, "nest", 4, 5)!);
        Assert.Equal(steps, Steps(m));
    }

    private static object New(bool outline, byte[]? module = null, string[]? outerLoopSteps = null, bool loopsOnly = false)
    {
        var t = ModuleEmitter.Translate(Parser.Parse(module ?? s_module), new TranslateOptions
        {
            Namespace = "S", ClassName = "M", StepBudget = true, StepsAtLoopsOnly = loopsOnly, OutlineThreshold = outline ? 1 : 0, OuterLoopSteps = outerLoopSteps ?? [],
        });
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

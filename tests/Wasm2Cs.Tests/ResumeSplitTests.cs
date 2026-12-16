using System.Reflection;
using Wasm2Cs.CodeGen;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasm;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>
/// <see cref="TranslateOptions.SplitResumeEntries"/>: a function that starts with a dispatch loop
/// on its first parameter gets a method for the entries from the top and a copy with every entry;
/// every entry, in the middle of the loop too, gives what the plain translation gives.
/// </summary>
public sealed class ResumeSplitTests
{
    // tests/Wasm2Cs.Tests/ResumeSplitTests.wat (wat2wasm 1.0.34)
    private static readonly byte[] s_module =
    [
        0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00, 0x01, 0x07, 0x01, 0x60, 0x02, 0x7f, 0x7f, 0x01,
        0x7f, 0x03, 0x02, 0x01, 0x00, 0x07, 0x05, 0x01, 0x01, 0x66, 0x00, 0x00, 0x0a, 0x52, 0x01, 0x50,
        0x01, 0x01, 0x7f, 0x03, 0x40, 0x02, 0x40, 0x02, 0x40, 0x02, 0x40, 0x02, 0x40, 0x20, 0x00, 0x0e,
        0x03, 0x00, 0x01, 0x02, 0x03, 0x0b, 0x41, 0x01, 0x21, 0x02, 0x41, 0x01, 0x21, 0x00, 0x0c, 0x03,
        0x0b, 0x20, 0x01, 0x45, 0x04, 0x40, 0x41, 0x03, 0x21, 0x00, 0x0c, 0x03, 0x0b, 0x41, 0x02, 0x21,
        0x00, 0x0c, 0x02, 0x0b, 0x20, 0x02, 0x41, 0x03, 0x6c, 0x20, 0x01, 0x6a, 0x21, 0x02, 0x20, 0x01,
        0x41, 0x01, 0x6b, 0x21, 0x01, 0x41, 0x01, 0x21, 0x00, 0x0c, 0x01, 0x0b, 0x0b, 0x20, 0x02, 0x0b,
    ];

    [Fact]
    public void EveryEntryGivesThePlainResult()
    {
        var (plain, _) = New(optimize: false, split: false);
        var (one, _) = New(optimize: true, split: false);
        var (split, _) = New(optimize: true, split: true);
        for (int pc = -1; pc < 6; pc++)
            for (int n = 0; n < 5; n++)
            {
                object want = Invoke(plain, pc, n);
                Assert.Equal(want, Invoke(one, pc, n));
                Assert.Equal(want, Invoke(split, pc, n));
            }
    }

    [Fact]
    public void OnlyTheEntryFromTheTopStaysInTheFirstMethod()
    {
        var (_, src) = New(optimize: true, split: true);
        Assert.Contains("if (!(l0 == 0)) return F0" + FunctionEmitter.ResumeSuffix + "(m, l0, l1);", src);
        var (_, one) = New(optimize: true, split: false);
        Assert.DoesNotContain(FunctionEmitter.ResumeSuffix, one);
    }

    private static (object Instance, string Source) New(bool optimize, bool split)
    {
        var t = ModuleEmitter.Translate(Parser.Parse(s_module), new TranslateOptions { Namespace = "S", ClassName = "M", Optimize = optimize, SplitResumeEntries = split });
        var asm = Harness.CSharpCompiler.Compile("rsplit_" + Guid.NewGuid().ToString("N")[..8], t.Sources.Select(s => (s.Key, s.Value)));
        var type = asm.GetType("S.M", throwOnError: true)!;
        return (Activator.CreateInstance(type, Activator.CreateInstance(type.GetNestedType("Imports")!))!, string.Concat(t.Sources.Values));
    }

    private static object Invoke(object inst, int pc, int n)
    {
        var m = inst.GetType().GetMembers(BindingFlags.Public | BindingFlags.Instance).OfType<MethodInfo>()
            .First(m => m.GetCustomAttribute<WasmExportAttribute>()?.Name == "f");
        try { return m.Invoke(inst, [pc, n])!; }
        catch (TargetInvocationException e) { return e.InnerException!.GetType().Name; }
    }
}

using System.Reflection;
using Wasm2Cs.CodeGen;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasm;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>Dead-code elimination: functions no root reaches are not translated.</summary>
public sealed class DeadCodeTests
{
    // (table 1 funcref) (elem (i32.const 0) $viaTable) (elem declare func $refTarget)
    // (global funcref (ref.func $viaGlobal))
    // 0 $main (export "main") → call $helper    1 $helper → 1
    // 2 $dead → call $deadToo                    3 $deadToo → 2
    // 4 $viaTable → call $viaTableCallee         5 $viaTableCallee → 3
    // 6 $viaGlobal → 4                           7 $other (export "other") → ref.func $refTarget; 5
    // 8 $refTarget → 6
    private static readonly byte[] s_module =
    [
        0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00, 0x01, 0x05, 0x01, 0x60, 0x00, 0x01, 0x7f, 0x03,
        0x0a, 0x09, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x04, 0x04, 0x01, 0x70, 0x00,
        0x01, 0x06, 0x06, 0x01, 0x70, 0x00, 0xd2, 0x06, 0x0b, 0x07, 0x10, 0x02, 0x04, 0x6d, 0x61, 0x69,
        0x6e, 0x00, 0x00, 0x05, 0x6f, 0x74, 0x68, 0x65, 0x72, 0x00, 0x07, 0x09, 0x0b, 0x02, 0x00, 0x41,
        0x00, 0x0b, 0x01, 0x04, 0x03, 0x00, 0x01, 0x08, 0x0a, 0x31, 0x09, 0x04, 0x00, 0x10, 0x01, 0x0b,
        0x04, 0x00, 0x41, 0x01, 0x0b, 0x04, 0x00, 0x10, 0x03, 0x0b, 0x04, 0x00, 0x41, 0x02, 0x0b, 0x04,
        0x00, 0x10, 0x05, 0x0b, 0x04, 0x00, 0x41, 0x03, 0x0b, 0x04, 0x00, 0x41, 0x04, 0x0b, 0x07, 0x00,
        0xd2, 0x08, 0x1a, 0x41, 0x05, 0x0b, 0x04, 0x00, 0x41, 0x06, 0x0b,
    ];

    [Fact]
    public void UnreachableFunctionsAreLeftOut()
    {
        var (t, type) = Build(new TranslateOptions());
        Assert.Equal(2, t.DeadFunctions);
        Assert.Equal([0, 1, 4, 5, 6, 7, 8], Functions(type));
        var inst = New(type);
        Assert.Equal(1, Call(inst, "main"));
        Assert.Equal(5, Call(inst, "other"));
        var table = (Table)type.GetField("Tab0", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(inst)!;
        Assert.NotNull(table.Get(0));
        // The active element segment's indices are constant data, not a call per entry, and its
        // references are made when first called or read.
        Assert.Contains(".InitLazy(", string.Concat(t.Sources.Values));
    }

    [Fact]
    public void EntryExportsNarrowTheRoots()
    {
        var (t, type) = Build(new TranslateOptions { EntryExports = ["main"] });
        // $other goes with its export; $refTarget stays, declared by an element segment.
        Assert.Equal(3, t.DeadFunctions);
        Assert.Equal([0, 1, 4, 5, 6, 8], Functions(type));
        var inst = New(type);
        Assert.Equal(1, Call(inst, "main"));
        Assert.DoesNotContain(Exports(type), x => x == "other");
    }

    [Fact]
    public void NoEntryExports()
    {
        var (t, type) = Build(new TranslateOptions { EntryExports = [] });
        Assert.Equal([4, 5, 6, 8], Functions(type));
        Assert.Empty(Exports(type));
    }

    [Fact]
    public void KeepDeadFunctions()
    {
        var (t, type) = Build(new TranslateOptions { KeepDeadFunctions = true });
        Assert.Equal(0, t.DeadFunctions);
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7, 8], Functions(type));
    }

    [Fact]
    public void FalseGateKeepsOnlyTheTrap()
    {
        var (t, type) = Build(new TranslateOptions { Gates = new Dictionary<string, string> { ["main"] = "false" } });
        // $helper, which only $main called, goes too.
        Assert.Equal(3, t.DeadFunctions);
        Assert.Equal([0, 4, 5, 6, 7, 8], Functions(type));
        var inst = New(type);
        var e = Assert.Throws<TargetInvocationException>(() => Call(inst, "main"));
        Assert.Equal(WasmTrap.Unreachable, Assert.IsType<WasmTrap>(e.InnerException).Message);
        Assert.Equal(5, Call(inst, "other"));
    }

    [Fact]
    public void GateRunsTheBodyWhileItsConditionHolds()
    {
        var (_, open) = Build(new TranslateOptions { Gates = new Dictionary<string, string> { ["main"] = "System.Environment.ProcessorCount > 0" } });
        Assert.Equal([0, 1, 4, 5, 6, 7, 8], Functions(open));
        Assert.Equal(1, Call(New(open), "main"));
        var (_, shut) = Build(new TranslateOptions { Gates = new Dictionary<string, string> { ["main"] = "System.Environment.ProcessorCount < 0" } });
        var e = Assert.Throws<TargetInvocationException>(() => Call(New(shut), "main"));
        Assert.Equal(WasmTrap.Unreachable, Assert.IsType<WasmTrap>(e.InnerException).Message);
    }

    [Fact]
    public void GateOnAnUnknownFunctionIsRefused() =>
        Assert.Throws<WasmFormatException>(() => ModuleEmitter.Translate(Parser.Parse(s_module), new TranslateOptions { Gates = new Dictionary<string, string> { ["nope"] = "false" } }));

    [Fact]
    public void UnknownEntryExportIsRefused() =>
        Assert.Throws<WasmFormatException>(() => ModuleEmitter.Translate(Parser.Parse(s_module), new TranslateOptions { EntryExports = ["nope"] }));

    private static (TranslationResult, Type) Build(TranslateOptions options)
    {
        options.Namespace = "Dce";
        options.ClassName = "M";
        // Inlining leaves more functions without callers; these tests are about the roots.
        options.Inline = false;
        var t = ModuleEmitter.Translate(Parser.Parse(s_module), options);
        var asm = Harness.CSharpCompiler.Compile("dce_" + Guid.NewGuid().ToString("N")[..8], t.Sources.Select(s => (s.Key, s.Value)));
        return (t, asm.GetType("Dce.M", throwOnError: true)!);
    }

    private static object New(Type type) => Activator.CreateInstance(type, Activator.CreateInstance(type.GetNestedType("Imports")!))!;

    /// <summary>The indices of the translated functions (methods F0, F1, …).</summary>
    private static int[] Functions(Type type) =>
        [.. type.GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Where(m => m.Name.Length > 1 && m.Name[0] == 'F' && m.Name[1..].All(char.IsAsciiDigit))
            .Select(m => int.Parse(m.Name[1..])).Order()];

    private static IEnumerable<string> Exports(Type type) =>
        type.GetMembers(BindingFlags.Public | BindingFlags.Instance)
            .Select(m => m.GetCustomAttribute<WasmExportAttribute>()?.Name).OfType<string>();

    private static int Call(object inst, string name) =>
        (int)inst.GetType().GetMembers(BindingFlags.Public | BindingFlags.Instance).OfType<MethodInfo>()
            .First(m => m.GetCustomAttribute<WasmExportAttribute>()?.Name == name).Invoke(inst, null)!;
}

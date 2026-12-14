using System.Reflection;
using Wasm2Cs.CodeGen;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasm;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>Saving an instance's state with its memory, and resuming from it.</summary>
public sealed class SavedStateTests
{
    // (import "env" "memory" (memory 1))
    // (global $g (mut i32) (i32.const 5)) (global $h (mut i64) (i64.const -2))
    // (global $f (mut f64) (f64.const 1.5)) (global $v (mut v128) (v128.const i64x2 7 8))
    // (global $c i32 (i32.const 9)) (data (i32.const 16) "hi")
    // (start $s): $g += 1
    // exports: "g", "setAll" (i32 i64 f64 i64: $g $h $f and lane 1 of $v), "sum" (f64 of all four), "byte" (load8_u)
    private static readonly byte[] s_module =
    [
        0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00, 0x01, 0x18, 0x05, 0x60, 0x00, 0x00, 0x60, 0x00,
        0x01, 0x7f, 0x60, 0x04, 0x7f, 0x7e, 0x7c, 0x7e, 0x00, 0x60, 0x00, 0x01, 0x7c, 0x60, 0x01, 0x7f,
        0x01, 0x7f, 0x02, 0x0f, 0x01, 0x03, 0x65, 0x6e, 0x76, 0x06, 0x6d, 0x65, 0x6d, 0x6f, 0x72, 0x79,
        0x02, 0x00, 0x01, 0x03, 0x06, 0x05, 0x00, 0x01, 0x02, 0x03, 0x04, 0x06, 0x31, 0x05, 0x7f, 0x01,
        0x41, 0x05, 0x0b, 0x7e, 0x01, 0x42, 0x7e, 0x0b, 0x7c, 0x01, 0x44, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0xf8, 0x3f, 0x0b, 0x7b, 0x01, 0xfd, 0x0c, 0x07, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x0b, 0x7f, 0x00, 0x41, 0x09, 0x0b, 0x07, 0x1b,
        0x04, 0x01, 0x67, 0x00, 0x01, 0x06, 0x73, 0x65, 0x74, 0x41, 0x6c, 0x6c, 0x00, 0x02, 0x03, 0x73,
        0x75, 0x6d, 0x00, 0x03, 0x04, 0x62, 0x79, 0x74, 0x65, 0x00, 0x04, 0x08, 0x01, 0x00, 0x0a, 0x44,
        0x05, 0x09, 0x00, 0x23, 0x00, 0x41, 0x01, 0x6a, 0x24, 0x00, 0x0b, 0x04, 0x00, 0x23, 0x00, 0x0b,
        0x17, 0x00, 0x20, 0x00, 0x24, 0x00, 0x20, 0x01, 0x24, 0x01, 0x20, 0x02, 0x24, 0x02, 0x23, 0x03,
        0x20, 0x03, 0xfd, 0x1e, 0x01, 0x24, 0x03, 0x0b, 0x13, 0x00, 0x23, 0x00, 0xb7, 0x23, 0x01, 0xb9,
        0xa0, 0x23, 0x02, 0x23, 0x03, 0xfd, 0x1d, 0x01, 0xb9, 0xa0, 0xa0, 0x0b, 0x07, 0x00, 0x20, 0x00,
        0x2d, 0x00, 0x00, 0x0b, 0x0b, 0x08, 0x01, 0x00, 0x41, 0x10, 0x0b, 0x02, 0x68, 0x69,
    ];

    [Fact]
    public void ResumeSkipsDataAndStartAndRestoresGlobals()
    {
        var type = Build();
        Assert.Equal(5, (int)type.GetField("GlobalWords")!.GetValue(null)!);

        using var mem = new LinearMemory(1, guarded: GuardTraps.Available);
        var a = New(type, mem, InstanceInit.Full);
        Assert.Equal(6, Call<int>(a, "g"));
        Assert.Equal((int)'h', Call<int>(a, "byte", 16));
        Call<object?>(a, "setAll", 42, -7L, 0.25, 100L);
        double sum = Call<double>(a, "sum");
        Assert.Equal(42 - 7 + 0.25 + 100, sum);
        var words = (ulong[])type.GetMethod("SaveGlobals")!.Invoke(a, null)!;
        Assert.Equal(5, words.Length);

        // A memory the host made and filled: no data segment and no start function run on it.
        using var mem2 = new LinearMemory(1, guarded: GuardTraps.Available);
        type.GetMethod("InstallDataSegments")!.Invoke(null, [mem2]);
        unsafe { mem2.Base[17] = (byte)'!'; }
        var b = New(type, mem2, InstanceInit.Resume);
        Assert.Equal(5, Call<int>(b, "g"));
        Assert.Equal((int)'h', Call<int>(b, "byte", 16));
        Assert.Equal((int)'!', Call<int>(b, "byte", 17));
        var restore = (Restore)Delegate.CreateDelegate(typeof(Restore), b, type.GetMethod("RestoreGlobals")!);
        restore(words);
        Assert.Equal(42, Call<int>(b, "g"));
        Assert.Equal(sum, Call<double>(b, "sum"));

        Assert.Throws<ArgumentException>(() => restore(new ulong[4]));
    }

    [Fact]
    public void DataInstalledRunsTheStartFunctionButWritesNoSegment()
    {
        var type = Build();
        using var mem = new LinearMemory(1, guarded: GuardTraps.Available);
        type.GetMethod("InstallDataSegments")!.Invoke(null, [mem]);
        unsafe { mem.Base[16] = (byte)'H'; }
        var a = New(type, mem, InstanceInit.DataInstalled);
        Assert.Equal(6, Call<int>(a, "g"));
        Assert.Equal((int)'H', Call<int>(a, "byte", 16));
    }

    [Fact]
    public void ForkAnInstance()
    {
        var type = Build();
        using var mem = new LinearMemory(1, guarded: GuardTraps.Available);
        var parent = New(type, mem, InstanceInit.Full);
        Call<object?>(parent, "setAll", 11, 1L, 2.0, 3L);
        var words = (ulong[])type.GetMethod("SaveGlobals")!.Invoke(parent, null)!;

        using var childMem = mem.Fork();
        var child = New(type, childMem, InstanceInit.Resume);
        ((Restore)Delegate.CreateDelegate(typeof(Restore), child, type.GetMethod("RestoreGlobals")!))(words);
        Assert.Equal(Call<double>(parent, "sum"), Call<double>(child, "sum"));
        Assert.Equal((int)'h', Call<int>(child, "byte", 16));

        Call<object?>(child, "setAll", 0, 0L, 0.0, 0L);
        Assert.Equal(11, Call<int>(parent, "g"));
    }

    private delegate void Restore(ReadOnlySpan<ulong> words);

    private static Type Build()
    {
        var t = ModuleEmitter.Translate(Parser.Parse(s_module), new TranslateOptions { Namespace = "SS", ClassName = "M", BoundsChecks = !GuardTraps.Available });
        var asm = Harness.CSharpCompiler.Compile("saved_" + Guid.NewGuid().ToString("N")[..8], t.Sources.Select(s => (s.Key, s.Value)));
        return asm.GetType("SS.M", throwOnError: true)!;
    }

    private static object New(Type type, LinearMemory memory, InstanceInit init)
    {
        var importsType = type.GetNestedType("Imports")!;
        var imports = Activator.CreateInstance(importsType)!;
        importsType.GetProperty("Env_Memory")!.SetValue(imports, memory);
        return Activator.CreateInstance(type, imports, init)!;
    }

    private static T Call<T>(object inst, string name, params object[] args)
    {
        var m = inst.GetType().GetMembers(BindingFlags.Public | BindingFlags.Instance).OfType<MethodInfo>()
            .First(m => m.GetCustomAttribute<WasmExportAttribute>()?.Name == name);
        try { return (T)m.Invoke(inst, args)!; }
        catch (TargetInvocationException e) { throw e.InnerException!; }
    }
}

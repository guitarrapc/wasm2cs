using System.Reflection;
using Wasm2Cs.CodeGen;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasm;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary><see cref="TranslateOptions.TableCalls"/>: direct calls to a named function go through table 0.</summary>
public sealed class TableCallsTests
{
    // (table 1 funcref) (func $callee (result i32) i32.const 7) (func $caller (result i32) call $callee)
    // (func $other (result i32) i32.const 9), exporting caller, other, callee and the table.
    private static readonly byte[] s_module =
    [
        0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00,
        0x01, 0x05, 0x01, 0x60, 0x00, 0x01, 0x7f,
        0x03, 0x04, 0x03, 0x00, 0x00, 0x00,
        0x04, 0x04, 0x01, 0x70, 0x00, 0x01,
        0x07, 0x21, 0x04,
        0x06, (byte)'c', (byte)'a', (byte)'l', (byte)'l', (byte)'e', (byte)'r', 0x00, 0x01,
        0x05, (byte)'o', (byte)'t', (byte)'h', (byte)'e', (byte)'r', 0x00, 0x02,
        0x06, (byte)'c', (byte)'a', (byte)'l', (byte)'l', (byte)'e', (byte)'e', 0x00, 0x00,
        0x03, (byte)'t', (byte)'a', (byte)'b', 0x01, 0x00,
        0x0a, 0x10, 0x03,
        0x04, 0x00, 0x41, 0x07, 0x0b,
        0x04, 0x00, 0x10, 0x00, 0x0b,
        0x04, 0x00, 0x41, 0x09, 0x0b,
    ];

    [Fact]
    public void CallsGoThroughTheSlotPastTheTable()
    {
        var module = Parser.Parse(s_module);
        var t = ModuleEmitter.Translate(module, new TranslateOptions { Namespace = "TC", ClassName = "M", TableCalls = ["callee"] });
        var asm = Harness.CSharpCompiler.Compile("tablecalls_" + Guid.NewGuid().ToString("N")[..8], t.Sources.Select(s => (s.Key, s.Value)));
        var type = asm.GetType("TC.M", throwOnError: true)!;
        var inst = Activator.CreateInstance(type, Activator.CreateInstance(type.GetNestedType("Imports")!))!;
        var table = (Table)Export(inst, "tab").GetValue(inst)!;
        Assert.Equal(2u, table.Size);
        Assert.Equal(1u, (uint)type.GetField("TableCallSlotsStart")!.GetValue(null)!);
        Assert.Equal(1u, (uint)type.GetField("CalleeSlot")!.GetValue(null)!);
        Assert.Equal(7, Call(inst, "caller"));

        // The slot (the table's old size) holds callee; putting another function there redirects the call.
        var other = (FuncRef)type.GetMethod("ExportedFunction")!.Invoke(inst, ["other"])!;
        Assert.NotNull(table.Get(1));
        table.Set(1, other);
        Assert.Equal(9, Call(inst, "caller"));
        Assert.Equal(7, Call(inst, "callee"));
    }

    [Fact]
    public void UnknownNameIsRefused()
    {
        var module = Parser.Parse(s_module);
        Assert.Throws<WasmFormatException>(() => ModuleEmitter.Translate(module, new TranslateOptions { TableCalls = ["nope"] }));
    }

    private static PropertyInfo Export(object inst, string name) =>
        (PropertyInfo)inst.GetType().GetMembers(BindingFlags.Public | BindingFlags.Instance)
            .First(m => m.GetCustomAttribute<WasmExportAttribute>()?.Name == name);

    private static int Call(object inst, string name) =>
        (int)inst.GetType().GetMembers(BindingFlags.Public | BindingFlags.Instance).OfType<MethodInfo>()
            .First(m => m.GetCustomAttribute<WasmExportAttribute>()?.Name == name).Invoke(inst, null)!;
}

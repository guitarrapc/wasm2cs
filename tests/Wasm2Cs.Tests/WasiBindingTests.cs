using System.Reflection;
using System.Text;
using Wasm2Cs.CodeGen;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasi;
using Wasm2Cs.Wasm;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary><see cref="TranslateOptions.Wasi"/>: the generated WasiImports binds the module to <see cref="WasiPreview1"/>.</summary>
public sealed class WasiBindingTests
{
    // (module
    //   (import "wasi_snapshot_preview1" "fd_write" (func $fd_write (param i32 i32 i32 i32) (result i32)))
    //   (import "wasi_snapshot_preview1" "proc_exit" (func $proc_exit (param i32)))
    //   (import "wasi_snapshot_preview1" "args_sizes_get" (func $bad (param i32) (result i32)))  ; wrong type
    //   (memory (export "memory") 1)
    //   (data (i32.const 8) "\20\00\00\00\06\00\00\00")
    //   (data (i32.const 32) "hello\n")
    //   (func (export "_start")
    //     (drop (call $fd_write (i32.const 1) (i32.const 8) (i32.const 1) (i32.const 16)))
    //     (call $proc_exit (i32.load (i32.const 16))))
    //   (func (export "bad") (result i32) (call $bad (i32.const 0))))
    private static readonly byte[] s_module =
    [
        0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00, 0x01, 0x19, 0x05, 0x60, 0x04, 0x7f, 0x7f, 0x7f,
        0x7f, 0x01, 0x7f, 0x60, 0x01, 0x7f, 0x00, 0x60, 0x01, 0x7f, 0x01, 0x7f, 0x60, 0x00, 0x00, 0x60,
        0x00, 0x01, 0x7f, 0x02, 0x6e, 0x03, 0x16, 0x77, 0x61, 0x73, 0x69, 0x5f, 0x73, 0x6e, 0x61, 0x70,
        0x73, 0x68, 0x6f, 0x74, 0x5f, 0x70, 0x72, 0x65, 0x76, 0x69, 0x65, 0x77, 0x31, 0x08, 0x66, 0x64,
        0x5f, 0x77, 0x72, 0x69, 0x74, 0x65, 0x00, 0x00, 0x16, 0x77, 0x61, 0x73, 0x69, 0x5f, 0x73, 0x6e,
        0x61, 0x70, 0x73, 0x68, 0x6f, 0x74, 0x5f, 0x70, 0x72, 0x65, 0x76, 0x69, 0x65, 0x77, 0x31, 0x09,
        0x70, 0x72, 0x6f, 0x63, 0x5f, 0x65, 0x78, 0x69, 0x74, 0x00, 0x01, 0x16, 0x77, 0x61, 0x73, 0x69,
        0x5f, 0x73, 0x6e, 0x61, 0x70, 0x73, 0x68, 0x6f, 0x74, 0x5f, 0x70, 0x72, 0x65, 0x76, 0x69, 0x65,
        0x77, 0x31, 0x0e, 0x61, 0x72, 0x67, 0x73, 0x5f, 0x73, 0x69, 0x7a, 0x65, 0x73, 0x5f, 0x67, 0x65,
        0x74, 0x00, 0x02, 0x03, 0x03, 0x02, 0x03, 0x04, 0x05, 0x03, 0x01, 0x00, 0x01, 0x07, 0x19, 0x03,
        0x06, 0x6d, 0x65, 0x6d, 0x6f, 0x72, 0x79, 0x02, 0x00, 0x06, 0x5f, 0x73, 0x74, 0x61, 0x72, 0x74,
        0x00, 0x03, 0x03, 0x62, 0x61, 0x64, 0x00, 0x04, 0x0a, 0x1d, 0x02, 0x14, 0x00, 0x41, 0x01, 0x41,
        0x08, 0x41, 0x01, 0x41, 0x10, 0x10, 0x00, 0x1a, 0x41, 0x10, 0x28, 0x02, 0x00, 0x10, 0x01, 0x0b,
        0x06, 0x00, 0x41, 0x00, 0x10, 0x02, 0x0b, 0x0b, 0x19, 0x02, 0x00, 0x41, 0x08, 0x0b, 0x08, 0x20,
        0x00, 0x00, 0x00, 0x06, 0x00, 0x00, 0x00, 0x00, 0x41, 0x20, 0x0b, 0x06, 0x68, 0x65, 0x6c, 0x6c,
        0x6f, 0x0a,
    ];

    private static (Type Type, Assembly Asm) Compile(bool wasi)
    {
        var t = ModuleEmitter.Translate(Parser.Parse(s_module), new TranslateOptions { Namespace = "WB", ClassName = "Hello", Wasi = wasi });
        var asm = Harness.CSharpCompiler.Compile("wasibinding_" + Guid.NewGuid().ToString("N")[..8], t.Sources.Select(s => (s.Key, s.Value)));
        return (asm.GetType("WB.Hello", throwOnError: true)!, asm);
    }

    [Fact]
    public void WithoutTheOptionThereIsNoBinding()
    {
        var t = ModuleEmitter.Translate(Parser.Parse(s_module), new TranslateOptions());
        Assert.DoesNotContain("Module.Wasi.cs", t.Sources.Keys);
        Assert.DoesNotContain(t.Sources.Values, s => s.Contains("Wasm2Cs.Wasi", StringComparison.Ordinal));
    }

    [Fact]
    public void RunsAgainstWasiPreview1()
    {
        var (type, _) = Compile(wasi: true);
        var stdout = new MemoryStream();
        using var wasi = new WasiPreview1(new WasiConfig { Stdout = stdout });
        var bindingType = type.GetNestedType("WasiImports")!;
        var binding = Activator.CreateInstance(bindingType, wasi)!;
        var importsType = type.GetNestedType("Imports")!;
        var imports = Activator.CreateInstance(importsType)!;
        importsType.GetProperty("WasiSnapshotPreview1")!.SetValue(imports, binding);
        var inst = Activator.CreateInstance(type, imports)!;

        int code = wasi.Run(() => Invoke(inst, "_start"));
        Assert.Equal(6, code); // the guest exits with the count fd_write wrote
        Assert.Equal("hello\n", Encoding.UTF8.GetString(stdout.ToArray()));

        // An import of a preview1 name with another type traps when called.
        var e = Assert.Throws<TargetInvocationException>(() => Invoke(inst, "bad"));
        Assert.IsType<WasmTrap>(e.InnerException);
    }

    private static object? Invoke(object inst, string name)
    {
        var m = inst.GetType().GetMembers(BindingFlags.Public | BindingFlags.Instance).OfType<MethodInfo>()
            .First(m => m.GetCustomAttribute<WasmExportAttribute>()?.Name == name);
        try
        {
            return m.Invoke(inst, null);
        }
        catch (TargetInvocationException e) when (e.InnerException is WasiExitException x)
        {
            throw x;
        }
    }
}

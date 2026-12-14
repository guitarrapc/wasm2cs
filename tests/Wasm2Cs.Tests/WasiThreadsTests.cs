using System.Reflection;
using System.Text;
using Wasm2Cs.CodeGen;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasi;
using Wasm2Cs.Wasm;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>
/// wasi-threads: a pthreads program built with wasi-sdk for wasm32-wasip1-threads
/// (Fixtures/wasi/threads.c), translated with <c>--wasi</c> and run on <see cref="WasiThreads"/>.
/// </summary>
public sealed class WasiThreadsTests
{
    private static readonly Lazy<Type> s_type = new(() =>
    {
        var wasm = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "wasi", "threads.wasm"));
        var t = ModuleEmitter.Translate(Parser.Parse(wasm), new TranslateOptions { Namespace = "WasiThr", ClassName = "Prog", Wasi = true });
        var asm = Harness.CSharpCompiler.Compile("wasithreads", t.Sources.Select(s => (s.Key, s.Value)));
        return asm.GetType("WasiThr.Prog", throwOnError: true)!;
    });

    private static (int Code, string Stdout) Run(params string[] args)
    {
        var type = s_type.Value;
        var stdout = new MemoryStream();
        using var wasi = new WasiPreview1(new WasiConfig { Args = ["threads", .. args], Stdout = stdout });
        var threads = new WasiThreads(wasi);
        var imports = Activator.CreateInstance(type.GetNestedType("Imports")!)!;
        imports.GetType().GetProperty("WasiSnapshotPreview1")!.SetValue(imports, Activator.CreateInstance(type.GetNestedType("WasiImports")!, wasi));
        imports.GetType().GetProperty("Wasi")!.SetValue(imports, Activator.CreateInstance(type.GetNestedType("WasiThreadsImports")!, threads));
        var inst = Activator.CreateInstance(type, imports)!;
        var start = type.GetMembers(BindingFlags.Public | BindingFlags.Instance).OfType<MethodInfo>()
            .First(m => m.GetCustomAttribute<WasmExportAttribute>()?.Name == "_start");
        int code = wasi.Run(() =>
        {
            try
            {
                start.Invoke(inst, null);
            }
            catch (TargetInvocationException e) when (e.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(e.InnerException);
            }
        });
        return (code, Encoding.UTF8.GetString(stdout.ToArray()));
    }

    [Fact]
    public void ThreadsShareMemoryAndJoin()
    {
        var (code, stdout) = Run();
        Assert.Equal("counter=40000 total=10 joined=100\n", stdout);
        Assert.Equal(0, code);
    }

    [Fact]
    public void AThreadsExitEndsTheGuest()
    {
        // The main thread waits in pthread_join (memory.atomic.wait) when the other thread exits.
        var task = Task.Run(() => Run("exit"));
        Assert.True(task.Wait(TimeSpan.FromSeconds(30)), "the guest did not end");
        Assert.Equal(5, task.Result.Code);
    }
}

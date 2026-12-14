using System.Reflection;
using System.Text;
using Wasm2Cs.CodeGen;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasi;
using Wasm2Cs.Wasm;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>
/// A C program built with wasi-sdk (Fixtures/wasi/libc.c), translated with <c>--wasi</c> and run on
/// <see cref="WasiPreview1"/>: wasi-libc's stdio, files, directories and links work on both file systems.
/// </summary>
public sealed class WasiLibcTests
{
    private static readonly Lazy<Type> s_type = new(() =>
    {
        var wasm = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "wasi", "libc.wasm"));
        var t = ModuleEmitter.Translate(Parser.Parse(wasm), new TranslateOptions { Namespace = "WasiLibc", ClassName = "Prog", Wasi = true });
        var asm = Harness.CSharpCompiler.Compile("wasilibc", t.Sources.Select(s => (s.Key, s.Value)));
        return asm.GetType("WasiLibc.Prog", throwOnError: true)!;
    });

    private const string Expected = """
        argc=3 [one] [two words]
        GREETING=hello
        realtime after 2020: 1
        getentropy: 0
        stdin: typed line
        lines=3 at5=o
        size=29 reg=1
        old gone: 1
        readlink=dir/b.txt
        through link=line one
        ls /work: . .. dir link
        escape: 1
        outside preopens: 1
        rmdir non-empty: 1
        rmdir: 0

        """;

    private static (int Code, string Stdout, string Stderr) Run(IWasiFileSystem work)
    {
        var type = s_type.Value;
        var stdout = new MemoryStream();
        var stderr = new MemoryStream();
        using var wasi = new WasiPreview1(new WasiConfig
        {
            Args = ["prog", "one", "two words"],
            Environment = ["GREETING=hello"],
            Stdin = new MemoryStream("typed line\n"u8.ToArray()),
            Stdout = stdout,
            Stderr = stderr,
            Preopens = [new("/work", work)],
        });
        var imports = Activator.CreateInstance(type.GetNestedType("Imports")!)!;
        imports.GetType().GetProperty("WasiSnapshotPreview1")!.SetValue(imports, Activator.CreateInstance(type.GetNestedType("WasiImports")!, wasi));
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
        return (code, Encoding.UTF8.GetString(stdout.ToArray()), Encoding.UTF8.GetString(stderr.ToArray()));
    }

    [Fact]
    public void OnMemoryFileSystem()
    {
        var (code, stdout, stderr) = Run(new MemoryFileSystem());
        Assert.Equal(Expected.ReplaceLineEndings("\n"), stdout);
        Assert.Equal("to stderr\n", stderr);
        Assert.Equal(3, code);
    }

    [Fact]
    public void OnHostDirectory()
    {
        if (OperatingSystem.IsWindows()) return; // symlink needs a privilege there
        var dir = Path.Combine(Path.GetTempPath(), "wasm2cs-libc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var (code, stdout, _) = Run(new HostFileSystem(dir));
            Assert.Equal(Expected.ReplaceLineEndings("\n"), stdout);
            Assert.Equal(3, code);
            Assert.Empty(Directory.EnumerateFileSystemEntries(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

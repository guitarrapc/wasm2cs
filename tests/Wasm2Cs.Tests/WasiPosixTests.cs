using System.Buffers.Binary;
using System.Reflection;
using Wasm2Cs.CodeGen;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasi;
using Wasm2Cs.Wasm;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>
/// wasm2go's POSIX extension (<c>wasip1_posix_extension</c>): <c>--wasi</c> binds its imports to
/// <see cref="WasiPreview1"/>, from that module and the few that a guest imports from
/// <c>wasi_snapshot_preview1</c> (Fixtures/wasi/posix.wat).
/// </summary>
public sealed class WasiPosixTests
{
    private static readonly Lazy<Type> s_type = new(() =>
    {
        var wasm = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "wasi", "posix.wasm"));
        var t = ModuleEmitter.Translate(Parser.Parse(wasm), new TranslateOptions { Namespace = "WasiPosix", ClassName = "Prog", Wasi = true });
        var asm = Harness.CSharpCompiler.Compile("wasiposix", t.Sources.Select(s => (s.Key, s.Value)));
        return asm.GetType("WasiPosix.Prog", throwOnError: true)!;
    });

    /// <summary>Makes an instance of a translated module with every WASI binding <c>--wasi</c> generated.</summary>
    internal static object Instantiate(Type type, WasiPreview1 wasi)
    {
        var imports = Activator.CreateInstance(type.GetNestedType("Imports")!)!;
        foreach (var name in new[] { "WasiImports", "WasiPosixImports" })
        {
            if (type.GetNestedType(name) is not { } bt) continue;
            var binding = Activator.CreateInstance(bt, wasi)!;
            imports.GetType().GetProperties().First(p => p.PropertyType.IsAssignableFrom(bt)).SetValue(imports, binding);
        }
        return Activator.CreateInstance(type, imports)!;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FdPathAndPipeCalls(bool host)
    {
        // The host's file system keeps the modes only where it works from descriptors (Linux).
        if (host && !OperatingSystem.IsLinux()) return;
        string? dir = host ? Directory.CreateTempSubdirectory("wasiposix").FullName : null;
        try
        {
            Check(host ? new HostFileSystem(dir!) : new MemoryFileSystem(), dir);
        }
        finally
        {
            if (dir != null) Directory.Delete(dir, recursive: true);
        }
    }

    private static void Check(IWasiFileSystem fs, string? hostDir)
    {
        var stdout = new MemoryStream();
        using var wasi = new WasiPreview1(new WasiConfig { Stdout = stdout, Preopens = [new("/", fs)] });
        var inst = Instantiate(s_type.Value, wasi);
        var start = inst.GetType().GetMethods().First(m => m.GetCustomAttribute<WasmExportAttribute>()?.Name == "_start");
        Assert.Equal(0, wasi.Run(() => start.Invoke(inst, null)));

        var bytes = stdout.ToArray();
        Assert.Equal(27 * 4, bytes.Length);
        int R(int i) => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(i * 4));
        Assert.Equal(0x12, R(0));            // proc_umask: the previous mask, 022
        Assert.Equal(0, R(1));               // path_create_directory_mode
        Assert.Equal(0, R(2));
        Assert.Equal(0x4000 | 0x1E8, R(3));  // a directory, 0777 less the mask 027: 0750
        Assert.Equal(0, R(4));               // path_open_mode
        Assert.Equal(0, R(5));               // fd_dup (under wasi_snapshot_preview1)
        Assert.Equal(2, R(6));               // a write through the duplicate
        Assert.Equal(0, R(7));               // fd_filestat_ext
        Assert.Equal(0x8000 | 0x1A0, R(8));  // a regular file, 0666 less 027: 0640
        Assert.Equal(0, R(9));               // fd_cloexec: set
        Assert.Equal(0, R(10));              // fd_cloexec: get
        Assert.Equal(1, R(11));
        Assert.Equal(0, R(12));              // pipe
        Assert.Equal(2, R(13));              // read back what was written to it
        Assert.Equal('h' | 'i' << 8, R(14));
        Assert.Equal(0, R(15));              // fd_path of the preopened root
        Assert.Equal(1, R(16));              // "/"
        Assert.Equal(-(int)WasiErrno.NotDir, R(17)); // fd_path of a file
        Assert.Equal(0, R(18));              // path_chmod
        Assert.Equal(0x8000 | 0x180, R(19)); // 0600
        Assert.Equal(0, R(20));              // fd_dup2
        Assert.Equal(0, R(21));              // fd_closefrom
        Assert.Equal((int)WasiErrno.Badf, R(22)); // fd 10 is closed: fd_dup2 reports the errno itself
        Assert.Equal(-(int)WasiErrno.NoSys, R(23)); // a function this implementation leaves out
        Assert.Equal(0, R(24));              // path_access R_OK
        Assert.Equal(-(int)WasiErrno.Acces, R(25)); // X_OK of a 0600 file
        Assert.Equal(0, R(26));              // proc_chdir

        Assert.Equal("hi"u8.ToArray(), fs is MemoryFileSystem mem ? mem.ReadFile("d/f.txt") : File.ReadAllBytes(Path.Combine(hostDir!, "d", "f.txt")));
        if (hostDir != null && !OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(hostDir, "d", "f.txt")));
        Assert.Equal("/d", wasi.WorkingDirectory);
        Assert.Equal(0x17u, wasi.Umask);
    }

    [Fact]
    public void Memory64GuestsBindTheirForms()
    {
        // (module
        //   (import "wasip1_posix_extension" "path_filestat_ext" (func (param i64 i32 i32 i64) (result i32)))
        //   (import "wasip1_posix_extension" "fd_dup" (func (param i32 i32) (result i32)))  ; a memory32 type
        //   (import "wasip1_posix_extension" "no_such" (func (param i32) (result i32)))
        //   (memory i64 1))
        byte[] wasm =
        [
            0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00, 0x01, 0x14, 0x03, 0x60, 0x04, 0x7e, 0x7f, 0x7f,
            0x7e, 0x01, 0x7f, 0x60, 0x02, 0x7f, 0x7f, 0x01, 0x7f, 0x60, 0x01, 0x7f, 0x01, 0x7f, 0x02, 0x6d,
            0x03, 0x16, 0x77, 0x61, 0x73, 0x69, 0x70, 0x31, 0x5f, 0x70, 0x6f, 0x73, 0x69, 0x78, 0x5f, 0x65,
            0x78, 0x74, 0x65, 0x6e, 0x73, 0x69, 0x6f, 0x6e, 0x11, 0x70, 0x61, 0x74, 0x68, 0x5f, 0x66, 0x69,
            0x6c, 0x65, 0x73, 0x74, 0x61, 0x74, 0x5f, 0x65, 0x78, 0x74, 0x00, 0x00, 0x16, 0x77, 0x61, 0x73,
            0x69, 0x70, 0x31, 0x5f, 0x70, 0x6f, 0x73, 0x69, 0x78, 0x5f, 0x65, 0x78, 0x74, 0x65, 0x6e, 0x73,
            0x69, 0x6f, 0x6e, 0x06, 0x66, 0x64, 0x5f, 0x64, 0x75, 0x70, 0x00, 0x01, 0x16, 0x77, 0x61, 0x73,
            0x69, 0x70, 0x31, 0x5f, 0x70, 0x6f, 0x73, 0x69, 0x78, 0x5f, 0x65, 0x78, 0x74, 0x65, 0x6e, 0x73,
            0x69, 0x6f, 0x6e, 0x07, 0x6e, 0x6f, 0x5f, 0x73, 0x75, 0x63, 0x68, 0x00, 0x02, 0x05, 0x03, 0x01,
            0x04, 0x01,
        ];
        var src = ModuleEmitter.Translate(Parser.Parse(wasm), new TranslateOptions { Namespace = "WP64", ClassName = "P", Wasi = true }).Sources["P.Wasi.cs"];
        Assert.Contains("class WasiPosixImports", src);
        Assert.Contains("_wasi.path_filestat_ext64(m.Mem0, p0, p1, p2, p3)", src);
        Assert.Contains("_wasi.fd_dup(m.Mem0, p0, p1)", src);
        Assert.Contains("wasip1_posix_extension.no_such is not a function of wasip1_posix_extension", src);
    }
}

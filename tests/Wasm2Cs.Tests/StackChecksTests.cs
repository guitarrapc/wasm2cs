using System.Reflection;
using System.Runtime.InteropServices;
using Wasm2Cs.CodeGen;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasm;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>
/// <see cref="TranslateOptions.StackChecks"/>: a recursion without end is the trap
/// <c>call stack exhausted</c>, not a stack overflow (which would end the test process), whether
/// it passes direct calls, a table or the host; a recursion that ends is not disturbed.
/// </summary>
public sealed class StackChecksTests
{
    // (type $t (func (param i32) (result i32)))  (import "env" "cb" (func $cb (type $t)))
    // (table (export "tab") 1 funcref) (elem (i32.const 0) $ind)
    // direct: direct(n + 1) + 1          ind: table[0](n) + 1, which is ind
    // host:   cb(n) + 1                  depth: n == 0 ? 0 : depth(n - 1) + 1
    private static readonly byte[] s_module =
    [
        0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00, 0x01, 0x06, 0x01, 0x60, 0x01, 0x7f, 0x01, 0x7f,
        0x02, 0x0a, 0x01, 0x03, 0x65, 0x6e, 0x76, 0x02, 0x63, 0x62, 0x00, 0x00, 0x03, 0x05, 0x04, 0x00,
        0x00, 0x00, 0x00, 0x04, 0x04, 0x01, 0x70, 0x00, 0x01, 0x07, 0x25, 0x05, 0x03, 0x74, 0x61, 0x62, 0x01, 0x00, 0x06, 0x64, 0x69, 0x72,
        0x65, 0x63, 0x74, 0x00, 0x01, 0x03, 0x69, 0x6e, 0x64, 0x00, 0x02, 0x04, 0x68, 0x6f, 0x73, 0x74,
        0x00, 0x03, 0x05, 0x64, 0x65, 0x70, 0x74, 0x68, 0x00, 0x04, 0x09, 0x07, 0x01, 0x00, 0x41, 0x00,
        0x0b, 0x01, 0x02, 0x0a, 0x3b, 0x04, 0x0c, 0x00, 0x20, 0x00, 0x41, 0x01, 0x6a, 0x10, 0x01, 0x41,
        0x01, 0x6a, 0x0b, 0x0c, 0x00, 0x20, 0x00, 0x41, 0x00, 0x11, 0x00, 0x00, 0x41, 0x01, 0x6a, 0x0b,
        0x09, 0x00, 0x20, 0x00, 0x10, 0x00, 0x41, 0x01, 0x6a, 0x0b, 0x15, 0x00, 0x20, 0x00, 0x45, 0x04,
        0x7f, 0x41, 0x00, 0x05, 0x20, 0x00, 0x41, 0x01, 0x6b, 0x10, 0x04, 0x41, 0x01, 0x6a, 0x0b, 0x0b,
    ];

    private const string Host = "namespace S; public sealed class Host : M.IEnv { public static nint Lowest = nint.MaxValue; public unsafe int cb(M m, int p0) { byte here; if ((nint)(&here) < Lowest) Lowest = (nint)(&here); return m.host(p0); } }";

    [Theory]
    [InlineData("direct", 1 << 20)]
    [InlineData("ind", 1 << 20)]
    [InlineData("host", 1 << 20)]
    [InlineData("direct", 64 << 20)]
    [InlineData("direct", 0)]
    public void ARecursionWithoutEndTraps(string export, int stackBytes)
    {
        object inst = New(stackChecks: true, optimize: true);
        var e = OnThread(stackBytes, () => Invoke(inst, export, 0));
        Assert.Equal(WasmTrap.CallStackExhausted, Assert.IsType<WasmTrap>(e).Message);

        // The instance goes on, on a thread with another stack too.
        Assert.Null(OnThread(4 << 20, () => Assert.Equal(1000, Invoke(inst, "depth", 1000))));
        Assert.Equal(WasmTrap.CallStackExhausted, Assert.IsType<WasmTrap>(OnThread(2 << 20, () => Invoke(inst, export, 0))).Message);
    }

    [Fact]
    public void ADeepRecursionThatEndsRuns()
    {
        object inst = New(stackChecks: true, optimize: true);
        Assert.Null(OnThread(64 << 20, () => Assert.Equal(200_000, Invoke(inst, "depth", 200_000))));
    }

    /// <summary>
    /// A thread's stack may lie where that of a thread that has ended was, and the limit the
    /// instance holds from that one is then below the new stack's end. The threads here get their
    /// stacks from the test: the first the whole region, the second its upper half.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the recursion is another instance's, entered through a table only
    public void AStackWhereAnEndedThreadsWasHasItsOwnLimit(bool throughTable)
    {
        if (OperatingSystem.IsWindows()) return; // no thread on a stack of one's own there
        object inst = New(stackChecks: true, optimize: true), entered = inst;
        if (throughTable)
        {
            entered = New(stackChecks: true, optimize: true);
            ((Table)entered.GetType().GetProperty("tab")!.GetValue(entered)!).Set(0u, inst.GetType().GetMethod("ExportedFunction")!.Invoke(inst, ["host"]));
        }
        string export = throughTable ? "ind" : "host";
        const int Size = 4 << 20;
        nint region = Marshal.AllocHGlobal(Size + (1 << 16));
        try
        {
            nint low = (region + 0xffff) & ~0xffff;
            Assert.Equal(WasmTrap.CallStackExhausted, Assert.IsType<WasmTrap>(OnStack(low, Size, () => Invoke(entered, export, 0))).Message);
            var lowest = inst.GetType().Assembly.GetType("S.Host", throwOnError: true)!.GetField("Lowest")!;
            lowest.SetValue(null, nint.MaxValue);
            Assert.Equal(WasmTrap.CallStackExhausted, Assert.IsType<WasmTrap>(OnStack(low + Size / 2, Size / 2, () => Invoke(entered, export, 0))).Message);
            Assert.InRange((nint)lowest.GetValue(null)!, low + Size / 2, low + Size);
        }
        finally
        {
            Marshal.FreeHGlobal(region);
        }
    }

    [Fact]
    public void OnlyFunctionsARecursionCanPassAreChecked()
    {
        var with = ModuleEmitter.Translate(Parser.Parse(s_module), new TranslateOptions { Namespace = "S", ClassName = "M", StackChecks = true });
        Assert.Equal(4, with.StackCheckedFunctions);
        Assert.Equal(4, string.Concat(with.Sources.Values).Split("StackGuard.Enter(").Length - 1);
        var without = ModuleEmitter.Translate(Parser.Parse(s_module), new TranslateOptions { Namespace = "S", ClassName = "M" });
        Assert.DoesNotContain("StackGuard", string.Concat(without.Sources.Values));
        Assert.DoesNotContain("\u0001", string.Concat(with.Sources.Values));
    }

    /// <summary><see cref="TranslateOptions.InlineHintBytes"/> marks the functions up to that size, and no other.</summary>
    [Fact]
    public void SmallFunctionsAreMarkedForInlining()
    {
        static int Marked(int bytes) => string.Concat(ModuleEmitter.Translate(Parser.Parse(s_module), new TranslateOptions { Namespace = "S", ClassName = "M", InlineHintBytes = bytes }).Sources.Values)
            .Split("MethodImplOptions.AggressiveInlining)]\n    internal static").Length - 1;
        Assert.Equal(0, Marked(0));
        Assert.Equal(1, Marked(8));     // host: 8 bytes
        Assert.Equal(3, Marked(12));    // and direct, ind: 11 bytes
        Assert.Equal(4, Marked(64));    // and depth: 20 bytes
    }

    [Fact]
    public void TheMarginIsAPartOfTheStack()
    {
        Assert.Equal((nuint)(256 << 10), StackGuard.Margin(1 << 20));
        Assert.Equal((nuint)(1 << 20), StackGuard.Margin(8 << 20));
        Assert.Equal((nuint)(16 << 20), StackGuard.Margin(256 << 20));
        Assert.Equal((nuint)(128 << 10), StackGuard.Margin(256 << 10));
    }

    private static Exception? OnThread(int stackBytes, Action action)
    {
        Exception? caught = null;
        var t = new Thread(() =>
        {
            try { action(); }
            catch (TargetInvocationException e) { caught = e.InnerException; }
            catch (Exception e) { caught = e; }
        }, stackBytes);
        t.Start();
        t.Join();
        return caught;
    }

    /// <summary>Runs <paramref name="action"/> on a thread whose stack is the given memory (Linux, macOS).</summary>
    private static unsafe Exception? OnStack(nint low, nint size, Action action)
    {
        Exception? caught = null;
        var handle = GCHandle.Alloc((Action)(() =>
        {
            try { action(); }
            catch (TargetInvocationException e) { caught = e.InnerException; }
            catch (Exception e) { caught = e; }
        }));
        byte* attr = stackalloc byte[256]; // more than any system's pthread_attr_t
        nint thread;
        Assert.Equal(0, pthread_attr_init(attr));
        Assert.Equal(0, pthread_attr_setstack(attr, low, size));
        Assert.Equal(0, pthread_create(&thread, attr, &Run, GCHandle.ToIntPtr(handle)));
        Assert.Equal(0, pthread_join(thread, null));
        pthread_attr_destroy(attr);
        handle.Free();
        return caught;
    }

    [UnmanagedCallersOnly]
    private static nint Run(nint action)
    {
        ((Action)GCHandle.FromIntPtr(action).Target!)();
        return 0;
    }

    [DllImport("libc")] private static extern unsafe int pthread_attr_init(byte* attr);
    [DllImport("libc")] private static extern unsafe int pthread_attr_setstack(byte* attr, nint low, nint size);
    [DllImport("libc")] private static extern unsafe int pthread_attr_destroy(byte* attr);
    [DllImport("libc")] private static extern unsafe int pthread_create(nint* thread, byte* attr, delegate* unmanaged<nint, nint> start, nint arg);
    [DllImport("libc")] private static extern unsafe int pthread_join(nint thread, nint* result);

    private static object New(bool stackChecks, bool optimize)
    {
        var t = ModuleEmitter.Translate(Parser.Parse(s_module), new TranslateOptions { Namespace = "S", ClassName = "M", StackChecks = stackChecks, Optimize = optimize });
        var asm = Harness.CSharpCompiler.Compile("stack_" + Guid.NewGuid().ToString("N")[..8], t.Sources.Select(s => (s.Key, s.Value)).Append(("Host.cs", Host)), optimize: true);
        var type = asm.GetType("S.M", throwOnError: true)!;
        object imports = Activator.CreateInstance(type.GetNestedType("Imports")!)!;
        imports.GetType().GetProperty("Env")!.SetValue(imports, Activator.CreateInstance(asm.GetType("S.Host", throwOnError: true)!));
        return Activator.CreateInstance(type, imports)!;
    }

    private static int Invoke(object inst, string export, int n) => (int)inst.GetType().GetMethod(export)!.Invoke(inst, [n])!;
}

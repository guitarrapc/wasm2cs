using System.Reflection;
using Wasm2Cs.CodeGen;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasm;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>
/// Several instances of one module on one shared memory, which the host makes and runs (wasm2go's
/// cg_host_agents.wat, with the memory imported): an instance per CPU of a guest built for that.
/// </summary>
public sealed unsafe class SharedMemoryInstancesTests
{
    // cg_host_agents.wat with an imported memory (wasm-as 134 -all):
    //   (import "env" "memory" (memory i64 2 16 shared))
    //   (global $g (mut i32) (i32.const 0))
    //   (func (export "set_g") (param i32) (global.set $g (local.get 0)))
    //   (func (export "get_g") (result i32) (global.get $g))
    //   (func (export "grow") (param i64) (result i64) (memory.grow (local.get 0)))
    //   (func (export "wait32") (param i64 i32 i64) (result i32) (memory.atomic.wait32 ...))
    //   (func (export "notify") (param i64 i32) (result i32) (memory.atomic.notify ...))
    //   (func (export "store8") (param i64 i32) (i32.atomic.store8 ...))
    //   (func (export "load32") (param i64) (result i32) (i32.atomic.load ...))
    private static readonly byte[] s_agents =
    [
        0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00, 0x01, 0x25, 0x07, 0x60, 0x01, 0x7f, 0x00, 0x60,
        0x00, 0x01, 0x7f, 0x60, 0x01, 0x7e, 0x01, 0x7e, 0x60, 0x03, 0x7e, 0x7f, 0x7e, 0x01, 0x7f, 0x60,
        0x02, 0x7e, 0x7f, 0x01, 0x7f, 0x60, 0x02, 0x7e, 0x7f, 0x00, 0x60, 0x01, 0x7e, 0x01, 0x7f, 0x02,
        0x10, 0x01, 0x03, 0x65, 0x6e, 0x76, 0x06, 0x6d, 0x65, 0x6d, 0x6f, 0x72, 0x79, 0x02, 0x07, 0x02,
        0x10, 0x03, 0x08, 0x07, 0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x06, 0x06, 0x01, 0x7f, 0x01,
        0x41, 0x00, 0x0b, 0x07, 0x3c, 0x07, 0x05, 0x73, 0x65, 0x74, 0x5f, 0x67, 0x00, 0x00, 0x05, 0x67,
        0x65, 0x74, 0x5f, 0x67, 0x00, 0x01, 0x04, 0x67, 0x72, 0x6f, 0x77, 0x00, 0x02, 0x06, 0x77, 0x61,
        0x69, 0x74, 0x33, 0x32, 0x00, 0x03, 0x06, 0x6e, 0x6f, 0x74, 0x69, 0x66, 0x79, 0x00, 0x04, 0x06,
        0x73, 0x74, 0x6f, 0x72, 0x65, 0x38, 0x00, 0x05, 0x06, 0x6c, 0x6f, 0x61, 0x64, 0x33, 0x32, 0x00,
        0x06, 0x0a, 0x40, 0x07, 0x06, 0x00, 0x20, 0x00, 0x24, 0x00, 0x0b, 0x04, 0x00, 0x23, 0x00, 0x0b,
        0x06, 0x00, 0x20, 0x00, 0x40, 0x00, 0x0b, 0x0c, 0x00, 0x20, 0x00, 0x20, 0x01, 0x20, 0x02, 0xfe,
        0x01, 0x02, 0x00, 0x0b, 0x0a, 0x00, 0x20, 0x00, 0x20, 0x01, 0xfe, 0x00, 0x02, 0x00, 0x0b, 0x0a,
        0x00, 0x20, 0x00, 0x20, 0x01, 0xfe, 0x19, 0x00, 0x00, 0x0b, 0x08, 0x00, 0x20, 0x00, 0xfe, 0x10,
        0x02, 0x00, 0x0b,
    ];

    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoInstancesShareTheMemoryAndKeepTheirGlobals(bool boundsChecks)
    {
        if (!boundsChecks && !GuardTraps.Available) return;
        // The memory reserves 8 of the module's 16 pages: every instance on it has that limit.
        using var mem = new LinearMemory(2, 16, reservePages: 8, guarded: !boundsChecks, shared: true, is64: true);
        var (a, b) = NewPair(mem, boundsChecks);

        a.Call<object?>("set_g", 1);
        b.Call<object?>("set_g", 2);
        Assert.Equal(1, a.Call<int>("get_g"));
        Assert.Equal(2, b.Call<int>("get_g"));

        // Bytes of one word, stored by both: neither undoes the other's.
        var other = new Thread(() => { for (int i = 0; i <= 20_000; i++) b.Call<object?>("store8", 9L, i & 0x7F); });
        other.Start();
        for (int i = 0; i <= 20_000; i++) a.Call<object?>("store8", 8L, i & 0x7F);
        Assert.True(other.Join(s_timeout));
        Assert.Equal((20_000 & 0x7F) * 0x0101, a.Call<int>("load32", 8L));

        // Growth by one is seen by the other, up to the reservation.
        Assert.Equal(2L, b.Call<long>("grow", 6L));
        Assert.Equal(0, a.Call<int>("load32", 8 * 65536L - 4));
        Assert.Equal(-1L, a.Call<long>("grow", 1L));
        Assert.Equal(WasmTrap.MemoryOutOfBounds, Assert.Throws<WasmTrap>(() => a.Call<int>("load32", 8 * 65536L)).Message);
    }

    [Fact]
    public void ANotifyOfOneInstanceEndsTheWaitOfTheOtherAndOfTheHost()
    {
        using var mem = new LinearMemory(2, 16, shared: true, is64: true);
        var (a, b) = NewPair(mem, boundsChecks: true);

        // An instance waits, the other notifies.
        int woken = -1;
        var waiter = new Thread(() => woken = b.Call<int>("wait32", 64L, 0, -1L));
        waiter.Start();
        NotifyUntilOneWakes(() => a.Call<int>("notify", 64L, 1));
        Assert.True(waiter.Join(s_timeout));
        Assert.Equal(0, woken);

        // The host waits, an instance notifies.
        int host = -1;
        waiter = new Thread(() => host = Atomics.WaitWhile(mem, mem.Base + 64, () => true, -1));
        waiter.Start();
        NotifyUntilOneWakes(() => b.Call<int>("notify", 64L, 1));
        Assert.True(waiter.Join(s_timeout));
        Assert.Equal(0, host);

        // An instance waits, the host ends every wait on the memory.
        woken = -1;
        waiter = new Thread(() => woken = a.Call<int>("wait32", 128L, 0, -1L));
        waiter.Start();
        NotifyUntilOneWakes(() => Atomics.NotifyAll(mem));
        Assert.True(waiter.Join(s_timeout));
        Assert.Equal(0, woken);
    }

    private static void NotifyUntilOneWakes(Func<int> notify)
    {
        var deadline = DateTime.UtcNow + s_timeout;
        int n;
        while ((n = notify()) == 0 && DateTime.UtcNow < deadline) Thread.Sleep(1);
        Assert.Equal(1, n);
    }

    private static (Instance A, Instance B) NewPair(LinearMemory mem, bool boundsChecks)
    {
        var t = ModuleEmitter.Translate(Parser.Parse(s_agents), new TranslateOptions { Namespace = "Agents", ClassName = "M", BoundsChecks = boundsChecks });
        var type = Harness.CSharpCompiler.Compile("agents_" + Guid.NewGuid().ToString("N")[..8], t.Sources.Select(s => (s.Key, s.Value))).GetType("Agents.M", throwOnError: true)!;
        return (New(), New());

        Instance New()
        {
            var imports = Activator.CreateInstance(type.GetNestedType("Imports")!)!;
            imports.GetType().GetProperty("Env_Memory")!.SetValue(imports, mem);
            return new(Activator.CreateInstance(type, imports)!);
        }
    }

    private sealed class Instance(object inst)
    {
        public T Call<T>(string name, params object[] args)
        {
            var m = inst.GetType().GetMembers(BindingFlags.Public | BindingFlags.Instance).OfType<MethodInfo>()
                .First(m => m.GetCustomAttribute<WasmExportAttribute>()?.Name == name);
            try { return (T)m.Invoke(inst, args)!; }
            catch (TargetInvocationException e) { throw e.InnerException!; }
        }
    }
}

using Wasm2Cs.Runtime;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>wait/notify across threads, which the spec scripts (single-threaded) cannot exercise.</summary>
public sealed unsafe class AtomicsTests
{
    [Fact]
    public void NotifyWakesWaiter()
    {
        using var mem = new LinearMemory(1, 1, shared: true);
        byte* p = mem.Base + 64;
        int result = -1;
        var waiter = new Thread(() => result = Atomics.Wait32(mem, p, 0, -1));
        waiter.Start();
        // Notify until the waiter has registered and been woken.
        int woken = 0;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (woken == 0 && DateTime.UtcNow < deadline)
        {
            woken = Atomics.Notify(mem, p, 1);
            if (woken == 0) Thread.Sleep(1);
        }
        Assert.True(waiter.Join(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, woken);
        Assert.Equal(0, result);
    }

    [Fact]
    public void WaitTimesOutAndChecksValue()
    {
        using var mem = new LinearMemory(1, 1, shared: true);
        byte* p = mem.Base;
        Atomics.Store32(p, 7);
        Assert.Equal(1, Atomics.Wait32(mem, p, 0, 1_000_000));
        Assert.Equal(2, Atomics.Wait32(mem, p, 7, 1_000_000));
        Assert.Equal(2, Atomics.Wait64(mem, p, 7, 0));
    }

    [Fact]
    public void WaitOnUnsharedMemoryTraps()
    {
        using var mem = new LinearMemory(1, 1);
        var e = Assert.Throws<WasmTrap>(() => Atomics.Wait32(mem, mem.Base, 0, 0));
        Assert.Equal(WasmTrap.ExpectedSharedMemory, e.Message);
    }

    [Fact]
    public void CountersAreAtomic()
    {
        using var mem = new LinearMemory(1, 1, shared: true);
        byte* p32 = mem.Base, p8 = mem.Base + 8;
        Parallel.For(0, 4, _ =>
        {
            for (int i = 0; i < 10_000; i++)
            {
                Atomics.Add32(p32, 1);
                Atomics.Add8(p8, 1);
            }
        });
        Assert.Equal(40_000u, Atomics.Load32(p32));
        Assert.Equal((byte)(40_000 % 256), Atomics.Load8(p8));
    }
}

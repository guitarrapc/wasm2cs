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
    public void AtomicStoresAreNotReorderedWithLaterAtomicLoads()
    {
        // Store buffering: each thread stores to its own word, then loads the other's. With
        // sequentially consistent atomics (Wasm's) one of them sees the other's store; a store that
        // waits in the store buffer past the load (x64, Volatile.Write) lets both read 0.
        if (Environment.ProcessorCount < 2) return;
        using var mem = new LinearMemory(1, 1, shared: true);
        byte* x = mem.Base + 64, y = mem.Base + 128;
        const int Rounds = 200_000;
        int both = 0, round = 0;
        uint r1 = 0, r2 = 0;
        using var go1 = new Barrier(2);
        var t = new Thread(() =>
        {
            for (int i = 0; i < Rounds; i++)
            {
                go1.SignalAndWait();
                Atomics.Store32(y, 1);
                r2 = Atomics.Load32(x);
                go1.SignalAndWait();
            }
        });
        t.Start();
        for (; round < Rounds; round++)
        {
            Atomics.Store32(x, 0);
            Atomics.Store32(y, 0);
            go1.SignalAndWait();
            Atomics.Store32(x, 1);
            r1 = Atomics.Load32(y);
            go1.SignalAndWait();
            if (r1 == 0 && r2 == 0) both++;
        }
        t.Join();
        Assert.Equal(0, both);
    }

    private sealed class Recorder : IThreadScheduler
    {
        public readonly List<string> Calls = [];
        public int Wait(nint address, Func<bool> equal, long timeoutNs)
        {
            Calls.Add($"wait {equal()} {timeoutNs}");
            return equal() ? 2 : 1;
        }
        public int Notify(nint address, uint count)
        {
            Calls.Add($"notify {count}");
            return 1;
        }
        public int NotifyAll()
        {
            Calls.Add("all");
            return 3;
        }
    }

    [Fact]
    public void ASchedulerTakesWaitsAndNotifies()
    {
        using var mem = new LinearMemory(1, 1, shared: true);
        var s = new Recorder();
        mem.Scheduler = s;
        byte* p = mem.Base + 64;
        Assert.Equal(2, Atomics.Wait32(mem, p, 0, 5));
        Assert.Equal(1, Atomics.Wait64(mem, p, 7, -1));
        Assert.Equal(2, Atomics.Wait32(mem, p, 0, 9, new StepBudget()));
        Assert.Equal(1, Atomics.Notify(mem, p, 4));
        Assert.Equal(3, Atomics.NotifyAll(mem));
        Assert.Equal(["wait True 5", "wait False -1", "wait True 9", "notify 4", "all"], s.Calls);
    }

    [Fact]
    public void InterruptEndsAWaitOfItsBudget()
    {
        using var mem = new LinearMemory(1, 1, shared: true);
        byte* p = mem.Base + 64;
        var steps = new StepBudget();
        var other = new StepBudget();
        string? trap = null;
        var waiter = new Thread(() =>
        {
            try { Atomics.Wait32(mem, p, 0, -1, steps); }
            catch (WasmTrap e) { trap = e.Message; }
        });
        waiter.Start();
        Thread.Sleep(50);
        other.Interrupt(); // another instance's budget: the wait goes on
        Assert.False(waiter.Join(TimeSpan.FromMilliseconds(100)));
        steps.Interrupt();
        Assert.True(waiter.Join(TimeSpan.FromSeconds(10)), "the interrupt did not end the wait");
        Assert.Equal(WasmTrap.Interrupted, trap);
        // Nothing stays registered: a notify finds no waiter.
        Assert.Equal(0, Atomics.Notify(mem, p, 1));
        // Consumed by the stop: the next wait waits.
        Assert.Equal(2, Atomics.Wait32(mem, p, 0, 1_000_000, steps));
    }

    [Fact]
    public void InterruptBeforeAWaitStopsAtIt()
    {
        using var mem = new LinearMemory(1, 1, shared: true);
        var steps = new StepBudget();
        steps.Interrupt();
        Assert.Equal(WasmTrap.Interrupted, Assert.Throws<WasmTrap>(() => Atomics.Wait64(mem, mem.Base, 0, -1, steps)).Message);
        Assert.Equal(1, Atomics.Wait64(mem, mem.Base, 5, -1, steps));
    }

    [Fact]
    public void ABudgetedWaitIsWokenByNotify()
    {
        using var mem = new LinearMemory(1, 1, shared: true);
        byte* p = mem.Base + 8;
        var steps = new StepBudget();
        int result = -1;
        var waiter = new Thread(() => result = Atomics.Wait32(mem, p, 0, -1, steps));
        waiter.Start();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Atomics.Notify(mem, p, 1) == 0 && DateTime.UtcNow < deadline) Thread.Sleep(1);
        Assert.True(waiter.Join(TimeSpan.FromSeconds(10)));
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
    public void NotifyWakesOnlyAsManyAsAsked()
    {
        using var mem = new LinearMemory(1, 1, shared: true);
        byte* p = mem.Base + 128;
        int[] results = [-1, -1, -1];
        var threads = Enumerable.Range(0, 3).Select(i => new Thread(() => results[i] = Atomics.Wait32(mem, p, 0, 5_000_000_000))).ToArray();
        foreach (var t in threads) t.Start();
        int woken = 0;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (woken < 2 && DateTime.UtcNow < deadline)
        {
            woken += Atomics.Notify(mem, p, (uint)(2 - woken));
            if (woken < 2) Thread.Sleep(1);
        }
        Assert.Equal(2, woken);
        // The third stays until it is notified too.
        Thread.Sleep(50);
        Assert.Equal(1, results.Count(r => r == -1));
        while (Atomics.Notify(mem, p, 1) == 0 && DateTime.UtcNow < deadline) Thread.Sleep(1);
        foreach (var t in threads) Assert.True(t.Join(TimeSpan.FromSeconds(10)));
        Assert.All(results, r => Assert.Equal(0, r));
    }

    [Fact]
    public void WaitWhileSeesAChangeBeforeTheNotify()
    {
        using var mem = new LinearMemory(1, 1, shared: true);
        byte* p = mem.Base + 256;
        // The condition no longer holds: no wait at all.
        Assert.Equal(1, Atomics.WaitWhile(mem, p, () => false, -1));
        int events = 0;
        int result = -1;
        var waiter = new Thread(() => result = Atomics.WaitWhile(mem, p, () => Volatile.Read(ref events) == 0, -1));
        waiter.Start();
        Thread.Sleep(20);
        Interlocked.Increment(ref events);
        Atomics.Notify(mem, p, uint.MaxValue);
        Assert.True(waiter.Join(TimeSpan.FromSeconds(10)));
        Assert.True(result is 0 or 1);
    }

    [Fact]
    public void NotifyAllWakesEveryWaiterOfTheMemory()
    {
        using var mem = new LinearMemory(1, 1, shared: true);
        using var other = new LinearMemory(1, 1, shared: true);
        int a = -1, b = -1, c = -1;
        var ta = new Thread(() => a = Atomics.Wait32(mem, mem.Base + 4, 0, -1));
        var tb = new Thread(() => b = Atomics.Wait64(mem, mem.Base + 4096, 0, -1));
        var tc = new Thread(() => c = Atomics.Wait32(other, other.Base, 0, 2_000_000_000));
        ta.Start(); tb.Start(); tc.Start();
        int woken = 0;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (woken < 2 && DateTime.UtcNow < deadline)
        {
            woken += Atomics.NotifyAll(mem);
            if (woken < 2) Thread.Sleep(1);
        }
        Assert.Equal(2, woken);
        Assert.True(ta.Join(TimeSpan.FromSeconds(10)) && tb.Join(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, a);
        Assert.Equal(0, b);
        Assert.True(tc.Join(TimeSpan.FromSeconds(10)));
        Assert.Equal(2, c);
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

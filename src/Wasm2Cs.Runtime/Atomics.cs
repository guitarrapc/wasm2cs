using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Wasm2Cs.Runtime;

/// <summary>
/// The atomic memory instructions of the threads proposal. Accesses go through
/// <see cref="Volatile"/> and <see cref="Interlocked"/> on the memory's bytes, so they are atomic
/// for other .NET threads using the same <see cref="LinearMemory"/>; 8- and 16-bit
/// read-modify-writes are compare-and-swap loops.
/// </summary>
public static unsafe class Atomics
{
    /// <summary>The address of an atomic access of <paramref name="size"/> bytes: traps unless naturally aligned.</summary>
    /// <remarks>A memory's base is page aligned, so the pointer's alignment is the wasm address's.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte* Aligned(byte* p, int size)
    {
        if (((nuint)p & (nuint)(size - 1)) != 0) throw new WasmTrap(WasmTrap.UnalignedAtomic);
        return p;
    }

    public static void Fence() => Interlocked.MemoryBarrier();

    // ---- loads and stores ----

    public static byte Load8(byte* p) => Volatile.Read(ref *p);
    public static ushort Load16(byte* p) => Volatile.Read(ref *(ushort*)p);
    public static uint Load32(byte* p) => Volatile.Read(ref *(uint*)p);
    public static ulong Load64(byte* p) => Volatile.Read(ref *(ulong*)p);
    // Wasm's atomic accesses are sequentially consistent: an atomic store must not pass a later
    // atomic load of another address. Volatile.Write is a release only (a plain mov on x64, which
    // lets the store wait in the store buffer past the load), so a store is an exchange, which is a
    // full barrier on every host (xchg on x64; on arm64 an acquire-release swap that .NET makes fully
    // ordered).
    public static void Store8(byte* p, byte v) => Interlocked.Exchange(ref *p, v);
    public static void Store16(byte* p, ushort v) => Interlocked.Exchange(ref *(ushort*)p, v);
    public static void Store32(byte* p, uint v) => Interlocked.Exchange(ref *(uint*)p, v);
    public static void Store64(byte* p, ulong v) => Interlocked.Exchange(ref *(ulong*)p, v);

    // ---- read-modify-write: each returns the old value ----

    public static uint Add32(byte* p, uint v) => (uint)Interlocked.Add(ref *(int*)p, (int)v) - v;
    public static ulong Add64(byte* p, ulong v) => (ulong)Interlocked.Add(ref *(long*)p, (long)v) - v;
    public static uint Sub32(byte* p, uint v) => (uint)Interlocked.Add(ref *(int*)p, -(int)v) + v;
    public static ulong Sub64(byte* p, ulong v) => (ulong)Interlocked.Add(ref *(long*)p, -(long)v) + v;
    public static uint And32(byte* p, uint v) => Interlocked.And(ref *(uint*)p, v);
    public static ulong And64(byte* p, ulong v) => Interlocked.And(ref *(ulong*)p, v);
    public static uint Or32(byte* p, uint v) => Interlocked.Or(ref *(uint*)p, v);
    public static ulong Or64(byte* p, ulong v) => Interlocked.Or(ref *(ulong*)p, v);
    public static uint Xchg32(byte* p, uint v) => Interlocked.Exchange(ref *(uint*)p, v);
    public static ulong Xchg64(byte* p, ulong v) => Interlocked.Exchange(ref *(ulong*)p, v);
    public static uint Cmpxchg32(byte* p, uint expected, uint v) => Interlocked.CompareExchange(ref *(uint*)p, v, expected);
    public static ulong Cmpxchg64(byte* p, ulong expected, ulong v) => Interlocked.CompareExchange(ref *(ulong*)p, v, expected);

    public static uint Xor32(byte* p, uint v)
    {
        uint old;
        do old = Volatile.Read(ref *(uint*)p);
        while (Interlocked.CompareExchange(ref *(uint*)p, old ^ v, old) != old);
        return old;
    }

    public static ulong Xor64(byte* p, ulong v)
    {
        ulong old;
        do old = Volatile.Read(ref *(ulong*)p);
        while (Interlocked.CompareExchange(ref *(ulong*)p, old ^ v, old) != old);
        return old;
    }

    public static byte Add8(byte* p, byte v) => Rmw8(p, v, static (a, b) => (byte)(a + b));
    public static byte Sub8(byte* p, byte v) => Rmw8(p, v, static (a, b) => (byte)(a - b));
    public static byte And8(byte* p, byte v) => Rmw8(p, v, static (a, b) => (byte)(a & b));
    public static byte Or8(byte* p, byte v) => Rmw8(p, v, static (a, b) => (byte)(a | b));
    public static byte Xor8(byte* p, byte v) => Rmw8(p, v, static (a, b) => (byte)(a ^ b));
    public static byte Xchg8(byte* p, byte v) => Interlocked.Exchange(ref *p, v);
    public static byte Cmpxchg8(byte* p, byte expected, byte v) => Interlocked.CompareExchange(ref *p, v, expected);

    public static ushort Add16(byte* p, ushort v) => Rmw16(p, v, static (a, b) => (ushort)(a + b));
    public static ushort Sub16(byte* p, ushort v) => Rmw16(p, v, static (a, b) => (ushort)(a - b));
    public static ushort And16(byte* p, ushort v) => Rmw16(p, v, static (a, b) => (ushort)(a & b));
    public static ushort Or16(byte* p, ushort v) => Rmw16(p, v, static (a, b) => (ushort)(a | b));
    public static ushort Xor16(byte* p, ushort v) => Rmw16(p, v, static (a, b) => (ushort)(a ^ b));
    public static ushort Xchg16(byte* p, ushort v) => Interlocked.Exchange(ref *(ushort*)p, v);
    public static ushort Cmpxchg16(byte* p, ushort expected, ushort v) => Interlocked.CompareExchange(ref *(ushort*)p, v, expected);

    private static byte Rmw8(byte* p, byte v, Func<byte, byte, byte> f)
    {
        byte old;
        do old = Volatile.Read(ref *p);
        while (Interlocked.CompareExchange(ref *p, f(old, v), old) != old);
        return old;
    }

    private static ushort Rmw16(byte* p, ushort v, Func<ushort, ushort, ushort> f)
    {
        ushort old;
        do old = Volatile.Read(ref *(ushort*)p);
        while (Interlocked.CompareExchange(ref *(ushort*)p, f(old, v), old) != old);
        return old;
    }

    // ---- wait and notify ----

    /// <summary>A thread blocked in a wait. It sleeps on its own monitor, so a notify wakes only the threads it names.</summary>
    internal sealed class Waiter(nint address)
    {
        public readonly nint Address = address;
        public bool Woken;
    }

    // Waiters by address, in the order they came. A memory never moves, so its bytes' addresses identify them.
    private static readonly object s_lock = new();
    private static readonly Dictionary<nint, List<Waiter>> s_waiters = [];
    // Threads registered in s_waiters. A notify with none skips the lock: a waiter counts itself in before it reads
    // the value it waits on, and a notifier reads the count after the store it notifies of, both behind a full
    // fence, so either the waiter sees the new value or the notifier sees the waiter.
    private static int s_count;

    /// <summary>memory.atomic.wait32: 0 when woken, 1 when the value differs, 2 on timeout.</summary>
    public static int Wait32(LinearMemory mem, byte* p, int expected, long timeoutNs)
    {
        if (!mem.Shared) throw new WasmTrap(WasmTrap.ExpectedSharedMemory);
        if (mem.Scheduler is { } s) return s.Wait((nint)p, () => Volatile.Read(ref *(int*)p) == expected, timeoutNs);
        return Wait(p, timeoutNs, () => Volatile.Read(ref *(int*)p) == expected);
    }

    /// <summary>memory.atomic.wait64: 0 when woken, 1 when the value differs, 2 on timeout.</summary>
    public static int Wait64(LinearMemory mem, byte* p, long expected, long timeoutNs)
    {
        if (!mem.Shared) throw new WasmTrap(WasmTrap.ExpectedSharedMemory);
        if (mem.Scheduler is { } s) return s.Wait((nint)p, () => Volatile.Read(ref *(long*)p) == expected, timeoutNs);
        return Wait(p, timeoutNs, () => Volatile.Read(ref *(long*)p) == expected);
    }

    /// <summary>
    /// memory.atomic.wait32 of code translated with a step budget: <see cref="Wait32(LinearMemory, byte*, int, long)"/>
    /// that is also a point where <paramref name="steps"/>' <see cref="StepBudget.Interrupt"/> is noticed. An
    /// interrupt before the wait or during it (which ends the wait) stops the code with
    /// <see cref="WasmTrap.Interrupted"/>, so a thread parked in a guest's wait leaves at once rather than after
    /// a slice of steps it might never take.
    /// </summary>
    public static int Wait32(LinearMemory mem, byte* p, int expected, long timeoutNs, StepBudget steps)
    {
        if (!mem.Shared) throw new WasmTrap(WasmTrap.ExpectedSharedMemory);
        if (mem.Scheduler is { } s)
        {
            steps.ThrowIfInterrupted();
            int r = s.Wait((nint)p, () => Volatile.Read(ref *(int*)p) == expected, timeoutNs);
            steps.ThrowIfInterrupted();
            return r;
        }
        return Wait(p, timeoutNs, () => Volatile.Read(ref *(int*)p) == expected, steps);
    }

    /// <summary>memory.atomic.wait64 of code translated with a step budget (see <see cref="Wait32(LinearMemory, byte*, int, long, StepBudget)"/>).</summary>
    public static int Wait64(LinearMemory mem, byte* p, long expected, long timeoutNs, StepBudget steps)
    {
        if (!mem.Shared) throw new WasmTrap(WasmTrap.ExpectedSharedMemory);
        if (mem.Scheduler is { } s)
        {
            steps.ThrowIfInterrupted();
            int r = s.Wait((nint)p, () => Volatile.Read(ref *(long*)p) == expected, timeoutNs);
            steps.ThrowIfInterrupted();
            return r;
        }
        return Wait(p, timeoutNs, () => Volatile.Read(ref *(long*)p) == expected, steps);
    }

    /// <summary>
    /// Waits on the address <paramref name="p"/> of a shared memory as a guest's wait does, for an embedder's
    /// thread: while <paramref name="keepWaiting"/> holds, until a notify of that address (a guest's
    /// memory.atomic.notify or <see cref="Notify"/>) or the timeout (negative: none). The condition is checked once,
    /// after the waiter is registered, so a notify that follows any change it looks at is never missed. Returns as
    /// <see cref="Wait32"/> does: 0 when woken, 1 when the condition did not hold, 2 on timeout.
    /// </summary>
    /// <remarks>
    /// A host whose thread waits for either a guest's notify or an event of its own (another thread queues work and
    /// calls <see cref="Notify"/> after it) checks both in the condition.
    /// </remarks>
    public static int WaitWhile(LinearMemory mem, byte* p, Func<bool> keepWaiting, long timeoutNs)
    {
        ArgumentNullException.ThrowIfNull(keepWaiting);
        if (!mem.Shared) throw new WasmTrap(WasmTrap.ExpectedSharedMemory);
        return Wait(p, timeoutNs, keepWaiting);
    }

    private static int Wait(byte* p, long timeoutNs, Func<bool> equal, StepBudget steps)
    {
        steps.ThrowIfInterrupted();
        var w = new Waiter((nint)p);
        steps.Park(w);
        try
        {
            // An interrupt that came before Park saw no waiter: it is seen here, before the thread blocks.
            if (steps.Interrupting)
            {
                Cancel(w);
                return 0;
            }
            return Wait(w, timeoutNs, equal);
        }
        finally
        {
            steps.Park(null);
            steps.ThrowIfInterrupted();
        }
    }

    private static int Wait(byte* p, long timeoutNs, Func<bool> equal) => Wait(new Waiter((nint)p), timeoutNs, equal);

    private static int Wait(Waiter w, long timeoutNs, Func<bool> equal)
    {
        lock (s_lock)
        {
            if (w.Woken) return 0;
            if (!s_waiters.TryGetValue(w.Address, out var list)) s_waiters[w.Address] = list = [];
            list.Add(w);
            Interlocked.Increment(ref s_count);
            if (!equal())
            {
                Remove(w);
                return 1;
            }
        }
        long deadline = timeoutNs < 0 ? long.MaxValue : Stopwatch.GetTimestamp() + NsToTicks(timeoutNs);
        lock (w)
        {
            while (!w.Woken)
            {
                if (deadline == long.MaxValue)
                {
                    Monitor.Wait(w);
                    continue;
                }
                long left = deadline - Stopwatch.GetTimestamp();
                if (left <= 0) break;
                Monitor.Wait(w, TimeSpan.FromTicks(Math.Max(1, (long)(left * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency)))));
            }
            if (w.Woken) return 0;
        }
        lock (s_lock)
        {
            // A notify may have taken it between the timeout and here: then it was woken.
            if (w.Woken) return 0;
            Remove(w);
            return 2;
        }
    }

    private static long NsToTicks(long ns) =>
        (long)Math.Min(ns * (Stopwatch.Frequency / 1e9), long.MaxValue / 2);

    /// <summary>Takes a waiter out of the table; under <see cref="s_lock"/>.</summary>
    private static void Remove(Waiter w)
    {
        var list = s_waiters[w.Address];
        list.Remove(w);
        if (list.Count == 0) s_waiters.Remove(w.Address);
        Interlocked.Decrement(ref s_count);
    }

    /// <summary>memory.atomic.notify: wakes up to <paramref name="count"/> waiters, the earliest first; returns how many.</summary>
    public static int Notify(LinearMemory mem, byte* p, uint count)
    {
        if (!mem.Shared || count == 0) return 0;
        if (mem.Scheduler is { } s) return s.Notify((nint)p, count);
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref s_count) == 0) return 0;
        List<Waiter>? woken = null;
        lock (s_lock)
        {
            if (!s_waiters.TryGetValue((nint)p, out var list)) return 0;
            int n = (int)Math.Min(count, (uint)list.Count);
            woken = list.GetRange(0, n);
            list.RemoveRange(0, n);
            if (list.Count == 0) s_waiters.Remove((nint)p);
            foreach (var w in woken) w.Woken = true;
            Interlocked.Add(ref s_count, -n);
        }
        foreach (var w in woken) Wake(w);
        return woken.Count;
    }

    /// <summary>
    /// Wakes every thread waiting on an address of <paramref name="mem"/>, as a notify of each would: what an
    /// embedder that stops a guest calls, so that no thread stays blocked in it. Returns how many it woke.
    /// </summary>
    public static int NotifyAll(LinearMemory mem)
    {
        if (!mem.Shared) return 0;
        int scheduled = mem.Scheduler?.NotifyAll() ?? 0;
        nint start = (nint)mem.Base, end = start + (nint)Math.Min(mem.Limit, (ulong)nint.MaxValue - (ulong)start);
        List<Waiter> woken = [];
        lock (s_lock)
        {
            foreach (var (address, list) in s_waiters.ToArray())
            {
                if (address < start || address >= end) continue;
                woken.AddRange(list);
                s_waiters.Remove(address);
            }
            foreach (var w in woken) w.Woken = true;
            Interlocked.Add(ref s_count, -woken.Count);
        }
        foreach (var w in woken) Wake(w);
        return scheduled + woken.Count;
    }

    /// <summary>Ends <paramref name="w"/>'s wait as a notify would, whether it is registered yet or not.</summary>
    internal static void Cancel(Waiter w)
    {
        lock (s_lock)
        {
            if (w.Woken) return;
            if (s_waiters.TryGetValue(w.Address, out var list) && list.Contains(w)) Remove(w);
            w.Woken = true;
        }
        Wake(w);
    }

    private static void Wake(Waiter w)
    {
        lock (w) Monitor.Pulse(w);
    }
}

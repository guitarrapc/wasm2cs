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
    public static void Store8(byte* p, byte v) => Volatile.Write(ref *p, v);
    public static void Store16(byte* p, ushort v) => Volatile.Write(ref *(ushort*)p, v);
    public static void Store32(byte* p, uint v) => Volatile.Write(ref *(uint*)p, v);
    public static void Store64(byte* p, ulong v) => Volatile.Write(ref *(ulong*)p, v);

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

    private sealed class Waiter
    {
        public bool Woken;
    }

    // Waiters by address. A memory never moves, so its bytes' addresses identify them.
    private static readonly Dictionary<nint, List<Waiter>> s_waiters = [];

    /// <summary>memory.atomic.wait32: 0 when woken, 1 when the value differs, 2 on timeout.</summary>
    public static int Wait32(LinearMemory mem, byte* p, int expected, long timeoutNs) =>
        Wait(mem, p, timeoutNs, () => Volatile.Read(ref *(int*)p) == expected);

    /// <summary>memory.atomic.wait64: 0 when woken, 1 when the value differs, 2 on timeout.</summary>
    public static int Wait64(LinearMemory mem, byte* p, long expected, long timeoutNs) =>
        Wait(mem, p, timeoutNs, () => Volatile.Read(ref *(long*)p) == expected);

    private static int Wait(LinearMemory mem, byte* p, long timeoutNs, Func<bool> equal)
    {
        if (!mem.Shared) throw new WasmTrap(WasmTrap.ExpectedSharedMemory);
        var w = new Waiter();
        nint key = (nint)p;
        lock (s_waiters)
        {
            // Under the lock notify takes, so a notify after the check cannot be missed.
            if (!equal()) return 1;
            if (!s_waiters.TryGetValue(key, out var list)) s_waiters[key] = list = [];
            list.Add(w);
            var deadline = timeoutNs < 0 ? (DateTime?)null : DateTime.UtcNow.AddTicks(Math.Min(timeoutNs / 100, TimeSpan.MaxValue.Ticks / 2));
            while (!w.Woken)
            {
                if (deadline is { } d)
                {
                    var left = d - DateTime.UtcNow;
                    if (left <= TimeSpan.Zero || !Monitor.Wait(s_waiters, left))
                    {
                        if (w.Woken) break;
                        list.Remove(w);
                        if (list.Count == 0) s_waiters.Remove(key);
                        return 2;
                    }
                }
                else
                {
                    Monitor.Wait(s_waiters);
                }
            }
            return 0;
        }
    }

    /// <summary>memory.atomic.notify: wakes up to <paramref name="count"/> waiters; returns how many.</summary>
    public static int Notify(LinearMemory mem, byte* p, uint count)
    {
        if (!mem.Shared) return 0;
        lock (s_waiters)
        {
            if (!s_waiters.TryGetValue((nint)p, out var list)) return 0;
            int n = 0;
            while (n < count && list.Count > 0)
            {
                list[0].Woken = true;
                list.RemoveAt(0);
                n++;
            }
            if (list.Count == 0) s_waiters.Remove((nint)p);
            if (n > 0) Monitor.PulseAll(s_waiters);
            return n;
        }
    }
}

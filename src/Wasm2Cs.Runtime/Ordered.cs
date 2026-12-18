using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics.Arm;

namespace Wasm2Cs.Runtime;

/// <summary>
/// The plain loads and stores of code translated with <c>--ordered-memory</c>: on arm64 an acquire
/// load (LDAPR/LDAR) and a release store (STLR), so that threads sharing a memory see one
/// another's accesses in the order x86 gives (a total store order, without its store-to-load
/// ordering); on other hosts the plain access. The acquire and release forms need natural
/// alignment: a misaligned access is the plain one after a full barrier (store) or before one
/// (load), which orders it the same way.
/// </summary>
public static unsafe class Ordered
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte Load(byte* p) => AdvSimd.IsSupported ? Volatile.Read(ref *p) : *p;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(byte* p, byte v)
    {
        if (AdvSimd.IsSupported) Volatile.Write(ref *p, v);
        else *p = v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static sbyte Load(sbyte* p) => AdvSimd.IsSupported ? Volatile.Read(ref *p) : *p;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(sbyte* p, sbyte v)
    {
        if (AdvSimd.IsSupported) Volatile.Write(ref *p, v);
        else *p = v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ushort Load(ushort* p)
    {
        if (!AdvSimd.IsSupported) return *p;
        if (((nuint)p & 1) == 0) return Volatile.Read(ref *p);
        return Misaligned(p);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(ushort* p, ushort v)
    {
        if (!AdvSimd.IsSupported) *p = v;
        else if (((nuint)p & 1) == 0) Volatile.Write(ref *p, v);
        else Misaligned(p, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static short Load(short* p)
    {
        if (!AdvSimd.IsSupported) return *p;
        if (((nuint)p & 1) == 0) return Volatile.Read(ref *p);
        return Misaligned(p);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(short* p, short v)
    {
        if (!AdvSimd.IsSupported) *p = v;
        else if (((nuint)p & 1) == 0) Volatile.Write(ref *p, v);
        else Misaligned(p, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Load(uint* p)
    {
        if (!AdvSimd.IsSupported) return *p;
        if (((nuint)p & 3) == 0) return Volatile.Read(ref *p);
        return Misaligned(p);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(uint* p, uint v)
    {
        if (!AdvSimd.IsSupported) *p = v;
        else if (((nuint)p & 3) == 0) Volatile.Write(ref *p, v);
        else Misaligned(p, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Load(int* p)
    {
        if (!AdvSimd.IsSupported) return *p;
        if (((nuint)p & 3) == 0) return Volatile.Read(ref *p);
        return Misaligned(p);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(int* p, int v)
    {
        if (!AdvSimd.IsSupported) *p = v;
        else if (((nuint)p & 3) == 0) Volatile.Write(ref *p, v);
        else Misaligned(p, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Load(ulong* p)
    {
        if (!AdvSimd.IsSupported) return *p;
        if (((nuint)p & 7) == 0) return Volatile.Read(ref *p);
        return Misaligned(p);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(ulong* p, ulong v)
    {
        if (!AdvSimd.IsSupported) *p = v;
        else if (((nuint)p & 7) == 0) Volatile.Write(ref *p, v);
        else Misaligned(p, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Load(long* p)
    {
        if (!AdvSimd.IsSupported) return *p;
        if (((nuint)p & 7) == 0) return Volatile.Read(ref *p);
        return Misaligned(p);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(long* p, long v)
    {
        if (!AdvSimd.IsSupported) *p = v;
        else if (((nuint)p & 7) == 0) Volatile.Write(ref *p, v);
        else Misaligned(p, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Load(float* p)
    {
        if (!AdvSimd.IsSupported) return *p;
        if (((nuint)p & 3) == 0) return Volatile.Read(ref *p);
        return Misaligned(p);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(float* p, float v)
    {
        if (!AdvSimd.IsSupported) *p = v;
        else if (((nuint)p & 3) == 0) Volatile.Write(ref *p, v);
        else Misaligned(p, v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Load(double* p)
    {
        if (!AdvSimd.IsSupported) return *p;
        if (((nuint)p & 7) == 0) return Volatile.Read(ref *p);
        return Misaligned(p);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(double* p, double v)
    {
        if (!AdvSimd.IsSupported) *p = v;
        else if (((nuint)p & 7) == 0) Volatile.Write(ref *p, v);
        else Misaligned(p, v);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T Misaligned<T>(T* p) where T : unmanaged
    {
        T v = Unsafe.ReadUnaligned<T>(p);
        Interlocked.MemoryBarrier();
        return v;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Misaligned<T>(T* p, T v) where T : unmanaged
    {
        Interlocked.MemoryBarrier();
        Unsafe.WriteUnaligned(p, v);
    }
}

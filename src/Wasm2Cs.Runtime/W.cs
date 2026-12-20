using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Wasm2Cs.Runtime;

/// <summary>Helpers that generated code calls (imported with <c>using static</c>).</summary>
public static unsafe class W
{
    // ---- traps ----

    public static WasmTrap Unreachable() => new(WasmTrap.Unreachable);

    [DoesNotReturn]
    public static void Trap(string message) => throw new WasmTrap(message);

    [DoesNotReturn]
    public static T Trap<T>(string message) => throw new WasmTrap(message);

    // ---- function references ----

    /// <summary>The function call_ref calls: traps on null.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static FuncRef CallRef(object? r) => r as FuncRef ?? throw new WasmTrap(WasmTrap.NullFunctionReference);

    /// <summary>ref.as_non_null: traps on null.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static object NonNull(object? r) => r ?? throw new WasmTrap(WasmTrap.NullReference);

    // ---- integer arithmetic ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int RemS(int a, int b) => b == -1 ? 0 : a % b;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long RemS(long a, long b) => b == -1 ? 0 : a % b;

    /// <summary>Signed division by the constant -1.</summary>
    public static int DivS32(int a) => a == int.MinValue ? throw new WasmTrap(WasmTrap.IntegerOverflow) : -a;

    /// <summary>Signed division by the constant -1.</summary>
    public static long DivS64(long a) => a == long.MinValue ? throw new WasmTrap(WasmTrap.IntegerOverflow) : -a;

    public static int DivZero32() => throw new WasmTrap(WasmTrap.IntegerDivideByZero);
    public static long DivZero64() => throw new WasmTrap(WasmTrap.IntegerDivideByZero);

    // ---- trapping float to integer conversions ----

    public static int I32TruncS(float x)
    {
        if (float.IsNaN(x)) Trap(WasmTrap.InvalidConversion);
        if (x >= 2147483648f || x < -2147483648f) Trap(WasmTrap.IntegerOverflow);
        return (int)x;
    }

    public static int I32TruncU(float x)
    {
        if (float.IsNaN(x)) Trap(WasmTrap.InvalidConversion);
        if (x >= 4294967296f || x <= -1f) Trap(WasmTrap.IntegerOverflow);
        return (int)(uint)x;
    }

    public static int I32TruncS(double x)
    {
        if (double.IsNaN(x)) Trap(WasmTrap.InvalidConversion);
        if (x >= 2147483648d || x <= -2147483649d) Trap(WasmTrap.IntegerOverflow);
        return (int)x;
    }

    public static int I32TruncU(double x)
    {
        if (double.IsNaN(x)) Trap(WasmTrap.InvalidConversion);
        if (x >= 4294967296d || x <= -1d) Trap(WasmTrap.IntegerOverflow);
        return (int)(uint)x;
    }

    public static long I64TruncS(float x)
    {
        if (float.IsNaN(x)) Trap(WasmTrap.InvalidConversion);
        if (x >= 9223372036854775808f || x < -9223372036854775808f) Trap(WasmTrap.IntegerOverflow);
        return (long)x;
    }

    public static long I64TruncU(float x)
    {
        if (float.IsNaN(x)) Trap(WasmTrap.InvalidConversion);
        if (x >= 18446744073709551616f || x <= -1f) Trap(WasmTrap.IntegerOverflow);
        return (long)(ulong)x;
    }

    public static long I64TruncS(double x)
    {
        if (double.IsNaN(x)) Trap(WasmTrap.InvalidConversion);
        if (x >= 9223372036854775808d || x < -9223372036854775808d) Trap(WasmTrap.IntegerOverflow);
        return (long)x;
    }

    public static long I64TruncU(double x)
    {
        if (double.IsNaN(x)) Trap(WasmTrap.InvalidConversion);
        if (x >= 18446744073709551616d || x <= -1d) Trap(WasmTrap.IntegerOverflow);
        return (long)(ulong)x;
    }

    // ---- float helpers with wasm semantics ----

    // Rounding: a NaN result must be quiet (arithmetic). Optimized code rounds in hardware, which
    // quiets a signaling NaN, but where the JIT does not expand the call (Tier0, a delegate) it
    // reaches the C library, and the macOS one returns a signaling NaN as is. x + x quiets it.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Ceil(float x) => float.IsNaN(x) ? x + x : MathF.Ceiling(x);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Floor(float x) => float.IsNaN(x) ? x + x : MathF.Floor(x);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Trunc(float x) => float.IsNaN(x) ? x + x : MathF.Truncate(x);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Nearest(float x) => float.IsNaN(x) ? x + x : MathF.Round(x, MidpointRounding.ToEven);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Ceil(double x) => double.IsNaN(x) ? x + x : Math.Ceiling(x);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Floor(double x) => double.IsNaN(x) ? x + x : Math.Floor(x);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Trunc(double x) => double.IsNaN(x) ? x + x : Math.Truncate(x);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Nearest(double x) => double.IsNaN(x) ? x + x : Math.Round(x, MidpointRounding.ToEven);

    // NaN results must be quiet (arithmetic) NaNs: Math.Min/Max return a NaN operand as is, and
    // the JIT may fold float→double→float away, so these quiet them explicitly.

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Min(float a, float b) => float.IsNaN(a) || float.IsNaN(b) ? a + b : Math.Min(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Max(float a, float b) => float.IsNaN(a) || float.IsNaN(b) ? a + b : Math.Max(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Min(double a, double b) => double.IsNaN(a) || double.IsNaN(b) ? a + b : Math.Min(a, b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double Max(double a, double b) => double.IsNaN(a) || double.IsNaN(b) ? a + b : Math.Max(a, b);

    public static double Promote(float x) =>
        float.IsNaN(x) ? BitConverter.Int64BitsToDouble(BitConverter.DoubleToInt64Bits(x) | 0x0008000000000000) : x;

    public static float Demote(double x) =>
        double.IsNaN(x) ? BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits((float)x) | 0x00400000) : (float)x;

    // ---- memory ----

    /// <summary>The address of an access of <paramref name="size"/> bytes, bounds checked.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte* Ea(LinearMemory mem, uint addr, ulong offset, ulong size)
    {
        ulong ea = addr + offset;
        if (ea + size > mem.Size) Trap(WasmTrap.MemoryOutOfBounds);
        return mem.Base + ea;
    }

    /// <summary>
    /// The address of an access of <paramref name="size"/> bytes to a memory at <paramref name="mem"/>
    /// whose size the caller keeps in a local, <paramref name="memSize"/> (a memory no other thread
    /// grows, reread after every call), bounds checked.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte* EaS(byte* mem, ulong memSize, uint addr, ulong offset, ulong size)
    {
        ulong ea = addr + offset;
        if (ea + size > memSize) Trap(WasmTrap.MemoryOutOfBounds);
        return mem + ea;
    }

    /// <summary><see cref="EaS"/> for a 64-bit memory.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte* Ea64S(byte* mem, ulong memSize, ulong addr, ulong offset, ulong size)
    {
        ulong ea = addr + offset;
        if (ea < addr || size > memSize || ea > memSize - size) Trap(WasmTrap.MemoryOutOfBounds);
        return mem + ea;
    }

    /// <summary>The address of an access to a 64-bit memory, bounds checked.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte* Ea64(LinearMemory mem, ulong addr, ulong offset, ulong size)
    {
        ulong ea = addr + offset;
        ulong limit = mem.Size;
        if (ea < addr || size > limit || ea > limit - size) Trap(WasmTrap.MemoryOutOfBounds);
        return mem.Base + ea;
    }

    /// <summary>
    /// The address of an access to a guarded 64-bit memory at <paramref name="mem"/> whose
    /// reservation ends at <paramref name="limit"/>: one compare of the address, the guard covering
    /// the offset and width; an access past the committed size faults in the guard or the
    /// reservation, and the fault is the trap.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte* Ea64G(byte* mem, ulong limit, ulong addr, ulong offset, ulong size)
    {
        if (offset + size <= LinearMemory.Guard64)
        {
            if (addr >= limit) Trap(WasmTrap.MemoryOutOfBounds);
        }
        else
        {
            ulong ea = addr + offset;
            if (ea < addr || size > limit || ea > limit - size) Trap(WasmTrap.MemoryOutOfBounds);
        }
        return mem + addr + offset;
    }

    private static bool InBounds(ulong addr, ulong n, ulong size) => n <= size && addr <= size - n;

    public static void Fill(LinearMemory mem, ulong dst, int value, ulong n)
    {
        if (!InBounds(dst, n, mem.Size)) Trap(WasmTrap.MemoryOutOfBounds);
        if ((byte)value == 0) mem.Zero(dst, n);
        else NativeMemory.Fill(mem.Base + dst, (nuint)n, (byte)value);
    }

    public static void Copy(LinearMemory dstMem, ulong dst, LinearMemory srcMem, ulong src, ulong n)
    {
        if (!InBounds(dst, n, dstMem.Size) || !InBounds(src, n, srcMem.Size)) Trap(WasmTrap.MemoryOutOfBounds);
        Buffer.MemoryCopy(srcMem.Base + src, dstMem.Base + dst, n, n);
    }

    /// <summary>memory.init from a data segment (<c>null</c> once dropped).</summary>
    public static void Init(LinearMemory mem, ulong dst, byte[]? data, uint src, uint n)
    {
        ulong len = (ulong)(data?.Length ?? 0);
        if ((ulong)src + n > len || !InBounds(dst, n, mem.Size)) Trap(WasmTrap.MemoryOutOfBounds);
        if (n == 0) return;
        fixed (byte* p = &data![src])
            Buffer.MemoryCopy(p, mem.Base + dst, n, n);
    }

    /// <summary>memory.init from a data segment (empty once dropped).</summary>
    public static void Init(LinearMemory mem, ulong dst, ReadOnlyMemory<byte> data, uint src, uint n)
    {
        if ((ulong)src + n > (ulong)data.Length || !InBounds(dst, n, mem.Size)) Trap(WasmTrap.MemoryOutOfBounds);
        if (n == 0) return;
        data.Span.Slice((int)src, (int)n).CopyTo(new Span<byte>(mem.Base + dst, (int)n));
    }

    /// <summary>Writes an active data segment at instantiation.</summary>
    public static void InitActive(LinearMemory mem, ulong dst, ReadOnlySpan<byte> data)
    {
        if (!InBounds(dst, (ulong)data.Length, mem.Size)) Trap(WasmTrap.MemoryOutOfBounds);
        data.CopyTo(new Span<byte>(mem.Base + dst, data.Length));
    }

    /// <summary>
    /// Writes a run of active data segments at instantiation, in order: their bytes follow one
    /// another in <paramref name="data"/>, and <paramref name="dstLen"/> holds each one's address
    /// and length. One call in place of a statement per segment keeps the constructor small.
    /// </summary>
    public static void InitActiveRun(LinearMemory mem, ReadOnlySpan<byte> data, ReadOnlySpan<uint> dstLen)
    {
        for (int i = 0; i + 1 < dstLen.Length; i += 2)
        {
            int n = (int)dstLen[i + 1];
            InitActive(mem, dstLen[i], data[..n]);
            data = data[n..];
        }
    }

    /// <summary><see cref="InitActiveRun"/> for a 64-bit memory.</summary>
    public static void InitActiveRun64(LinearMemory mem, ReadOnlySpan<byte> data, ReadOnlySpan<ulong> dstLen)
    {
        for (int i = 0; i + 1 < dstLen.Length; i += 2)
        {
            int n = (int)dstLen[i + 1];
            InitActive(mem, dstLen[i], data[..n]);
            data = data[n..];
        }
    }

    // ---- tables ----

    public static void TableInitActive(Table t, uint dst, object?[] items)
    {
        if ((ulong)dst + (ulong)items.Length > t.Size) Trap(WasmTrap.TableOutOfBounds);
        t.Init(dst, items, 0, (uint)items.Length);
    }

    public static int RefIsNull(object? r) => r is null ? 1 : 0;
}

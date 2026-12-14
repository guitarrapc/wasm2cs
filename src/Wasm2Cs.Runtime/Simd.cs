using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Wasm2Cs.Runtime;

/// <summary>
/// The fixed-width SIMD instructions (v128). A v128 value is a <c>Vector128&lt;byte&gt;</c>;
/// each operation reinterprets it as the lanes it works on. Operations whose .NET counterpart
/// has the same semantics on every platform use it; the others work lane by lane.
/// </summary>
public static unsafe class Simd
{
    // ---- constants and memory ----

    public static Vector128<byte> Const(ulong lo, ulong hi) => Vector128.Create(lo, hi).AsByte();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector128<byte> Load(byte* p) => Unsafe.ReadUnaligned<Vector128<byte>>(p);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Store(byte* p, Vector128<byte> v) => Unsafe.WriteUnaligned(p, v);

    public static Vector128<byte> Load8x8S(byte* p) => Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<long>(p)).AsSByte()).AsByte();
    public static Vector128<byte> Load8x8U(byte* p) => Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<long>(p)).AsByte()).AsByte();
    public static Vector128<byte> Load16x4S(byte* p) => Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<long>(p)).AsInt16()).AsByte();
    public static Vector128<byte> Load16x4U(byte* p) => Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<long>(p)).AsUInt16()).AsByte();
    public static Vector128<byte> Load32x2S(byte* p) => Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<long>(p)).AsInt32()).AsByte();
    public static Vector128<byte> Load32x2U(byte* p) => Vector128.WidenLower(Vector128.CreateScalar(Unsafe.ReadUnaligned<long>(p)).AsUInt32()).AsByte();
    public static Vector128<byte> Load8Splat(byte* p) => Vector128.Create(*p);
    public static Vector128<byte> Load16Splat(byte* p) => Vector128.Create(Unsafe.ReadUnaligned<ushort>(p)).AsByte();
    public static Vector128<byte> Load32Splat(byte* p) => Vector128.Create(Unsafe.ReadUnaligned<uint>(p)).AsByte();
    public static Vector128<byte> Load64Splat(byte* p) => Vector128.Create(Unsafe.ReadUnaligned<ulong>(p)).AsByte();
    public static Vector128<byte> Load32Zero(byte* p) => Vector128.CreateScalar(Unsafe.ReadUnaligned<uint>(p)).AsByte();
    public static Vector128<byte> Load64Zero(byte* p) => Vector128.CreateScalar(Unsafe.ReadUnaligned<ulong>(p)).AsByte();

    public static Vector128<byte> Load8Lane(byte* p, Vector128<byte> v, int lane) => v.WithElement(lane, *p);
    public static Vector128<byte> Load16Lane(byte* p, Vector128<byte> v, int lane) => v.AsUInt16().WithElement(lane, Unsafe.ReadUnaligned<ushort>(p)).AsByte();
    public static Vector128<byte> Load32Lane(byte* p, Vector128<byte> v, int lane) => v.AsUInt32().WithElement(lane, Unsafe.ReadUnaligned<uint>(p)).AsByte();
    public static Vector128<byte> Load64Lane(byte* p, Vector128<byte> v, int lane) => v.AsUInt64().WithElement(lane, Unsafe.ReadUnaligned<ulong>(p)).AsByte();
    public static void Store8Lane(byte* p, Vector128<byte> v, int lane) => *p = v.GetElement(lane);
    public static void Store16Lane(byte* p, Vector128<byte> v, int lane) => Unsafe.WriteUnaligned(p, v.AsUInt16().GetElement(lane));
    public static void Store32Lane(byte* p, Vector128<byte> v, int lane) => Unsafe.WriteUnaligned(p, v.AsUInt32().GetElement(lane));
    public static void Store64Lane(byte* p, Vector128<byte> v, int lane) => Unsafe.WriteUnaligned(p, v.AsUInt64().GetElement(lane));

    // ---- shuffles, splats, lanes ----

    public static Vector128<byte> Shuffle(Vector128<byte> a, Vector128<byte> b, ulong lo, ulong hi)
    {
        var idx = Vector128.Create(lo, hi).AsByte();
        Vector128<byte> r = default;
        for (int i = 0; i < 16; i++)
        {
            int k = idx.GetElement(i);
            r = r.WithElement(i, k < 16 ? a.GetElement(k) : b.GetElement(k - 16));
        }
        return r;
    }

    public static Vector128<byte> Swizzle(Vector128<byte> a, Vector128<byte> s)
    {
        Vector128<byte> r = default;
        for (int i = 0; i < 16; i++)
        {
            int k = s.GetElement(i);
            r = r.WithElement(i, k < 16 ? a.GetElement(k) : (byte)0);
        }
        return r;
    }

    public static Vector128<byte> SplatI8(int x) => Vector128.Create((byte)x);
    public static Vector128<byte> SplatI16(int x) => Vector128.Create((short)x).AsByte();
    public static Vector128<byte> SplatI32(int x) => Vector128.Create(x).AsByte();
    public static Vector128<byte> SplatI64(long x) => Vector128.Create(x).AsByte();
    public static Vector128<byte> SplatF32(float x) => Vector128.Create(x).AsByte();
    public static Vector128<byte> SplatF64(double x) => Vector128.Create(x).AsByte();

    public static int ExtractI8S(Vector128<byte> v, int lane) => v.AsSByte().GetElement(lane);
    public static int ExtractI8U(Vector128<byte> v, int lane) => v.GetElement(lane);
    public static int ExtractI16S(Vector128<byte> v, int lane) => v.AsInt16().GetElement(lane);
    public static int ExtractI16U(Vector128<byte> v, int lane) => v.AsUInt16().GetElement(lane);
    public static int ExtractI32(Vector128<byte> v, int lane) => v.AsInt32().GetElement(lane);
    public static long ExtractI64(Vector128<byte> v, int lane) => v.AsInt64().GetElement(lane);
    public static float ExtractF32(Vector128<byte> v, int lane) => v.AsSingle().GetElement(lane);
    public static double ExtractF64(Vector128<byte> v, int lane) => v.AsDouble().GetElement(lane);

    public static Vector128<byte> ReplaceI8(Vector128<byte> v, int lane, int x) => v.WithElement(lane, (byte)x);
    public static Vector128<byte> ReplaceI16(Vector128<byte> v, int lane, int x) => v.AsInt16().WithElement(lane, (short)x).AsByte();
    public static Vector128<byte> ReplaceI32(Vector128<byte> v, int lane, int x) => v.AsInt32().WithElement(lane, x).AsByte();
    public static Vector128<byte> ReplaceI64(Vector128<byte> v, int lane, long x) => v.AsInt64().WithElement(lane, x).AsByte();
    public static Vector128<byte> ReplaceF32(Vector128<byte> v, int lane, float x) => v.AsSingle().WithElement(lane, x).AsByte();
    public static Vector128<byte> ReplaceF64(Vector128<byte> v, int lane, double x) => v.AsDouble().WithElement(lane, x).AsByte();

    // ---- comparisons ----

    public static Vector128<byte> I8Eq(Vector128<byte> a, Vector128<byte> b) => Vector128.Equals(a, b);
    public static Vector128<byte> I8Ne(Vector128<byte> a, Vector128<byte> b) => ~Vector128.Equals(a, b);
    public static Vector128<byte> I8LtS(Vector128<byte> a, Vector128<byte> b) => Vector128.LessThan(a.AsSByte(), b.AsSByte()).AsByte();
    public static Vector128<byte> I8LtU(Vector128<byte> a, Vector128<byte> b) => Vector128.LessThan(a, b);
    public static Vector128<byte> I8GtS(Vector128<byte> a, Vector128<byte> b) => Vector128.GreaterThan(a.AsSByte(), b.AsSByte()).AsByte();
    public static Vector128<byte> I8GtU(Vector128<byte> a, Vector128<byte> b) => Vector128.GreaterThan(a, b);
    public static Vector128<byte> I8LeS(Vector128<byte> a, Vector128<byte> b) => Vector128.LessThanOrEqual(a.AsSByte(), b.AsSByte()).AsByte();
    public static Vector128<byte> I8LeU(Vector128<byte> a, Vector128<byte> b) => Vector128.LessThanOrEqual(a, b);
    public static Vector128<byte> I8GeS(Vector128<byte> a, Vector128<byte> b) => Vector128.GreaterThanOrEqual(a.AsSByte(), b.AsSByte()).AsByte();
    public static Vector128<byte> I8GeU(Vector128<byte> a, Vector128<byte> b) => Vector128.GreaterThanOrEqual(a, b);

    public static Vector128<byte> I16Eq(Vector128<byte> a, Vector128<byte> b) => Vector128.Equals(a.AsInt16(), b.AsInt16()).AsByte();
    public static Vector128<byte> I16Ne(Vector128<byte> a, Vector128<byte> b) => (~Vector128.Equals(a.AsInt16(), b.AsInt16())).AsByte();
    public static Vector128<byte> I16LtS(Vector128<byte> a, Vector128<byte> b) => Vector128.LessThan(a.AsInt16(), b.AsInt16()).AsByte();
    public static Vector128<byte> I16LtU(Vector128<byte> a, Vector128<byte> b) => Vector128.LessThan(a.AsUInt16(), b.AsUInt16()).AsByte();
    public static Vector128<byte> I16GtS(Vector128<byte> a, Vector128<byte> b) => Vector128.GreaterThan(a.AsInt16(), b.AsInt16()).AsByte();
    public static Vector128<byte> I16GtU(Vector128<byte> a, Vector128<byte> b) => Vector128.GreaterThan(a.AsUInt16(), b.AsUInt16()).AsByte();
    public static Vector128<byte> I16LeS(Vector128<byte> a, Vector128<byte> b) => Vector128.LessThanOrEqual(a.AsInt16(), b.AsInt16()).AsByte();
    public static Vector128<byte> I16LeU(Vector128<byte> a, Vector128<byte> b) => Vector128.LessThanOrEqual(a.AsUInt16(), b.AsUInt16()).AsByte();
    public static Vector128<byte> I16GeS(Vector128<byte> a, Vector128<byte> b) => Vector128.GreaterThanOrEqual(a.AsInt16(), b.AsInt16()).AsByte();
    public static Vector128<byte> I16GeU(Vector128<byte> a, Vector128<byte> b) => Vector128.GreaterThanOrEqual(a.AsUInt16(), b.AsUInt16()).AsByte();

    public static Vector128<byte> I32Eq(Vector128<byte> a, Vector128<byte> b) => Vector128.Equals(a.AsInt32(), b.AsInt32()).AsByte();
    public static Vector128<byte> I32Ne(Vector128<byte> a, Vector128<byte> b) => (~Vector128.Equals(a.AsInt32(), b.AsInt32())).AsByte();
    public static Vector128<byte> I32LtS(Vector128<byte> a, Vector128<byte> b) => Vector128.LessThan(a.AsInt32(), b.AsInt32()).AsByte();
    public static Vector128<byte> I32LtU(Vector128<byte> a, Vector128<byte> b) => Vector128.LessThan(a.AsUInt32(), b.AsUInt32()).AsByte();
    public static Vector128<byte> I32GtS(Vector128<byte> a, Vector128<byte> b) => Vector128.GreaterThan(a.AsInt32(), b.AsInt32()).AsByte();
    public static Vector128<byte> I32GtU(Vector128<byte> a, Vector128<byte> b) => Vector128.GreaterThan(a.AsUInt32(), b.AsUInt32()).AsByte();
    public static Vector128<byte> I32LeS(Vector128<byte> a, Vector128<byte> b) => Vector128.LessThanOrEqual(a.AsInt32(), b.AsInt32()).AsByte();
    public static Vector128<byte> I32LeU(Vector128<byte> a, Vector128<byte> b) => Vector128.LessThanOrEqual(a.AsUInt32(), b.AsUInt32()).AsByte();
    public static Vector128<byte> I32GeS(Vector128<byte> a, Vector128<byte> b) => Vector128.GreaterThanOrEqual(a.AsInt32(), b.AsInt32()).AsByte();
    public static Vector128<byte> I32GeU(Vector128<byte> a, Vector128<byte> b) => Vector128.GreaterThanOrEqual(a.AsUInt32(), b.AsUInt32()).AsByte();

    public static Vector128<byte> I64Eq(Vector128<byte> a, Vector128<byte> b) => Vector128.Equals(a.AsInt64(), b.AsInt64()).AsByte();
    public static Vector128<byte> I64Ne(Vector128<byte> a, Vector128<byte> b) => (~Vector128.Equals(a.AsInt64(), b.AsInt64())).AsByte();
    public static Vector128<byte> I64LtS(Vector128<byte> a, Vector128<byte> b) => Vector128.LessThan(a.AsInt64(), b.AsInt64()).AsByte();
    public static Vector128<byte> I64GtS(Vector128<byte> a, Vector128<byte> b) => Vector128.GreaterThan(a.AsInt64(), b.AsInt64()).AsByte();
    public static Vector128<byte> I64LeS(Vector128<byte> a, Vector128<byte> b) => Vector128.LessThanOrEqual(a.AsInt64(), b.AsInt64()).AsByte();
    public static Vector128<byte> I64GeS(Vector128<byte> a, Vector128<byte> b) => Vector128.GreaterThanOrEqual(a.AsInt64(), b.AsInt64()).AsByte();

    public static Vector128<byte> F32Eq(Vector128<byte> a, Vector128<byte> b) => Vector128.Equals(a.AsSingle(), b.AsSingle()).AsByte();
    public static Vector128<byte> F32Ne(Vector128<byte> a, Vector128<byte> b) => (~Vector128.Equals(a.AsSingle(), b.AsSingle())).AsByte();
    public static Vector128<byte> F32Lt(Vector128<byte> a, Vector128<byte> b) => Vector128.LessThan(a.AsSingle(), b.AsSingle()).AsByte();
    public static Vector128<byte> F32Gt(Vector128<byte> a, Vector128<byte> b) => Vector128.GreaterThan(a.AsSingle(), b.AsSingle()).AsByte();
    public static Vector128<byte> F32Le(Vector128<byte> a, Vector128<byte> b) => Vector128.LessThanOrEqual(a.AsSingle(), b.AsSingle()).AsByte();
    public static Vector128<byte> F32Ge(Vector128<byte> a, Vector128<byte> b) => Vector128.GreaterThanOrEqual(a.AsSingle(), b.AsSingle()).AsByte();

    public static Vector128<byte> F64Eq(Vector128<byte> a, Vector128<byte> b) => Vector128.Equals(a.AsDouble(), b.AsDouble()).AsByte();
    public static Vector128<byte> F64Ne(Vector128<byte> a, Vector128<byte> b) => (~Vector128.Equals(a.AsDouble(), b.AsDouble())).AsByte();
    public static Vector128<byte> F64Lt(Vector128<byte> a, Vector128<byte> b) => Vector128.LessThan(a.AsDouble(), b.AsDouble()).AsByte();
    public static Vector128<byte> F64Gt(Vector128<byte> a, Vector128<byte> b) => Vector128.GreaterThan(a.AsDouble(), b.AsDouble()).AsByte();
    public static Vector128<byte> F64Le(Vector128<byte> a, Vector128<byte> b) => Vector128.LessThanOrEqual(a.AsDouble(), b.AsDouble()).AsByte();
    public static Vector128<byte> F64Ge(Vector128<byte> a, Vector128<byte> b) => Vector128.GreaterThanOrEqual(a.AsDouble(), b.AsDouble()).AsByte();

    // ---- bitwise ----

    public static Vector128<byte> Not(Vector128<byte> a) => ~a;
    public static Vector128<byte> And(Vector128<byte> a, Vector128<byte> b) => a & b;
    public static Vector128<byte> AndNot(Vector128<byte> a, Vector128<byte> b) => Vector128.AndNot(a, b);
    public static Vector128<byte> Or(Vector128<byte> a, Vector128<byte> b) => a | b;
    public static Vector128<byte> Xor(Vector128<byte> a, Vector128<byte> b) => a ^ b;
    public static Vector128<byte> BitSelect(Vector128<byte> a, Vector128<byte> b, Vector128<byte> c) => (a & c) | Vector128.AndNot(b, c);
    public static int AnyTrue(Vector128<byte> a) => a != Vector128<byte>.Zero ? 1 : 0;

    public static int I8AllTrue(Vector128<byte> a) => Vector128.EqualsAny(a, Vector128<byte>.Zero) ? 0 : 1;
    public static int I16AllTrue(Vector128<byte> a) => Vector128.EqualsAny(a.AsUInt16(), Vector128<ushort>.Zero) ? 0 : 1;
    public static int I32AllTrue(Vector128<byte> a) => Vector128.EqualsAny(a.AsUInt32(), Vector128<uint>.Zero) ? 0 : 1;
    public static int I64AllTrue(Vector128<byte> a) => Vector128.EqualsAny(a.AsUInt64(), Vector128<ulong>.Zero) ? 0 : 1;
    public static int I8Bitmask(Vector128<byte> a) => (int)a.AsSByte().ExtractMostSignificantBits();
    public static int I16Bitmask(Vector128<byte> a) => (int)a.AsInt16().ExtractMostSignificantBits();
    public static int I32Bitmask(Vector128<byte> a) => (int)a.AsInt32().ExtractMostSignificantBits();
    public static int I64Bitmask(Vector128<byte> a) => (int)a.AsInt64().ExtractMostSignificantBits();

    // ---- integer arithmetic ----

    public static Vector128<byte> I8Abs(Vector128<byte> a) => Vector128.Abs(a.AsSByte()).AsByte();
    public static Vector128<byte> I8Neg(Vector128<byte> a) => (-a.AsSByte()).AsByte();
    public static Vector128<byte> I8Popcnt(Vector128<byte> a)
    {
        Vector128<byte> r = default;
        for (int i = 0; i < 16; i++) r = r.WithElement(i, (byte)BitOperations.PopCount(a.GetElement(i)));
        return r;
    }
    public static Vector128<byte> I8Add(Vector128<byte> a, Vector128<byte> b) => a + b;
    public static Vector128<byte> I8Sub(Vector128<byte> a, Vector128<byte> b) => a - b;
    public static Vector128<byte> I8AddSatS(Vector128<byte> a, Vector128<byte> b) => Lanes8S(a, b, static (x, y) => SatS8(x + y));
    public static Vector128<byte> I8AddSatU(Vector128<byte> a, Vector128<byte> b) => Lanes8U(a, b, static (x, y) => SatU8(x + y));
    public static Vector128<byte> I8SubSatS(Vector128<byte> a, Vector128<byte> b) => Lanes8S(a, b, static (x, y) => SatS8(x - y));
    public static Vector128<byte> I8SubSatU(Vector128<byte> a, Vector128<byte> b) => Lanes8U(a, b, static (x, y) => SatU8(x - y));
    public static Vector128<byte> I8MinS(Vector128<byte> a, Vector128<byte> b) => Vector128.Min(a.AsSByte(), b.AsSByte()).AsByte();
    public static Vector128<byte> I8MinU(Vector128<byte> a, Vector128<byte> b) => Vector128.Min(a, b);
    public static Vector128<byte> I8MaxS(Vector128<byte> a, Vector128<byte> b) => Vector128.Max(a.AsSByte(), b.AsSByte()).AsByte();
    public static Vector128<byte> I8MaxU(Vector128<byte> a, Vector128<byte> b) => Vector128.Max(a, b);
    public static Vector128<byte> I8AvgrU(Vector128<byte> a, Vector128<byte> b) => Lanes8U(a, b, static (x, y) => (x + y + 1) >> 1);
    public static Vector128<byte> I8Shl(Vector128<byte> a, int n) => Vector128.ShiftLeft(a, n & 7);
    public static Vector128<byte> I8ShrS(Vector128<byte> a, int n) => Vector128.ShiftRightArithmetic(a.AsSByte(), n & 7).AsByte();
    public static Vector128<byte> I8ShrU(Vector128<byte> a, int n) => Vector128.ShiftRightLogical(a, n & 7);

    public static Vector128<byte> I8NarrowI16S(Vector128<byte> a, Vector128<byte> b)
    {
        Vector128<sbyte> r = default;
        var x = a.AsInt16();
        var y = b.AsInt16();
        for (int i = 0; i < 8; i++)
        {
            r = r.WithElement(i, (sbyte)Math.Clamp((int)x.GetElement(i), sbyte.MinValue, sbyte.MaxValue));
            r = r.WithElement(i + 8, (sbyte)Math.Clamp((int)y.GetElement(i), sbyte.MinValue, sbyte.MaxValue));
        }
        return r.AsByte();
    }

    public static Vector128<byte> I8NarrowI16U(Vector128<byte> a, Vector128<byte> b)
    {
        Vector128<byte> r = default;
        var x = a.AsInt16();
        var y = b.AsInt16();
        for (int i = 0; i < 8; i++)
        {
            r = r.WithElement(i, (byte)Math.Clamp((int)x.GetElement(i), 0, 255));
            r = r.WithElement(i + 8, (byte)Math.Clamp((int)y.GetElement(i), 0, 255));
        }
        return r;
    }

    public static Vector128<byte> I16Abs(Vector128<byte> a) => Vector128.Abs(a.AsInt16()).AsByte();
    public static Vector128<byte> I16Neg(Vector128<byte> a) => (-a.AsInt16()).AsByte();
    public static Vector128<byte> I16Add(Vector128<byte> a, Vector128<byte> b) => (a.AsInt16() + b.AsInt16()).AsByte();
    public static Vector128<byte> I16Sub(Vector128<byte> a, Vector128<byte> b) => (a.AsInt16() - b.AsInt16()).AsByte();
    public static Vector128<byte> I16Mul(Vector128<byte> a, Vector128<byte> b) => (a.AsInt16() * b.AsInt16()).AsByte();
    public static Vector128<byte> I16AddSatS(Vector128<byte> a, Vector128<byte> b) => Lanes16S(a, b, static (x, y) => SatS16(x + y));
    public static Vector128<byte> I16AddSatU(Vector128<byte> a, Vector128<byte> b) => Lanes16U(a, b, static (x, y) => SatU16(x + y));
    public static Vector128<byte> I16SubSatS(Vector128<byte> a, Vector128<byte> b) => Lanes16S(a, b, static (x, y) => SatS16(x - y));
    public static Vector128<byte> I16SubSatU(Vector128<byte> a, Vector128<byte> b) => Lanes16U(a, b, static (x, y) => SatU16(x - y));
    public static Vector128<byte> I16MinS(Vector128<byte> a, Vector128<byte> b) => Vector128.Min(a.AsInt16(), b.AsInt16()).AsByte();
    public static Vector128<byte> I16MinU(Vector128<byte> a, Vector128<byte> b) => Vector128.Min(a.AsUInt16(), b.AsUInt16()).AsByte();
    public static Vector128<byte> I16MaxS(Vector128<byte> a, Vector128<byte> b) => Vector128.Max(a.AsInt16(), b.AsInt16()).AsByte();
    public static Vector128<byte> I16MaxU(Vector128<byte> a, Vector128<byte> b) => Vector128.Max(a.AsUInt16(), b.AsUInt16()).AsByte();
    public static Vector128<byte> I16AvgrU(Vector128<byte> a, Vector128<byte> b) => Lanes16U(a, b, static (x, y) => (x + y + 1) >> 1);
    public static Vector128<byte> I16Q15MulrSatS(Vector128<byte> a, Vector128<byte> b) => Lanes16S(a, b, static (x, y) => SatS16((x * y + 0x4000) >> 15));
    public static Vector128<byte> I16Shl(Vector128<byte> a, int n) => Vector128.ShiftLeft(a.AsInt16(), n & 15).AsByte();
    public static Vector128<byte> I16ShrS(Vector128<byte> a, int n) => Vector128.ShiftRightArithmetic(a.AsInt16(), n & 15).AsByte();
    public static Vector128<byte> I16ShrU(Vector128<byte> a, int n) => Vector128.ShiftRightLogical(a.AsUInt16(), n & 15).AsByte();

    public static Vector128<byte> I16NarrowI32S(Vector128<byte> a, Vector128<byte> b)
    {
        Vector128<short> r = default;
        var x = a.AsInt32();
        var y = b.AsInt32();
        for (int i = 0; i < 4; i++)
        {
            r = r.WithElement(i, (short)Math.Clamp(x.GetElement(i), short.MinValue, short.MaxValue));
            r = r.WithElement(i + 4, (short)Math.Clamp(y.GetElement(i), short.MinValue, short.MaxValue));
        }
        return r.AsByte();
    }

    public static Vector128<byte> I16NarrowI32U(Vector128<byte> a, Vector128<byte> b)
    {
        Vector128<ushort> r = default;
        var x = a.AsInt32();
        var y = b.AsInt32();
        for (int i = 0; i < 4; i++)
        {
            r = r.WithElement(i, (ushort)Math.Clamp(x.GetElement(i), 0, ushort.MaxValue));
            r = r.WithElement(i + 4, (ushort)Math.Clamp(y.GetElement(i), 0, ushort.MaxValue));
        }
        return r.AsByte();
    }

    public static Vector128<byte> I16ExtendLowI8S(Vector128<byte> a) => Vector128.WidenLower(a.AsSByte()).AsByte();
    public static Vector128<byte> I16ExtendHighI8S(Vector128<byte> a) => Vector128.WidenUpper(a.AsSByte()).AsByte();
    public static Vector128<byte> I16ExtendLowI8U(Vector128<byte> a) => Vector128.WidenLower(a).AsByte();
    public static Vector128<byte> I16ExtendHighI8U(Vector128<byte> a) => Vector128.WidenUpper(a).AsByte();
    public static Vector128<byte> I16ExtmulLowI8S(Vector128<byte> a, Vector128<byte> b) => (Vector128.WidenLower(a.AsSByte()) * Vector128.WidenLower(b.AsSByte())).AsByte();
    public static Vector128<byte> I16ExtmulHighI8S(Vector128<byte> a, Vector128<byte> b) => (Vector128.WidenUpper(a.AsSByte()) * Vector128.WidenUpper(b.AsSByte())).AsByte();
    public static Vector128<byte> I16ExtmulLowI8U(Vector128<byte> a, Vector128<byte> b) => (Vector128.WidenLower(a) * Vector128.WidenLower(b)).AsByte();
    public static Vector128<byte> I16ExtmulHighI8U(Vector128<byte> a, Vector128<byte> b) => (Vector128.WidenUpper(a) * Vector128.WidenUpper(b)).AsByte();

    public static Vector128<byte> I16ExtaddPairwiseI8S(Vector128<byte> a)
    {
        Vector128<short> r = default;
        var x = a.AsSByte();
        for (int i = 0; i < 8; i++) r = r.WithElement(i, (short)(x.GetElement(2 * i) + x.GetElement(2 * i + 1)));
        return r.AsByte();
    }

    public static Vector128<byte> I16ExtaddPairwiseI8U(Vector128<byte> a)
    {
        Vector128<short> r = default;
        for (int i = 0; i < 8; i++) r = r.WithElement(i, (short)(a.GetElement(2 * i) + a.GetElement(2 * i + 1)));
        return r.AsByte();
    }

    public static Vector128<byte> I32Abs(Vector128<byte> a) => Vector128.Abs(a.AsInt32()).AsByte();
    public static Vector128<byte> I32Neg(Vector128<byte> a) => (-a.AsInt32()).AsByte();
    public static Vector128<byte> I32Add(Vector128<byte> a, Vector128<byte> b) => (a.AsInt32() + b.AsInt32()).AsByte();
    public static Vector128<byte> I32Sub(Vector128<byte> a, Vector128<byte> b) => (a.AsInt32() - b.AsInt32()).AsByte();
    public static Vector128<byte> I32Mul(Vector128<byte> a, Vector128<byte> b) => (a.AsInt32() * b.AsInt32()).AsByte();
    public static Vector128<byte> I32MinS(Vector128<byte> a, Vector128<byte> b) => Vector128.Min(a.AsInt32(), b.AsInt32()).AsByte();
    public static Vector128<byte> I32MinU(Vector128<byte> a, Vector128<byte> b) => Vector128.Min(a.AsUInt32(), b.AsUInt32()).AsByte();
    public static Vector128<byte> I32MaxS(Vector128<byte> a, Vector128<byte> b) => Vector128.Max(a.AsInt32(), b.AsInt32()).AsByte();
    public static Vector128<byte> I32MaxU(Vector128<byte> a, Vector128<byte> b) => Vector128.Max(a.AsUInt32(), b.AsUInt32()).AsByte();
    public static Vector128<byte> I32Shl(Vector128<byte> a, int n) => Vector128.ShiftLeft(a.AsInt32(), n & 31).AsByte();
    public static Vector128<byte> I32ShrS(Vector128<byte> a, int n) => Vector128.ShiftRightArithmetic(a.AsInt32(), n & 31).AsByte();
    public static Vector128<byte> I32ShrU(Vector128<byte> a, int n) => Vector128.ShiftRightLogical(a.AsUInt32(), n & 31).AsByte();
    public static Vector128<byte> I32ExtendLowI16S(Vector128<byte> a) => Vector128.WidenLower(a.AsInt16()).AsByte();
    public static Vector128<byte> I32ExtendHighI16S(Vector128<byte> a) => Vector128.WidenUpper(a.AsInt16()).AsByte();
    public static Vector128<byte> I32ExtendLowI16U(Vector128<byte> a) => Vector128.WidenLower(a.AsUInt16()).AsByte();
    public static Vector128<byte> I32ExtendHighI16U(Vector128<byte> a) => Vector128.WidenUpper(a.AsUInt16()).AsByte();
    public static Vector128<byte> I32ExtmulLowI16S(Vector128<byte> a, Vector128<byte> b) => (Vector128.WidenLower(a.AsInt16()) * Vector128.WidenLower(b.AsInt16())).AsByte();
    public static Vector128<byte> I32ExtmulHighI16S(Vector128<byte> a, Vector128<byte> b) => (Vector128.WidenUpper(a.AsInt16()) * Vector128.WidenUpper(b.AsInt16())).AsByte();
    public static Vector128<byte> I32ExtmulLowI16U(Vector128<byte> a, Vector128<byte> b) => (Vector128.WidenLower(a.AsUInt16()) * Vector128.WidenLower(b.AsUInt16())).AsByte();
    public static Vector128<byte> I32ExtmulHighI16U(Vector128<byte> a, Vector128<byte> b) => (Vector128.WidenUpper(a.AsUInt16()) * Vector128.WidenUpper(b.AsUInt16())).AsByte();

    public static Vector128<byte> I32ExtaddPairwiseI16S(Vector128<byte> a)
    {
        Vector128<int> r = default;
        var x = a.AsInt16();
        for (int i = 0; i < 4; i++) r = r.WithElement(i, x.GetElement(2 * i) + x.GetElement(2 * i + 1));
        return r.AsByte();
    }

    public static Vector128<byte> I32ExtaddPairwiseI16U(Vector128<byte> a)
    {
        Vector128<int> r = default;
        var x = a.AsUInt16();
        for (int i = 0; i < 4; i++) r = r.WithElement(i, x.GetElement(2 * i) + x.GetElement(2 * i + 1));
        return r.AsByte();
    }

    public static Vector128<byte> I32DotI16S(Vector128<byte> a, Vector128<byte> b)
    {
        Vector128<int> r = default;
        var x = a.AsInt16();
        var y = b.AsInt16();
        for (int i = 0; i < 4; i++)
            r = r.WithElement(i, unchecked(x.GetElement(2 * i) * y.GetElement(2 * i) + x.GetElement(2 * i + 1) * y.GetElement(2 * i + 1)));
        return r.AsByte();
    }

    public static Vector128<byte> I64Abs(Vector128<byte> a) => Vector128.Abs(a.AsInt64()).AsByte();
    public static Vector128<byte> I64Neg(Vector128<byte> a) => (-a.AsInt64()).AsByte();
    public static Vector128<byte> I64Add(Vector128<byte> a, Vector128<byte> b) => (a.AsInt64() + b.AsInt64()).AsByte();
    public static Vector128<byte> I64Sub(Vector128<byte> a, Vector128<byte> b) => (a.AsInt64() - b.AsInt64()).AsByte();
    public static Vector128<byte> I64Mul(Vector128<byte> a, Vector128<byte> b) => (a.AsInt64() * b.AsInt64()).AsByte();
    public static Vector128<byte> I64Shl(Vector128<byte> a, int n) => Vector128.ShiftLeft(a.AsInt64(), n & 63).AsByte();
    public static Vector128<byte> I64ShrS(Vector128<byte> a, int n) => Vector128.ShiftRightArithmetic(a.AsInt64(), n & 63).AsByte();
    public static Vector128<byte> I64ShrU(Vector128<byte> a, int n) => Vector128.ShiftRightLogical(a.AsUInt64(), n & 63).AsByte();
    public static Vector128<byte> I64ExtendLowI32S(Vector128<byte> a) => Vector128.WidenLower(a.AsInt32()).AsByte();
    public static Vector128<byte> I64ExtendHighI32S(Vector128<byte> a) => Vector128.WidenUpper(a.AsInt32()).AsByte();
    public static Vector128<byte> I64ExtendLowI32U(Vector128<byte> a) => Vector128.WidenLower(a.AsUInt32()).AsByte();
    public static Vector128<byte> I64ExtendHighI32U(Vector128<byte> a) => Vector128.WidenUpper(a.AsUInt32()).AsByte();
    public static Vector128<byte> I64ExtmulLowI32S(Vector128<byte> a, Vector128<byte> b) => (Vector128.WidenLower(a.AsInt32()) * Vector128.WidenLower(b.AsInt32())).AsByte();
    public static Vector128<byte> I64ExtmulHighI32S(Vector128<byte> a, Vector128<byte> b) => (Vector128.WidenUpper(a.AsInt32()) * Vector128.WidenUpper(b.AsInt32())).AsByte();
    public static Vector128<byte> I64ExtmulLowI32U(Vector128<byte> a, Vector128<byte> b) => (Vector128.WidenLower(a.AsUInt32()) * Vector128.WidenLower(b.AsUInt32())).AsByte();
    public static Vector128<byte> I64ExtmulHighI32U(Vector128<byte> a, Vector128<byte> b) => (Vector128.WidenUpper(a.AsUInt32()) * Vector128.WidenUpper(b.AsUInt32())).AsByte();

    // ---- floating point ----

    public static Vector128<byte> F32Abs(Vector128<byte> a) => (a.AsUInt32() & Vector128.Create(0x7FFFFFFFu)).AsByte();
    public static Vector128<byte> F32Neg(Vector128<byte> a) => (a.AsUInt32() ^ Vector128.Create(0x80000000u)).AsByte();
    public static Vector128<byte> F32Sqrt(Vector128<byte> a) => Vector128.Sqrt(a.AsSingle()).AsByte();
    public static Vector128<byte> F32Add(Vector128<byte> a, Vector128<byte> b) => (a.AsSingle() + b.AsSingle()).AsByte();
    public static Vector128<byte> F32Sub(Vector128<byte> a, Vector128<byte> b) => (a.AsSingle() - b.AsSingle()).AsByte();
    public static Vector128<byte> F32Mul(Vector128<byte> a, Vector128<byte> b) => (a.AsSingle() * b.AsSingle()).AsByte();
    public static Vector128<byte> F32Div(Vector128<byte> a, Vector128<byte> b) => (a.AsSingle() / b.AsSingle()).AsByte();
    public static Vector128<byte> F32Min(Vector128<byte> a, Vector128<byte> b) => LanesF32(a, b, W.Min);
    public static Vector128<byte> F32Max(Vector128<byte> a, Vector128<byte> b) => LanesF32(a, b, W.Max);
    public static Vector128<byte> F32Pmin(Vector128<byte> a, Vector128<byte> b) => LanesF32(a, b, static (x, y) => y < x ? y : x);
    public static Vector128<byte> F32Pmax(Vector128<byte> a, Vector128<byte> b) => LanesF32(a, b, static (x, y) => x < y ? y : x);
    public static Vector128<byte> F32Ceil(Vector128<byte> a) => Vector128.IsHardwareAccelerated ? Vector128.Ceiling(a.AsSingle()).AsByte() : LanesF32(a, W.Ceil);
    public static Vector128<byte> F32Floor(Vector128<byte> a) => Vector128.IsHardwareAccelerated ? Vector128.Floor(a.AsSingle()).AsByte() : LanesF32(a, W.Floor);
    public static Vector128<byte> F32Trunc(Vector128<byte> a) => Vector128.IsHardwareAccelerated ? Vector128.Truncate(a.AsSingle()).AsByte() : LanesF32(a, W.Trunc);
    public static Vector128<byte> F32Nearest(Vector128<byte> a) => Vector128.IsHardwareAccelerated ? Vector128.Round(a.AsSingle()).AsByte() : LanesF32(a, W.Nearest);

    public static Vector128<byte> F64Abs(Vector128<byte> a) => (a.AsUInt64() & Vector128.Create(0x7FFFFFFFFFFFFFFFul)).AsByte();
    public static Vector128<byte> F64Neg(Vector128<byte> a) => (a.AsUInt64() ^ Vector128.Create(0x8000000000000000ul)).AsByte();
    public static Vector128<byte> F64Sqrt(Vector128<byte> a) => Vector128.Sqrt(a.AsDouble()).AsByte();
    public static Vector128<byte> F64Add(Vector128<byte> a, Vector128<byte> b) => (a.AsDouble() + b.AsDouble()).AsByte();
    public static Vector128<byte> F64Sub(Vector128<byte> a, Vector128<byte> b) => (a.AsDouble() - b.AsDouble()).AsByte();
    public static Vector128<byte> F64Mul(Vector128<byte> a, Vector128<byte> b) => (a.AsDouble() * b.AsDouble()).AsByte();
    public static Vector128<byte> F64Div(Vector128<byte> a, Vector128<byte> b) => (a.AsDouble() / b.AsDouble()).AsByte();
    public static Vector128<byte> F64Min(Vector128<byte> a, Vector128<byte> b) => LanesF64(a, b, W.Min);
    public static Vector128<byte> F64Max(Vector128<byte> a, Vector128<byte> b) => LanesF64(a, b, W.Max);
    public static Vector128<byte> F64Pmin(Vector128<byte> a, Vector128<byte> b) => LanesF64(a, b, static (x, y) => y < x ? y : x);
    public static Vector128<byte> F64Pmax(Vector128<byte> a, Vector128<byte> b) => LanesF64(a, b, static (x, y) => x < y ? y : x);
    public static Vector128<byte> F64Ceil(Vector128<byte> a) => Vector128.IsHardwareAccelerated ? Vector128.Ceiling(a.AsDouble()).AsByte() : LanesF64(a, W.Ceil);
    public static Vector128<byte> F64Floor(Vector128<byte> a) => Vector128.IsHardwareAccelerated ? Vector128.Floor(a.AsDouble()).AsByte() : LanesF64(a, W.Floor);
    public static Vector128<byte> F64Trunc(Vector128<byte> a) => Vector128.IsHardwareAccelerated ? Vector128.Truncate(a.AsDouble()).AsByte() : LanesF64(a, W.Trunc);
    public static Vector128<byte> F64Nearest(Vector128<byte> a) => Vector128.IsHardwareAccelerated ? Vector128.Round(a.AsDouble()).AsByte() : LanesF64(a, W.Nearest);

    // ---- conversions ----

    public static Vector128<byte> I32TruncSatF32S(Vector128<byte> a)
    {
        var x = a.AsSingle();
        Vector128<int> r = default;
        for (int i = 0; i < 4; i++) r = r.WithElement(i, SatI32(x.GetElement(i)));
        return r.AsByte();
    }

    public static Vector128<byte> I32TruncSatF32U(Vector128<byte> a)
    {
        var x = a.AsSingle();
        Vector128<uint> r = default;
        for (int i = 0; i < 4; i++) r = r.WithElement(i, SatU32(x.GetElement(i)));
        return r.AsByte();
    }

    public static Vector128<byte> I32TruncSatF64SZero(Vector128<byte> a)
    {
        var x = a.AsDouble();
        return Vector128.Create(SatI32(x.GetElement(0)), SatI32(x.GetElement(1)), 0, 0).AsByte();
    }

    public static Vector128<byte> I32TruncSatF64UZero(Vector128<byte> a)
    {
        var x = a.AsDouble();
        return Vector128.Create(SatU32(x.GetElement(0)), SatU32(x.GetElement(1)), 0u, 0u).AsByte();
    }

    public static Vector128<byte> F32ConvertI32S(Vector128<byte> a)
    {
        var x = a.AsInt32();
        Vector128<float> r = default;
        for (int i = 0; i < 4; i++) r = r.WithElement(i, (float)x.GetElement(i));
        return r.AsByte();
    }

    public static Vector128<byte> F32ConvertI32U(Vector128<byte> a)
    {
        var x = a.AsUInt32();
        Vector128<float> r = default;
        for (int i = 0; i < 4; i++) r = r.WithElement(i, (float)x.GetElement(i));
        return r.AsByte();
    }

    public static Vector128<byte> F64ConvertLowI32S(Vector128<byte> a)
    {
        var x = a.AsInt32();
        return Vector128.Create((double)x.GetElement(0), x.GetElement(1)).AsByte();
    }

    public static Vector128<byte> F64ConvertLowI32U(Vector128<byte> a)
    {
        var x = a.AsUInt32();
        return Vector128.Create((double)x.GetElement(0), x.GetElement(1)).AsByte();
    }

    public static Vector128<byte> F32DemoteF64Zero(Vector128<byte> a)
    {
        var x = a.AsDouble();
        return Vector128.Create(W.Demote(x.GetElement(0)), W.Demote(x.GetElement(1)), 0f, 0f).AsByte();
    }

    public static Vector128<byte> F64PromoteLowF32(Vector128<byte> a)
    {
        var x = a.AsSingle();
        return Vector128.Create(W.Promote(x.GetElement(0)), W.Promote(x.GetElement(1))).AsByte();
    }

    // ---- lane helpers ----

    private static int SatS8(int x) => Math.Clamp(x, sbyte.MinValue, sbyte.MaxValue);
    private static int SatU8(int x) => Math.Clamp(x, 0, byte.MaxValue);
    private static int SatS16(int x) => Math.Clamp(x, short.MinValue, short.MaxValue);
    private static int SatU16(int x) => Math.Clamp(x, 0, ushort.MaxValue);
    private static int SatI32(double x) => double.IsNaN(x) ? 0 : x <= int.MinValue ? int.MinValue : x >= int.MaxValue ? int.MaxValue : (int)x;
    private static uint SatU32(double x) => double.IsNaN(x) || x <= 0 ? 0 : x >= uint.MaxValue ? uint.MaxValue : (uint)x;

    private static Vector128<byte> Lanes8S(Vector128<byte> a, Vector128<byte> b, Func<int, int, int> f)
    {
        var x = a.AsSByte();
        var y = b.AsSByte();
        Vector128<sbyte> r = default;
        for (int i = 0; i < 16; i++) r = r.WithElement(i, unchecked((sbyte)f(x.GetElement(i), y.GetElement(i))));
        return r.AsByte();
    }

    private static Vector128<byte> Lanes8U(Vector128<byte> a, Vector128<byte> b, Func<int, int, int> f)
    {
        Vector128<byte> r = default;
        for (int i = 0; i < 16; i++) r = r.WithElement(i, unchecked((byte)f(a.GetElement(i), b.GetElement(i))));
        return r;
    }

    private static Vector128<byte> Lanes16S(Vector128<byte> a, Vector128<byte> b, Func<int, int, int> f)
    {
        var x = a.AsInt16();
        var y = b.AsInt16();
        Vector128<short> r = default;
        for (int i = 0; i < 8; i++) r = r.WithElement(i, unchecked((short)f(x.GetElement(i), y.GetElement(i))));
        return r.AsByte();
    }

    private static Vector128<byte> Lanes16U(Vector128<byte> a, Vector128<byte> b, Func<int, int, int> f)
    {
        var x = a.AsUInt16();
        var y = b.AsUInt16();
        Vector128<ushort> r = default;
        for (int i = 0; i < 8; i++) r = r.WithElement(i, unchecked((ushort)f(x.GetElement(i), y.GetElement(i))));
        return r.AsByte();
    }

    private static Vector128<byte> LanesF32(Vector128<byte> a, Vector128<byte> b, Func<float, float, float> f)
    {
        var x = a.AsSingle();
        var y = b.AsSingle();
        Vector128<float> r = default;
        for (int i = 0; i < 4; i++) r = r.WithElement(i, f(x.GetElement(i), y.GetElement(i)));
        return r.AsByte();
    }

    private static Vector128<byte> LanesF32(Vector128<byte> a, Func<float, float> f)
    {
        var x = a.AsSingle();
        Vector128<float> r = default;
        for (int i = 0; i < 4; i++) r = r.WithElement(i, f(x.GetElement(i)));
        return r.AsByte();
    }

    private static Vector128<byte> LanesF64(Vector128<byte> a, Vector128<byte> b, Func<double, double, double> f)
    {
        var x = a.AsDouble();
        var y = b.AsDouble();
        return Vector128.Create(f(x.GetElement(0), y.GetElement(0)), f(x.GetElement(1), y.GetElement(1))).AsByte();
    }

    private static Vector128<byte> LanesF64(Vector128<byte> a, Func<double, double> f)
    {
        var x = a.AsDouble();
        return Vector128.Create(f(x.GetElement(0)), f(x.GetElement(1))).AsByte();
    }
}

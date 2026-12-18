using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace Wasm2Cs.Runtime;

/// <summary>
/// A struct of WebAssembly GC: its canonical type id (<see cref="TypeRegistry"/>) and its fields,
/// numbers (i8, i16, i32, i64, f32 and f64 as their bits) in <see cref="N"/>, references in
/// <see cref="R"/> and v128 in <see cref="V"/>, each in the order of the struct type.
/// </summary>
public sealed class GcStruct(int typeId, long[]? n, object?[]? r, Vector128<byte>[]? v)
{
    public readonly int TypeId = typeId;
    public readonly long[]? N = n;
    public readonly object?[]? R = r;
    public readonly Vector128<byte>[]? V = v;
}

/// <summary>An array of WebAssembly GC; <see cref="GcArray{T}"/> holds its elements.</summary>
public abstract class GcArray(int typeId)
{
    public readonly int TypeId = typeId;
    public abstract int Length { get; }
}

/// <summary>
/// An array whose elements are <typeparamref name="T"/>: <c>byte</c> for i8, <c>short</c> for
/// i16, <c>int</c>, <c>long</c>, <c>float</c>, <c>double</c>, <c>Vector128&lt;byte&gt;</c>, and
/// <c>object?</c> for references.
/// </summary>
public sealed class GcArray<T>(int typeId, T[] items) : GcArray(typeId)
{
    public readonly T[] Items = items;
    public override int Length => Items.Length;
}

/// <summary>An i31ref: a 31-bit integer as a reference.</summary>
public sealed class I31(int value)
{
    public readonly int Value = value & 0x7FFFFFFF;
    public override bool Equals(object? obj) => obj is I31 o && o.Value == Value;
    public override int GetHashCode() => Value;
    public override string ToString() => "i31 " + Value;
}

/// <summary>Helpers of WebAssembly GC that generated code calls.</summary>
public static class Gc
{
    public const string NullStructure = "null structure reference";
    public const string NullArray = "null array reference";
    public const string NullI31 = "null i31 reference";
    public const string ArrayOutOfBounds = "out of bounds array access";
    public const string CastFailure = "cast failure";

    // Abstract heap types, as ref.test's kind (a type index is Defined).
    public const int Any = 0, EqKind = 1, I31Kind = 2, Struct = 3, Array = 4, None = 5, Func = 6, Extern = 7, Exn = 8, DefinedStruct = 9, DefinedArray = 10, DefinedFunc = 11;

    // ---- structs ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static GcStruct S(object? o) => o as GcStruct ?? throw new WasmTrap(NullStructure);

    // ---- arrays ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T[] A<T>(object? o) => o is GcArray<T> a ? a.Items : throw new WasmTrap(NullArray);

    public static int Len(object? o) => o is GcArray a ? a.Length : throw new WasmTrap(NullArray);

    public static GcArray<T> New<T>(int typeId, T init, int n)
    {
        var a = new T[CheckedLength(n)];
        if (!EqualityComparer<T>.Default.Equals(init, default!)) System.Array.Fill(a, init);
        return new GcArray<T>(typeId, a);
    }

    public static GcArray<T> NewDefault<T>(int typeId, int n) => new(typeId, new T[CheckedLength(n)]);

    private static int CheckedLength(int n)
    {
        // An array the host could not allocate: WebAssembly has no trap message for it.
        if ((uint)n > System.Array.MaxLength) throw new OutOfMemoryException("array too large");
        return n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T Get<T>(object? o, int i)
    {
        var a = A<T>(o);
        if ((uint)i >= (uint)a.Length) throw new WasmTrap(ArrayOutOfBounds);
        return a[i];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Set<T>(object? o, int i, T v)
    {
        var a = A<T>(o);
        if ((uint)i >= (uint)a.Length) throw new WasmTrap(ArrayOutOfBounds);
        a[i] = v;
    }

    public static void Fill<T>(object? o, int i, T v, int n)
    {
        var a = A<T>(o);
        if ((ulong)(uint)i + (uint)n > (ulong)a.Length) throw new WasmTrap(ArrayOutOfBounds);
        a.AsSpan(i, n).Fill(v);
    }

    public static void Copy<T>(object? dst, int di, object? src, int si, int n)
    {
        var d = A<T>(dst);
        var s = A<T>(src);
        if ((ulong)(uint)di + (uint)n > (ulong)d.Length || (ulong)(uint)si + (uint)n > (ulong)s.Length) throw new WasmTrap(ArrayOutOfBounds);
        System.Array.Copy(s, si, d, di, n);
    }

    /// <summary>array.new_data: <paramref name="n"/> elements of <paramref name="size"/> bytes from offset <paramref name="s"/> of a data segment.</summary>
    public static GcArray<T> NewData<T>(int typeId, ReadOnlyMemory<byte> seg, int s, int n, int size) where T : unmanaged
    {
        var a = new T[CheckedData(seg, s, n, size)];
        ReadData(seg.Span, s, a, size);
        return new GcArray<T>(typeId, a);
    }

    public static void InitData<T>(object? o, int d, ReadOnlyMemory<byte> seg, int s, int n, int size) where T : unmanaged
    {
        var a = A<T>(o);
        if ((ulong)(uint)d + (uint)n > (ulong)a.Length) throw new WasmTrap(ArrayOutOfBounds);
        CheckedData(seg, s, n, size);
        ReadData(seg.Span, s, a.AsSpan(d, n), size);
    }

    private static int CheckedData(ReadOnlyMemory<byte> seg, int s, int n, int size)
    {
        if ((ulong)(uint)s + (ulong)(uint)n * (ulong)size > (ulong)seg.Length) throw new WasmTrap(WasmTrap.MemoryOutOfBounds);
        return n;
    }

    private static void ReadData<T>(ReadOnlySpan<byte> seg, int s, Span<T> dst, int size) where T : unmanaged
    {
        // Little-endian, element by element (the host is little-endian, so the bytes as they are).
        System.Runtime.InteropServices.MemoryMarshal.Cast<byte, T>(seg.Slice(s, dst.Length * size)).CopyTo(dst);
    }

    /// <summary>array.new_elem: <paramref name="n"/> references from offset <paramref name="s"/> of an element segment (null: dropped).</summary>
    public static GcArray<object?> NewElem(int typeId, object?[]? seg, int s, int n)
    {
        seg ??= [];
        if ((ulong)(uint)s + (uint)n > (ulong)seg.Length) throw new WasmTrap(WasmTrap.TableOutOfBounds);
        return new GcArray<object?>(typeId, seg.AsSpan(s, n).ToArray());
    }

    public static void InitElem(object? o, int d, object?[]? seg, int s, int n)
    {
        var a = A<object?>(o);
        seg ??= [];
        if ((ulong)(uint)d + (uint)n > (ulong)a.Length) throw new WasmTrap(ArrayOutOfBounds);
        if ((ulong)(uint)s + (uint)n > (ulong)seg.Length) throw new WasmTrap(WasmTrap.TableOutOfBounds);
        System.Array.Copy(seg, s, a, d, n);
    }

    // ---- i31 ----

    public static I31 RefI31(int v) => new(v);

    public static int I31GetS(object? o) => o is I31 i ? (i.Value << 1) >> 1 : throw new WasmTrap(NullI31);

    public static int I31GetU(object? o) => o is I31 i ? i.Value : throw new WasmTrap(NullI31);

    // ---- references ----

    /// <summary>ref.eq: the same reference, or two i31 of the same value.</summary>
    public static bool Eq(object? a, object? b) => ReferenceEquals(a, b) || a is I31 x && b is I31 y && x.Value == y.Value;

    /// <summary>ref.test: whether <paramref name="o"/> is a reference of the heap type (<paramref name="kind"/>, and a canonical type id for a defined one).</summary>
    public static bool Test(object? o, int kind, int typeId, bool nullable)
    {
        if (o is null) return nullable;
        return kind switch
        {
            Any or Extern or Exn => true,
            EqKind => o is I31 or GcStruct or GcArray,
            I31Kind => o is I31,
            Struct => o is GcStruct,
            Array => o is GcArray,
            Func => o is FuncRef,
            DefinedStruct => o is GcStruct s && (s.TypeId == typeId || TypeRegistry.IsSubtype(s.TypeId, typeId)),
            DefinedArray => o is GcArray a && (a.TypeId == typeId || TypeRegistry.IsSubtype(a.TypeId, typeId)),
            DefinedFunc => o is FuncRef f && (f.TypeId == typeId || TypeRegistry.IsSubtype(f.TypeId, typeId)),
            _ => false,
        };
    }

    /// <summary>ref.cast: <paramref name="o"/>, or a trap when it is not of the heap type.</summary>
    public static object? Cast(object? o, int kind, int typeId, bool nullable) =>
        Test(o, kind, typeId, nullable) ? o : throw new WasmTrap(CastFailure);
}

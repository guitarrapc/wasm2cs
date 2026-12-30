using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Wasm2Cs.Runtime;

/// <summary>
/// Canonical ids of function types, shared by every module of the process so that a function
/// reference keeps its type across modules. A signature is written like <c>"ii:l"</c>
/// (i=i32, l=i64, f=f32, d=f64, r=funcref, x=externref, v=v128).
/// </summary>
public static class TypeRegistry
{
    private static readonly ConcurrentDictionary<string, int> s_ids = new();
    private static int s_next;

    /// <summary>
    /// The id of a signature (<c>"il_l"</c>: parameters, <c>_</c>, results). A signature of at
    /// most 8 types, 15 parameters and 3 results has a fixed id, <see cref="Encode"/>, which
    /// generated code uses as a constant; any other one gets a negative id, the same for the whole
    /// process.
    /// </summary>
    public static int Get(string signature) =>
        Encode(signature) is int id and not 0 ? id : s_ids.GetOrAdd(signature, _ => -Interlocked.Increment(ref s_next));

    private static readonly ConcurrentDictionary<int, int[]> s_supers = new();

    /// <summary>
    /// The id of a GC type (its canonical form: rec group, position, supertype and structure, as
    /// wasm2cs writes it), with its declared supertype's id (0: none), so that
    /// <see cref="IsSubtype"/> knows the chain. Equal canonical forms get the same id in every
    /// module, as iso-recursive type equivalence asks.
    /// </summary>
    public static int Define(string canonical, int superId)
    {
        int id = Get(canonical);
        if (superId != 0)
            s_supers.TryAdd(id, s_supers.TryGetValue(superId, out var up) ? [superId, .. up] : [superId]);
        return id;
    }

    /// <summary>Whether type <paramref name="sub"/> is <paramref name="super"/> or one of its declared subtypes.</summary>
    public static bool IsSubtype(int sub, int super) =>
        sub == super || s_supers.TryGetValue(sub, out var up) && System.Array.IndexOf(up, super) >= 0;

    /// <summary>
    /// The fixed id of a signature, or 0 if it has none: bit 30, then the number of results (2
    /// bits) and of parameters (4 bits), then 3 bits per type. wasm2cs computes the same.
    /// </summary>
    public static int Encode(string signature)
    {
        int sep = signature.IndexOf('_');
        if (sep < 0 || signature.Length - 1 > 8 || sep > 15 || signature.Length - 1 - sep > 3) return 0;
        int id = 1 << 30 | (signature.Length - 1 - sep) << 28 | sep << 24, shift = 0;
        foreach (char c in signature)
        {
            if (c == '_') continue;
            int code = "ilfdvrxe".IndexOf(c);
            if (code < 0) return 0;
            id |= code << shift;
            shift += 3;
        }
        return id;
    }
}

/// <summary>
/// A function reference: a pointer to a static method whose first parameter is the instance it
/// belongs to, the instance, and the method's canonical type id.
/// </summary>
/// <param name="tailFn">
/// The method a tail call runs (see <see cref="TailCall"/>): for a function that makes tail calls
/// itself, its body without the loop that runs them. 0 for <paramref name="fn"/>.
/// </param>
public sealed class FuncRef(nint fn, object instance, int typeId, string? name = null, nint tailFn = 0)
{
    public readonly nint Fn = fn;
    public readonly nint TailFn = tailFn != 0 ? tailFn : fn;
    public readonly object Instance = instance;
    public readonly int TypeId = typeId;
    public string? Name { get; } = name;
    public override string ToString() => Name ?? $"funcref@{Fn:x}";
}

/// <summary>A table entry in the form call_indirect reads.</summary>
public struct TableEntry
{
    public nint Fn;
    public nint TailFn;
    public object? Instance;
    public int TypeId;
}

/// <summary>A WebAssembly table of references.</summary>
public sealed class Table
{
    private TableEntry[] _entries;
    private object?[] _refs;
    private uint _size;
    /// <summary>
    /// Entries an active element segment set without making their references yet
    /// (<see cref="InitLazy"/>): the function index plus one, 0 for an entry that is what
    /// <see cref="_refs"/> holds. Null until a segment is lazy.
    /// </summary>
    private int[]? _pending;
    private Func<int, FuncRef>? _resolve;

    public Table(uint initial, uint? max, bool isFuncRef = true)
        : this(initial, (ulong?)max, isFuncRef)
    {
    }

    /// <summary>A table whose maximum may pass 32 bits (a table64's): no table grows that large,
    /// so a larger maximum is the same as <c>uint.MaxValue</c>.</summary>
    public Table(uint initial, ulong? max, bool isFuncRef = true)
    {
        _entries = new TableEntry[initial];
        _refs = new object?[initial];
        _size = initial;
        Max = max is { } x && x < uint.MaxValue ? (uint)x : uint.MaxValue;
        IsFuncRef = isFuncRef;
    }

    public uint Max { get; }
    public bool IsFuncRef { get; }
    public uint Size => _size;

    /// <summary>The entry call_indirect calls: bounds, null and type checked.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref TableEntry Callee(uint index, int typeId)
    {
        // The array is as long as the table: one compare is the table's bound and the array's.
        var entries = _entries;
        if (index >= (uint)entries.Length) Throw(WasmTrap.UndefinedElement);
        ref var e = ref entries[index];
        if (e.TypeId != typeId) return ref NotExactly(index, typeId);
        return ref e;
    }

    /// <summary>
    /// The entry's type is not the one called: an entry not made yet is made first (a pending one
    /// reads as type 0), then a declared subtype passes and anything else traps. Out of line, so
    /// that each call_indirect site keeps only the compare of the ids (inlined, the subtype lookup
    /// grew a translated Linux kernel's machine code by 5%).
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private ref TableEntry NotExactly(uint index, int typeId)
    {
        Resolve(index);
        ref var e = ref _entries[index];
        if (e.TypeId != typeId && !TypeRegistry.IsSubtype(e.TypeId, typeId)) Mismatch(e);
        return ref e;
    }

    /// <summary>Makes a pending entry's reference (<see cref="InitLazy"/>).</summary>
    private void Resolve(uint index)
    {
        if (_pending is not { } pending || pending[index] == 0) return;
        int fn = pending[index] - 1;
        pending[index] = 0;
        SetEntry(index, _resolve!(fn));
    }

    private static void Mismatch(in TableEntry e)
    {
        if (e.Fn == 0) Throw(WasmTrap.UninitializedElement);
        Throw(WasmTrap.IndirectCallTypeMismatch);
    }

    private static void Throw(string m) => throw new WasmTrap(m);

    /// <summary>
    /// An index or length of a table64 as the <c>uint</c> the bulk operations take: one beyond 32
    /// bits becomes <c>uint.MaxValue</c>, past the end of any table, so the operation traps as the
    /// 64-bit one would.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Length64(long value) => (ulong)value > uint.MaxValue ? uint.MaxValue : (uint)value;

    /// <summary>The entry call_indirect calls through a table64: bounds, null and type checked.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref TableEntry Callee(ulong index, int typeId)
    {
        if (index >= _size) Throw(WasmTrap.UndefinedElement);
        return ref Callee((uint)index, typeId);
    }

    public object? Get(ulong index)
    {
        if (index >= _size) Throw(WasmTrap.TableOutOfBounds);
        return Get((uint)index);
    }

    public void Set(ulong index, object? value)
    {
        if (index >= _size) Throw(WasmTrap.TableOutOfBounds);
        SetUnchecked((uint)index, value);
    }

    public object? Get(uint index)
    {
        if (index >= _size) Throw(WasmTrap.TableOutOfBounds);
        Resolve(index);
        return _refs[index];
    }

    public void Set(uint index, object? value)
    {
        if (index >= _size) Throw(WasmTrap.TableOutOfBounds);
        SetUnchecked(index, value);
    }

    private void SetUnchecked(uint index, object? value)
    {
        if (_pending != null) _pending[index] = 0;
        SetEntry(index, value);
    }

    private void SetEntry(uint index, object? value)
    {
        _refs[index] = value;
        if (value is FuncRef f)
            _entries[index] = new TableEntry { Fn = f.Fn, TailFn = f.TailFn, Instance = f.Instance, TypeId = f.TypeId };
        else
            _entries[index] = default;
    }

    /// <summary>Grows by <paramref name="delta"/> entries set to <paramref name="init"/>; returns the old size or -1.</summary>
    public int Grow(uint delta, object? init)
    {
        uint old = _size;
        ulong n = (ulong)old + delta;
        if (n > Max || n > int.MaxValue / 2) return -1;
        Array.Resize(ref _entries, (int)n);
        Array.Resize(ref _refs, (int)n);
        if (_pending != null) Array.Resize(ref _pending, (int)n);
        _size = (uint)n;
        for (uint i = old; i < n; i++) SetUnchecked(i, init);
        return (int)old;
    }

    public void Fill(uint dst, object? value, uint n)
    {
        if ((ulong)dst + n > _size) Throw(WasmTrap.TableOutOfBounds);
        for (uint i = 0; i < n; i++) SetUnchecked(dst + i, value);
    }

    public static void Copy(Table dstT, uint dst, Table srcT, uint src, uint n)
    {
        if ((ulong)dst + n > dstT._size || (ulong)src + n > srcT._size) Throw(WasmTrap.TableOutOfBounds);
        if (n == 0) return;
        for (uint i = 0; i < n; i++) srcT.Resolve(src + i);
        var tmp = new object?[n];
        Array.Copy(srcT._refs, src, tmp, 0, n);
        for (uint i = 0; i < n; i++) dstT.SetUnchecked(dst + i, tmp[i]);
    }

    /// <summary>
    /// An active element segment of functions, as <see cref="W.TableInitActive"/> sets one, with
    /// each entry's reference made by <paramref name="resolve"/> only when it is first called or
    /// read: a module's constructor need not make thousands of them (a Linux kernel's table has
    /// some 9,000), and under the JIT the methods that make them are compiled only for the
    /// functions that are called indirectly. <paramref name="functions"/> holds function indices,
    /// -1 for null.
    /// </summary>
    public void InitLazy(uint dst, ReadOnlySpan<int> functions, Func<int, FuncRef> resolve)
    {
        if ((ulong)dst + (ulong)functions.Length > _size) Throw(WasmTrap.TableOutOfBounds);
        if (_resolve != null && !_resolve.Equals(resolve))
        {
            // A table shared between modules: entries still pending name functions of the module that wrote them, so
            // they are made now, before the resolver changes to this module's.
            for (uint i = 0; i < _pending!.Length; i++) Resolve(i);
        }
        _resolve = resolve;
        _pending ??= new int[_entries.Length];
        for (int i = 0; i < functions.Length; i++)
        {
            uint at = dst + (uint)i;
            SetEntry(at, null);
            _pending[at] = functions[i] < 0 ? 0 : functions[i] + 1;
        }
    }

    /// <summary>table.init: copies <paramref name="n"/> items of <paramref name="items"/> from <paramref name="src"/>.</summary>
    public void Init(uint dst, object?[] items, uint src, uint n)
    {
        if ((ulong)dst + n > _size || (ulong)src + n > (ulong)items.Length) Throw(WasmTrap.TableOutOfBounds);
        for (uint i = 0; i < n; i++) SetUnchecked(dst + i, items[src + i]);
    }
}

/// <summary>A global shared between modules (imported or exported mutable globals).</summary>
public sealed class GlobalCell<T>(T value)
{
    public T Value = value;
}

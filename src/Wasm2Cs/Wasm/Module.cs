namespace Wasm2Cs.Wasm;

/// <summary>A WebAssembly value type.</summary>
public enum ValType : byte
{
    I32 = 0x7F,
    I64 = 0x7E,
    F32 = 0x7D,
    F64 = 0x7C,
    V128 = 0x7B,
    FuncRef = 0x70,
    ExternRef = 0x6F,
    /// <summary>A caught exception (exception handling with exnref).</summary>
    ExnRef = 0x69,
    /// <summary>A reference of GC's any hierarchy (any, eq, i31, struct, array, none and their defined types).</summary>
    AnyRef = 0x6E,
}

/// <summary>
/// A value or storage type as written: a number type's byte, a packed type (0x78 i8, 0x77 i16), or
/// a reference (0x63 nullable, 0x64 not) to a heap type: a type index (0 or more) or an abstract
/// heap type's byte as a negative s33 (func -0x10, extern -0x11, any -0x12, eq -0x13, i31 -0x14,
/// struct -0x15, array -0x16, nofunc -0x0D, noextern -0x0E, none -0x0F, exn -0x17, noexn -0x0C).
/// </summary>
public readonly record struct PType(byte Code, long Heap = 0)
{
    public bool IsRef => Code is 0x63 or 0x64;
    public bool Nullable => Code == 0x63;
    public bool IsPacked => Code is 0x78 or 0x77;

    /// <summary>The reference type a one-byte shorthand stands for (funcref is (ref null func)).</summary>
    public static PType FromByte(byte b) => b switch
    {
        0x70 or 0x6F or 0x69 or 0x6E or 0x6D or 0x6C or 0x6B or 0x6A or 0x71 or 0x73 or 0x72 or 0x74 => new PType(0x63, (sbyte)(b | 0x80)),
        _ => new PType(b),
    };

    /// <summary>The abstract heap type's byte (0x70 func, ...), or -1 for a type index.</summary>
    public int AbstractByte => Heap < 0 ? (int)(Heap & 0x7F) : -1;
}

public enum CompKind : byte { Func, Struct, Array }

/// <summary>A field of a struct, or an array's element.</summary>
public readonly record struct FieldType(PType Storage, bool Mutable);

/// <summary>
/// A type of the type section as written (GC: rec groups, subtypes, struct and array types).
/// <see cref="Module.Types"/> keeps the function types' value types for code generation; this keeps
/// what type identity and casts need.
/// </summary>
public sealed class TypeDef
{
    public required CompKind Kind { get; init; }
    public PType[] Params { get; init; } = [];
    public PType[] Results { get; init; } = [];
    public FieldType[] Fields { get; init; } = [];
    public int? Super { get; init; }
    public bool Final { get; init; } = true;
    /// <summary>The first type of its rec group, and the group's size.</summary>
    public int GroupStart { get; init; }
    public int GroupSize { get; init; } = 1;
    /// <summary>Written with the GC encodings (rec, sub, struct, array, a typed reference, a GC heap type).</summary>
    public bool IsGc { get; set; }
}

public enum ExternalKind : byte
{
    Func = 0,
    Table = 1,
    Memory = 2,
    Global = 3,
    Tag = 4,
}

public sealed record FuncType(ValType[] Params, ValType[] Results)
{
    public bool Equals(FuncType? other) =>
        other is not null && Params.AsSpan().SequenceEqual(other.Params) && Results.AsSpan().SequenceEqual(other.Results);

    public override int GetHashCode()
    {
        var h = new HashCode();
        foreach (var p in Params) h.Add(p);
        h.Add(0xFF);
        foreach (var r in Results) h.Add(r);
        return h.ToHashCode();
    }

    public override string ToString() => $"({string.Join(",", Params)}) -> ({string.Join(",", Results)})";
}

public sealed record Limits(ulong Min, ulong? Max, bool Shared = false, bool Is64 = false);

/// <param name="Init">A defined table's initial value for every element (function references' table form 0x40 0x00), or null.</param>
public sealed record TableType(ValType ElemType, Limits Limits, ConstExpr? Init = null);

public sealed record GlobalType(ValType Type, bool Mutable);

public sealed class Import
{
    public required string Module { get; init; }
    public required string Name { get; init; }
    public required ExternalKind Kind { get; init; }
    public int TypeIndex { get; init; }
    public TableType? Table { get; init; }
    public Limits? Memory { get; init; }
    public GlobalType? Global { get; init; }
}

public sealed class Export
{
    public required string Name { get; init; }
    public required ExternalKind Kind { get; init; }
    public required int Index { get; init; }
}

/// <summary>A constant expression (global initializers, segment offsets, element items).</summary>
public sealed class ConstExpr
{
    public required byte[] Code { get; init; }
}

public sealed class Global
{
    public required GlobalType Type { get; init; }
    public required ConstExpr Init { get; init; }
}

public sealed class Function
{
    public required int TypeIndex { get; init; }
    /// <summary>Declared locals beyond the parameters, expanded one per local.</summary>
    public ValType[] Locals { get; set; } = [];
    /// <summary>Offset of the first instruction of the body within <see cref="Module.Bytes"/>.</summary>
    public int BodyStart { get; set; }
    /// <summary>Offset just past the body's final <c>end</c>.</summary>
    public int BodyEnd { get; set; }
}

public enum SegmentMode
{
    Active,
    Passive,
    Declarative,
}

public sealed class ElemSegment
{
    public required SegmentMode Mode { get; init; }
    public int Table { get; init; }
    public ConstExpr? Offset { get; init; }
    public required ValType ElemType { get; init; }
    /// <summary>Items as function indices (-1 for ref.null) when every item is a plain function reference.</summary>
    public int[]? FuncIndices { get; init; }
    /// <summary>Items as constant expressions otherwise.</summary>
    public ConstExpr[]? Exprs { get; init; }
    public int Count => FuncIndices?.Length ?? Exprs!.Length;
}

public sealed class DataSegment
{
    public required SegmentMode Mode { get; init; }
    public int Memory { get; init; }
    public ConstExpr? Offset { get; init; }
    public required int DataStart { get; init; }
    public required int DataLength { get; init; }
}

public sealed class CustomSection
{
    public required string Name { get; init; }
    public required int Start { get; init; }
    public required int Length { get; init; }
}

/// <summary>A decoded WebAssembly module. Function bodies stay as ranges of <see cref="Bytes"/>.</summary>
public sealed class Module
{
    public required byte[] Bytes { get; init; }
    /// <summary>Function types by type index; a struct or array type has an empty one (see <see cref="TypeDefs"/>).</summary>
    public List<FuncType> Types { get; } = [];
    public List<TypeDef> TypeDefs { get; } = [];
    /// <summary>Whether any type uses GC's encodings: type identity then comes from <see cref="TypeDefs"/>.</summary>
    public bool HasGcTypes => TypeDefs.Any(t => t.IsGc);

    /// <summary>The value type that holds references of a written type (number types as they are).</summary>
    public ValType ValTypeOf(PType p)
    {
        if (!p.IsRef) return p.IsPacked ? ValType.I32 : (ValType)p.Code;
        if (p.Heap >= 0)
        {
            if (p.Heap >= TypeDefs.Count) throw new WasmFormatException("unknown type");
            return TypeDefs[(int)p.Heap].Kind == CompKind.Func ? ValType.FuncRef : ValType.AnyRef;
        }
        return WasmReader.AbstractValType((byte)(p.Heap & 0x7F));
    }
    public List<Import> Imports { get; } = [];
    public List<Function> Functions { get; } = [];
    public List<TableType> Tables { get; } = [];
    public List<Limits> Memories { get; } = [];
    public List<Global> Globals { get; } = [];
    /// <summary>The type index of each tag the module defines (exception handling).</summary>
    public List<int> Tags { get; } = [];
    public List<Export> Exports { get; } = [];
    public int? Start { get; set; }
    public List<ElemSegment> Elems { get; } = [];
    public List<DataSegment> Datas { get; } = [];
    public int? DataCount { get; set; }
    public List<CustomSection> Customs { get; } = [];
    public Dictionary<int, string> FunctionNames { get; } = [];
    public string? ModuleName { get; set; }

    // Index spaces (imports first).
    public int ImportedFuncCount { get; set; }
    public int ImportedTableCount { get; set; }
    public int ImportedMemoryCount { get; set; }
    public int ImportedGlobalCount { get; set; }
    public int ImportedTagCount { get; set; }

    public int TotalFuncCount => ImportedFuncCount + Functions.Count;
    public int TotalGlobalCount => ImportedGlobalCount + Globals.Count;
    public int TotalTableCount => ImportedTableCount + Tables.Count;
    public int TotalMemoryCount => ImportedMemoryCount + Memories.Count;
    public int TotalTagCount => ImportedTagCount + Tags.Count;

    public List<Import> FuncImports { get; } = [];
    public List<Import> TableImports { get; } = [];
    public List<Import> MemoryImports { get; } = [];
    public List<Import> GlobalImports { get; } = [];
    public List<Import> TagImports { get; } = [];

    internal void FinishImports()
    {
        foreach (var i in Imports)
        {
            switch (i.Kind)
            {
                case ExternalKind.Func: FuncImports.Add(i); break;
                case ExternalKind.Table: TableImports.Add(i); break;
                case ExternalKind.Memory: MemoryImports.Add(i); break;
                case ExternalKind.Global: GlobalImports.Add(i); break;
                case ExternalKind.Tag: TagImports.Add(i); break;
            }
        }
        ImportedFuncCount = FuncImports.Count;
        ImportedTableCount = TableImports.Count;
        ImportedMemoryCount = MemoryImports.Count;
        ImportedGlobalCount = GlobalImports.Count;
        ImportedTagCount = TagImports.Count;
    }

    public int FuncTypeIndexOf(int funcIndex) =>
        funcIndex < ImportedFuncCount ? FuncImports[funcIndex].TypeIndex : Functions[funcIndex - ImportedFuncCount].TypeIndex;

    public FuncType FuncTypeOf(int funcIndex)
    {
        if (funcIndex < ImportedFuncCount)
            return Types[FuncImports[funcIndex].TypeIndex];
        return Types[Functions[funcIndex - ImportedFuncCount].TypeIndex];
    }

    public GlobalType GlobalTypeOf(int globalIndex) =>
        globalIndex < ImportedGlobalCount ? GlobalImports[globalIndex].Global! : Globals[globalIndex - ImportedGlobalCount].Type;

    public TableType TableTypeOf(int tableIndex) =>
        tableIndex < ImportedTableCount ? TableImports[tableIndex].Table! : Tables[tableIndex - ImportedTableCount];

    /// <summary>The function type of tag <paramref name="tagIndex"/>: its parameters are the exception's values.</summary>
    public FuncType TagTypeOf(int tagIndex)
    {
        if ((uint)tagIndex >= (uint)TotalTagCount) throw new WasmFormatException("unknown tag");
        int ti = tagIndex < ImportedTagCount ? TagImports[tagIndex].TypeIndex : Tags[tagIndex - ImportedTagCount];
        if ((uint)ti >= (uint)Types.Count) throw new WasmFormatException("unknown type");
        return Types[ti];
    }

    public Limits MemoryOf(int memIndex) =>
        memIndex < ImportedMemoryCount ? MemoryImports[memIndex].Memory! : Memories[memIndex - ImportedMemoryCount];

    public ReadOnlySpan<byte> CustomSectionBytes(CustomSection s) => Bytes.AsSpan(s.Start, s.Length);
}

namespace Wasm2Cs.Wasm;

/// <summary>Decodes a WebAssembly binary module (core spec 2.0 plus common post-MVP features).</summary>
public static class Parser
{
    public static Module Parse(byte[] bytes)
    {
        var r = new WasmReader(bytes);
        if (bytes.Length < 8) throw new WasmFormatException("unexpected end");
        if (r.ReadFixedU32() != 0x6D736100) throw new WasmFormatException("magic header not detected");
        if (r.ReadFixedU32() != 1) throw new WasmFormatException("unknown binary version");

        var m = new Module { Bytes = bytes };
        var funcTypeIndices = new List<int>();
        int lastId = 0;
        while (!r.AtEnd)
        {
            byte id = r.ReadByte();
            int size = (int)r.ReadU32();
            int start = r.Position;
            int end = start + size;
            if (end > bytes.Length) throw new WasmFormatException("section size mismatch: unexpected end");
            if (id != 0)
            {
                int order = SectionOrder(id);
                if (order <= lastId) throw new WasmFormatException("unexpected content after last section / junk after last section");
                lastId = order;
            }
            var s = new WasmReader(bytes.AsSpan(0, end), start);
            switch (id)
            {
                case 0: ParseCustom(m, ref s, end); break;
                case 1: ParseTypes(m, ref s); break;
                case 2: ParseImports(m, ref s); break;
                case 3:
                    {
                        uint n = s.ReadU32();
                        for (uint i = 0; i < n; i++) funcTypeIndices.Add((int)s.ReadU32());
                        break;
                    }
                case 4:
                    {
                        uint n = s.ReadU32();
                        for (uint i = 0; i < n; i++)
                        {
                            if (s.PeekByte() == 0x40)
                            {
                                // A table with an initial value (function references).
                                s.ReadByte();
                                if (s.ReadByte() != 0) throw new WasmFormatException("malformed table type");
                                var tt = ReadTableType(m, ref s);
                                m.Tables.Add(tt with { Init = ReadConstExpr(ref s) });
                            }
                            else m.Tables.Add(ReadTableType(m, ref s));
                        }
                        break;
                    }
                case 5:
                    {
                        uint n = s.ReadU32();
                        for (uint i = 0; i < n; i++) m.Memories.Add(ReadLimits(ref s, memory: true));
                        break;
                    }
                case 6:
                    {
                        uint n = s.ReadU32();
                        for (uint i = 0; i < n; i++)
                        {
                            var t = new GlobalType(m.ValTypeOf(s.ReadPType()), ReadMut(ref s));
                            m.Globals.Add(new Global { Type = t, Init = ReadConstExpr(ref s) });
                        }
                        break;
                    }
                case 7:
                    {
                        uint n = s.ReadU32();
                        var names = new HashSet<string>();
                        for (uint i = 0; i < n; i++)
                        {
                            string name = s.ReadName();
                            var kind = (ExternalKind)s.ReadByte();
                            int idx = (int)s.ReadU32();
                            if (!names.Add(name)) throw new WasmFormatException("duplicate export name");
                            m.Exports.Add(new Export { Name = name, Kind = kind, Index = idx });
                        }
                        break;
                    }
                case 8: m.Start = (int)s.ReadU32(); break;
                case 9: ParseElems(m, ref s); break;
                case 10: ParseCode(m, ref s, funcTypeIndices); break;
                case 11: ParseDatas(m, ref s); break;
                case 12: m.DataCount = (int)s.ReadU32(); break;
                case 13:
                    {
                        uint n = s.ReadU32();
                        for (uint i = 0; i < n; i++)
                        {
                            if (s.ReadByte() != 0) throw new WasmFormatException("malformed tag attribute");
                            m.Tags.Add((int)s.ReadU32());
                        }
                        break;
                    }
                default: throw new WasmFormatException($"malformed section id {id}");
            }
            if (s.Position != end) throw new WasmFormatException("section size mismatch");
            r.Position = end;
        }
        if (funcTypeIndices.Count != m.Functions.Count)
            throw new WasmFormatException("function and code section have inconsistent lengths");
        if (m.DataCount is int dc && dc != m.Datas.Count)
            throw new WasmFormatException("data count and data section have inconsistent lengths");
        m.FinishImports();
        return m;
    }

    private static int SectionOrder(byte id) => id switch
    {
        1 => 1, 2 => 2, 3 => 3, 4 => 4, 5 => 5, 13 => 6, 6 => 7, 7 => 8, 8 => 9, 9 => 10, 12 => 11, 10 => 12, 11 => 13,
        _ => throw new WasmFormatException($"malformed section id {id}"),
    };

    private static bool ReadMut(ref WasmReader s)
    {
        byte b = s.ReadByte();
        return b switch { 0 => false, 1 => true, _ => throw new WasmFormatException("malformed mutability") };
    }

    private static void ParseCustom(Module m, ref WasmReader s, int end)
    {
        string name = s.ReadName();
        int start = s.Position;
        m.Customs.Add(new CustomSection { Name = name, Start = start, Length = end - start });
        if (name == "name")
        {
            try
            {
                ParseNames(m, new WasmReader(m.Bytes.AsSpan(0, end), start));
            }
            catch (WasmFormatException)
            {
                // A malformed name section is ignored, as the spec allows.
            }
        }
        s.Position = end;
    }

    private static void ParseNames(Module m, WasmReader s)
    {
        while (!s.AtEnd)
        {
            byte sub = s.ReadByte();
            int size = (int)s.ReadU32();
            int end = s.Position + size;
            if (sub == 0)
            {
                m.ModuleName = s.ReadName();
            }
            else if (sub == 1)
            {
                uint n = s.ReadU32();
                for (uint i = 0; i < n; i++)
                {
                    int idx = (int)s.ReadU32();
                    m.FunctionNames[idx] = s.ReadName();
                }
            }
            s.Position = end;
        }
    }

    private static void ParseTypes(Module m, ref WasmReader s)
    {
        uint n = s.ReadU32();
        for (uint i = 0; i < n; i++)
        {
            if (s.PeekByte() == 0x4E)
            {
                // A rec group (GC).
                s.ReadByte();
                uint k = s.ReadU32();
                int start = m.TypeDefs.Count;
                for (uint j = 0; j < k; j++) m.TypeDefs.Add(ReadSubType(ref s, start, (int)k, rec: true));
            }
            else m.TypeDefs.Add(ReadSubType(ref s, m.TypeDefs.Count, 1, rec: false));
        }
        // Value types now that every index is known (a rec group refers forward).
        foreach (var d in m.TypeDefs)
        {
            if (d.Super is int sup && sup >= m.TypeDefs.Count) throw new WasmFormatException("unknown type");
            if (d.Kind == CompKind.Func)
                m.Types.Add(new FuncType([.. d.Params.Select(m.ValTypeOf)], [.. d.Results.Select(m.ValTypeOf)]));
            else
            {
                foreach (var f in d.Fields) m.ValTypeOf(f.Storage);
                m.Types.Add(new FuncType([], []));
            }
        }
    }

    /// <summary>A type of the type section: sub (0x50), sub final (0x4F) or a bare composite type.</summary>
    private static TypeDef ReadSubType(ref WasmReader s, int groupStart, int groupSize, bool rec)
    {
        byte b = s.ReadByte();
        bool final = true, explicitSub = false;
        int? super = null;
        if (b is 0x50 or 0x4F)
        {
            explicitSub = true;
            final = b == 0x4F;
            uint ns = s.ReadU32();
            if (ns > 1) throw new WasmFormatException("multiple supertypes");
            if (ns == 1) super = (int)s.ReadU32();
            b = s.ReadByte();
        }
        TypeDef d;
        switch (b)
        {
            case 0x60:
                {
                    var ps = new PType[s.ReadU32()];
                    for (int j = 0; j < ps.Length; j++) ps[j] = s.ReadPType();
                    var rs = new PType[s.ReadU32()];
                    for (int j = 0; j < rs.Length; j++) rs[j] = s.ReadPType();
                    if (ps.Any(p => p.IsPacked) || rs.Any(p => p.IsPacked)) throw new WasmFormatException("malformed value type");
                    d = new TypeDef { Kind = CompKind.Func, Params = ps, Results = rs, Super = super, Final = final, GroupStart = groupStart, GroupSize = groupSize };
                    d.IsGc = !final || super != null || groupSize > 1 || ps.Any(IsGcType) || rs.Any(IsGcType);
                    break;
                }
            case 0x5F:
                {
                    var fs = new FieldType[s.ReadU32()];
                    for (int j = 0; j < fs.Length; j++) fs[j] = ReadFieldType(ref s);
                    d = new TypeDef { Kind = CompKind.Struct, Fields = fs, Super = super, Final = final, GroupStart = groupStart, GroupSize = groupSize, IsGc = true };
                    break;
                }
            case 0x5E:
                d = new TypeDef { Kind = CompKind.Array, Fields = [ReadFieldType(ref s)], Super = super, Final = final, GroupStart = groupStart, GroupSize = groupSize, IsGc = true };
                break;
            default:
                throw new WasmFormatException($"malformed type form 0x{b:x2}");
        }
        _ = explicitSub;
        _ = rec;
        return d;
    }

    private static FieldType ReadFieldType(ref WasmReader s)
    {
        var t = s.ReadPType();
        byte mut = s.ReadByte();
        if (mut > 1) throw new WasmFormatException("malformed mutability");
        return new FieldType(t, mut == 1);
    }

    /// <summary>Whether a value type needs GC's type identity: anything but numbers and the nullable func, extern and exn references.</summary>
    private static bool IsGcType(PType p) => p.IsRef && !(p.Nullable && p.AbstractByte is 0x70 or 0x6F or 0x69);

    private static void ParseImports(Module m, ref WasmReader s)
    {
        uint n = s.ReadU32();
        for (uint i = 0; i < n; i++)
        {
            string mod = s.ReadName();
            string name = s.ReadName();
            byte kind = s.ReadByte();
            switch (kind)
            {
                case 0:
                    m.Imports.Add(new Import { Module = mod, Name = name, Kind = ExternalKind.Func, TypeIndex = (int)s.ReadU32() });
                    break;
                case 1:
                    m.Imports.Add(new Import { Module = mod, Name = name, Kind = ExternalKind.Table, Table = ReadTableType(m, ref s) });
                    break;
                case 2:
                    m.Imports.Add(new Import { Module = mod, Name = name, Kind = ExternalKind.Memory, Memory = ReadLimits(ref s, memory: true) });
                    break;
                case 3:
                    m.Imports.Add(new Import { Module = mod, Name = name, Kind = ExternalKind.Global, Global = new GlobalType(m.ValTypeOf(s.ReadPType()), ReadMut(ref s)) });
                    break;
                case 4:
                    if (s.ReadByte() != 0) throw new WasmFormatException("malformed tag attribute");
                    m.Imports.Add(new Import { Module = mod, Name = name, Kind = ExternalKind.Tag, TypeIndex = (int)s.ReadU32() });
                    break;
                default:
                    throw new WasmFormatException("malformed import kind");
            }
        }
    }

    private static TableType ReadTableType(Module m, ref WasmReader s)
    {
        var p = s.ReadPType();
        if (!p.IsRef) throw new WasmFormatException("malformed reference type");
        var et = m.ValTypeOf(p);
        return new TableType(et, ReadLimits(ref s, memory: false));
    }

    private static Limits ReadLimits(ref WasmReader s, bool memory)
    {
        byte flags = s.ReadByte();
        if (flags > 7) throw new WasmFormatException("integer too large");
        bool hasMax = (flags & 1) != 0;
        bool shared = (flags & 2) != 0;
        bool is64 = (flags & 4) != 0;
        ulong min = is64 ? s.ReadU64() : s.ReadU32();
        ulong? max = hasMax ? (is64 ? s.ReadU64() : s.ReadU32()) : null;
        return new Limits(min, max, shared, is64);
    }

    /// <summary>Reads a constant expression up to and including its <c>end</c>.</summary>
    public static ConstExpr ReadConstExpr(ref WasmReader s)
    {
        int start = s.Position;
        while (true)
        {
            byte op = s.ReadByte();
            switch (op)
            {
                case 0x0B:
                    return new ConstExpr { Code = s.ReadBytesFrom(start) };
                case 0x41: s.ReadS32(); break;
                case 0x42: s.ReadS64(); break;
                case 0x43: s.ReadBytes(4); break;
                case 0x44: s.ReadBytes(8); break;
                case 0x23: s.ReadU32(); break;
                case 0xD0: s.ReadHeapType(); break;
                case 0xD2: s.ReadU32(); break;
                case 0x6A: case 0x6B: case 0x6C: case 0x7C: case 0x7D: case 0x7E: break;
                case 0xFB:
                    switch (s.ReadU32())
                    {
                        case 0: case 1: case 6: case 7: s.ReadU32(); break; // struct.new(_default), array.new(_default)
                        case 8: s.ReadU32(); s.ReadU32(); break; // array.new_fixed
                        case 26: case 27: case 28: break; // any.convert_extern, extern.convert_any, ref.i31
                        default: throw new WasmFormatException("constant expression required");
                    }
                    break;
                case 0xFD:
                    if (s.ReadU32() != 12) throw new WasmFormatException("constant expression required");
                    s.ReadBytes(16);
                    break;
                default:
                    throw new WasmFormatException("constant expression required");
            }
        }
    }

    private static void ParseElems(Module m, ref WasmReader s)
    {
        uint n = s.ReadU32();
        for (uint i = 0; i < n; i++)
        {
            uint flags = s.ReadU32();
            if (flags > 7) throw new WasmFormatException("malformed elements segment kind");
            bool passiveOrDecl = (flags & 1) != 0;
            bool explicitTable = (flags & 2) != 0;
            bool usesExprs = (flags & 4) != 0;
            var mode = !passiveOrDecl ? SegmentMode.Active : explicitTable ? SegmentMode.Declarative : SegmentMode.Passive;
            int table = 0;
            ConstExpr? offset = null;
            if (mode == SegmentMode.Active)
            {
                if (explicitTable) table = (int)s.ReadU32();
                offset = ReadConstExpr(ref s);
            }
            ValType et = ValType.FuncRef;
            if (passiveOrDecl || explicitTable)
            {
                if (usesExprs) et = m.ValTypeOf(s.ReadPType());
                else if (s.ReadByte() != 0) throw new WasmFormatException("malformed element kind");
            }
            uint count = s.ReadU32();
            if (!usesExprs)
            {
                var idx = new int[count];
                for (int j = 0; j < count; j++) idx[j] = (int)s.ReadU32();
                m.Elems.Add(new ElemSegment { Mode = mode, Table = table, Offset = offset, ElemType = et, FuncIndices = idx });
            }
            else
            {
                var exprs = new ConstExpr[count];
                for (int j = 0; j < count; j++) exprs[j] = ReadConstExpr(ref s);
                // Collapse to plain indices when possible.
                int[]? idx = new int[count];
                for (int j = 0; j < count; j++)
                {
                    var c = exprs[j].Code;
                    if (c.Length >= 2 && c[0] == 0xD2)
                    {
                        var rr = new WasmReader(c, 1);
                        idx[j] = (int)rr.ReadU32();
                        if (rr.ReadByte() != 0x0B) { idx = null; break; }
                    }
                    else if (c.Length == 3 && c[0] == 0xD0 && c[2] == 0x0B)
                    {
                        idx[j] = -1;
                    }
                    else { idx = null; break; }
                }
                m.Elems.Add(idx != null
                    ? new ElemSegment { Mode = mode, Table = table, Offset = offset, ElemType = et, FuncIndices = idx }
                    : new ElemSegment { Mode = mode, Table = table, Offset = offset, ElemType = et, Exprs = exprs });
            }
        }
    }

    private static void ParseDatas(Module m, ref WasmReader s)
    {
        uint n = s.ReadU32();
        for (uint i = 0; i < n; i++)
        {
            uint flags = s.ReadU32();
            SegmentMode mode;
            int mem = 0;
            ConstExpr? offset = null;
            switch (flags)
            {
                case 0: mode = SegmentMode.Active; offset = ReadConstExpr(ref s); break;
                case 1: mode = SegmentMode.Passive; break;
                case 2: mode = SegmentMode.Active; mem = (int)s.ReadU32(); offset = ReadConstExpr(ref s); break;
                default: throw new WasmFormatException("malformed data segment kind");
            }
            int len = (int)s.ReadU32();
            int start = s.Position;
            s.ReadBytes(len);
            m.Datas.Add(new DataSegment { Mode = mode, Memory = mem, Offset = offset, DataStart = start, DataLength = len });
        }
    }

    private static void ParseCode(Module m, ref WasmReader s, List<int> typeIndices)
    {
        uint n = s.ReadU32();
        if (n != typeIndices.Count) throw new WasmFormatException("function and code section have inconsistent lengths");
        for (int i = 0; i < n; i++)
        {
            int size = (int)s.ReadU32();
            int end = s.Position + size;
            uint groups = s.ReadU32();
            var locals = new List<ValType>();
            ulong total = 0;
            for (uint g = 0; g < groups; g++)
            {
                uint cnt = s.ReadU32();
                total += cnt;
                if (total > 50000) throw new WasmFormatException("too many locals");
                var t = s.ReadValType();
                for (uint k = 0; k < cnt; k++) locals.Add(t);
            }
            var f = new Function { TypeIndex = typeIndices[i], Locals = [.. locals], BodyStart = s.Position, BodyEnd = end };
            if (end > s.Length || end <= f.BodyStart || m.Bytes[end - 1] != 0x0B)
                throw new WasmFormatException("section size mismatch");
            m.Functions.Add(f);
            s.Position = end;
        }
    }
}

internal static class WasmReaderExtensions
{
    public static byte[] ReadBytesFrom(this ref WasmReader r, int start)
    {
        int end = r.Position;
        r.Position = start;
        var b = r.ReadBytes(end - start).ToArray();
        return b;
    }
}

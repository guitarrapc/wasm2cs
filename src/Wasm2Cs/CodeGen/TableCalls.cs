using Wasm2Cs.Wasm;

namespace Wasm2Cs.CodeGen;

/// <summary>
/// Puts named functions in table 0, just past its entries, and has every direct call to them go
/// through those entries instead (<see cref="TranslateOptions.TableCalls"/>): a host can then put a
/// function of its own in an entry, and call what the entry held for the function's own work.
/// </summary>
internal static class TableCalls
{
    /// <summary>Changes <paramref name="m"/> so: the slot of each function, by function index.</summary>
    public static Dictionary<int, int> Apply(Module m, IReadOnlyList<string> names)
    {
        var slots = new Dictionary<int, int>();
        if (names.Count == 0) return slots;
        if (m.ImportedTableCount != 0 || m.Tables.Count == 0 || m.Tables[0].ElemType != ValType.FuncRef)
            throw new WasmFormatException("table calls need a table 0 of funcref that the module defines");
        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (index, name) in m.FunctionNames) byName.TryAdd(name, index);
        foreach (var e in m.Exports)
            if (e.Kind == ExternalKind.Func) byName.TryAdd(e.Name, e.Index);
        var table = m.Tables[0];
        ulong first = table.Limits.Min;
        if (first + (ulong)names.Count > uint.MaxValue)
            throw new WasmFormatException("table 0 is too large for table calls");
        var funcs = new int[names.Count];
        for (int i = 0; i < names.Count; i++)
        {
            if (!byName.TryGetValue(names[i], out int f))
                throw new WasmFormatException($"table calls: no function named {names[i]}");
            if (!slots.TryAdd(f, (int)first + i))
                throw new WasmFormatException($"table calls: {names[i]} is named twice");
            funcs[i] = f;
        }
        // The table grows by the entries, as large at most as it was plus them (a table whose
        // maximum it already reached keeps its other entries where they are).
        ulong? max = table.Limits.Max is { } x ? x + (ulong)names.Count : null;
        m.Tables[0] = table with { Limits = table.Limits with { Min = first + (ulong)names.Count, Max = max } };
        var offset = new List<byte> { 0x41 };
        long v = (long)first;
        while (true)
        {
            byte b = (byte)(v & 0x7f);
            v >>= 7;
            bool done = v == 0 && (b & 0x40) == 0;
            offset.Add(done ? b : (byte)(b | 0x80));
            if (done) break;
        }
        offset.Add(0x0B);
        m.Elems.Add(new ElemSegment
        {
            Mode = SegmentMode.Active,
            Table = 0,
            Offset = new ConstExpr { Code = [.. offset] },
            ElemType = ValType.FuncRef,
            FuncIndices = funcs,
        });
        return slots;
    }
}

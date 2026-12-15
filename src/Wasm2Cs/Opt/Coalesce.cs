using Wasm2Cs.Wasm;

namespace Wasm2Cs.Opt;

/// <summary>
/// Shares locals between short-lived values. The tree puts a value that waits on the stack into a
/// local of its own, and the inliner gives the caller every local of the callee: left as they are,
/// a large function ends up with hundreds of locals, past what the .NET JIT tracks in registers.
/// A local written once and read at most once after it (as the spills are) lives from its write to
/// its read, or to the end of a loop that holds the read but not the write; locals of one type
/// whose lives do not overlap become one. Locals nothing reads or writes are dropped.
/// </summary>
internal static class Coalesce
{
    private sealed class Info
    {
        public int Sets, Gets, Tees;
        public int Def = -1, Use = -1;
    }

    /// <param name="firstNew">The first local the optimizer added: only those are shared, since
    /// their write comes before their read on every path (a local of the module's own may be read
    /// where it was never written, and must read zero there).</param>
    public static void Run(FuncIr f, int firstNew)
    {
        int np = f.Type.Params.Length;
        var info = new Info[f.Locals.Count];
        for (int i = 0; i < info.Length; i++) info[i] = new Info();
        var loops = new List<(int Start, int End)>();
        int pos = 0;
        Number(f.Body, info, loops, ref pos);

        // The new locals: parameters first, then the ones kept as they are, then the shared ones.
        var map = new int[f.Locals.Count];
        var locals = new List<ValType>(f.Locals.Take(np));
        for (int i = 0; i < np; i++) map[i] = i;
        var candidates = new List<(int Local, int Start, int End)>();
        for (int i = np; i < info.Length; i++)
        {
            var x = info[i];
            if (x.Sets + x.Gets + x.Tees == 0) { map[i] = -1; continue; }
            if (i >= firstNew && x.Sets == 1 && x.Tees == 0 && x.Gets <= 1 && (x.Gets == 0 || x.Def < x.Use))
            {
                int end = x.Gets == 0 ? x.Def : x.Use;
                foreach (var (s, e) in loops)
                    if (s <= end && end <= e && !(s <= x.Def && x.Def <= e) && e > end) end = e;
                candidates.Add((i, x.Def, end));
                continue;
            }
            map[i] = locals.Count;
            locals.Add(f.Locals[i]);
        }
        // Interval colouring per type: a slot is free again past the end of the life it holds.
        candidates.Sort((a, b) => a.Start.CompareTo(b.Start));
        var slots = new Dictionary<ValType, List<(int Local, int FreeAt)>>();
        foreach (var (local, start, end) in candidates)
        {
            var t = f.Locals[local];
            if (!slots.TryGetValue(t, out var list)) slots[t] = list = [];
            int k = list.FindIndex(s => s.FreeAt < start);
            if (k < 0)
            {
                list.Add((locals.Count, end));
                map[local] = locals.Count;
                locals.Add(t);
            }
            else
            {
                map[local] = list[k].Local;
                list[k] = (list[k].Local, end);
            }
        }
        Remap(f.Body, map);
        f.Locals.Clear();
        f.Locals.AddRange(locals);
    }

    /// <summary>Numbers the tree in evaluation order: writes and reads of locals, and loops.</summary>
    private static void Number(Node n, Info[] info, List<(int, int)> loops, ref int pos)
    {
        if (n.Kind == NodeKind.Loop)
        {
            int start = pos;
            foreach (var s in n.Body!) Number(s, info, loops, ref pos);
            loops.Add((start, pos));
            pos++;
            return;
        }
        foreach (var o in n.Ops) Number(o, info, loops, ref pos);
        if (n.Body != null) foreach (var s in n.Body) Number(s, info, loops, ref pos);
        if (n.Else != null) foreach (var s in n.Else) Number(s, info, loops, ref pos);
        switch (n.Kind)
        {
            case NodeKind.LocalGet: info[n.Index].Gets++; info[n.Index].Use = pos; break;
            case NodeKind.LocalSet: info[n.Index].Sets++; info[n.Index].Def = pos; break;
            case NodeKind.LocalTee: info[n.Index].Tees++; break;
        }
        pos++;
    }

    private static void Remap(Node n, int[] map)
    {
        if (n.Kind is NodeKind.LocalGet or NodeKind.LocalSet or NodeKind.LocalTee) n.Index = map[n.Index];
        foreach (var o in n.Ops) Remap(o, map);
        if (n.Body != null) foreach (var s in n.Body) Remap(s, map);
        if (n.Else != null) foreach (var s in n.Else) Remap(s, map);
    }
}

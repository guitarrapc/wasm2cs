namespace Wasm2Cs.Opt;

/// <summary>
/// Rematerialization: a local written once with a cheap value of locals nothing writes (unchanged
/// parameters) and constants is replaced by that value at each read. LLVM computes such values
/// early (the page-table indices of an address at the top of a function); kept in a local that a
/// cold path after a call still reads, the value ties up a register or a stack slot on the hot path
/// too. Recomputed where it is read, it costs an instruction or two there and nothing elsewhere.
/// </summary>
internal static class Remat
{
    /// <summary>The most instructions a value may take.</summary>
    private const int MaxOps = 2;

    public static bool Run(FuncIr f)
    {
        var writes = new int[f.Locals.Count];
        var reads = new int[f.Locals.Count];
        Count(f.Body, writes, reads);
        var values = new Dictionary<int, Node>();
        Find(f.Body.Body!, writes, reads, values);
        if (values.Count == 0) return false;
        Replace(f.Body, values);
        return true;
    }

    private static void Count(Node n, int[] writes, int[] reads)
    {
        if (n.Kind is NodeKind.LocalSet or NodeKind.LocalTee) writes[n.Index]++;
        else if (n.Kind == NodeKind.LocalGet) reads[n.Index]++;
        foreach (var o in n.Ops) Count(o, writes, reads);
        if (n.Body != null) foreach (var s in n.Body) Count(s, writes, reads);
        if (n.Else != null) foreach (var s in n.Else) Count(s, writes, reads);
    }

    /// <summary>
    /// Sets at statement level whose reads all come later in the same list: every path to such a
    /// read runs the set first (a branch leaves the list or restarts a loop at its first statement).
    /// </summary>
    private static void Find(List<Node> list, int[] writes, int[] reads, Dictionary<int, Node> values)
    {
        for (int i = 0; i < list.Count; i++)
        {
            var s = list[i];
            if (s.Kind == NodeKind.LocalSet && writes[s.Index] == 1 && reads[s.Index] > 0 && !values.ContainsKey(s.Index))
            {
                int ops = 0;
                if (Cheap(s.Ops[0], writes, ref ops) && ops > 0 && ReadsAfter(list, i, s.Index) == reads[s.Index])
                {
                    values[s.Index] = s.Ops[0];
                    list.RemoveAt(i--);
                    continue;
                }
            }
            if (s.Body != null) Find(s.Body, writes, reads, values);
            if (s.Else != null) Find(s.Else, writes, reads, values);
        }
    }

    private static bool Cheap(Node n, int[] writes, ref int ops)
    {
        switch (n.Kind)
        {
            case NodeKind.Const:
                return true;
            case NodeKind.LocalGet:
                return writes[n.Index] == 0;
            case NodeKind.Numeric when !Fold.MayTrap(n.Op) && n.Op < 0xFC00:
                if (++ops > MaxOps) return false;
                foreach (var o in n.Ops) if (!Cheap(o, writes, ref ops)) return false;
                return true;
            default:
                return false;
        }
    }

    private static int ReadsAfter(List<Node> list, int i, int x)
    {
        int c = 0;
        for (int j = i + 1; j < list.Count; j++) c += Reads(list[j], x);
        return c;
    }

    private static int Reads(Node n, int x)
    {
        int c = n.Kind == NodeKind.LocalGet && n.Index == x ? 1 : 0;
        foreach (var o in n.Ops) c += Reads(o, x);
        if (n.Body != null) foreach (var s in n.Body) c += Reads(s, x);
        if (n.Else != null) foreach (var s in n.Else) c += Reads(s, x);
        return c;
    }

    private static void Replace(Node n, Dictionary<int, Node> values)
    {
        for (int i = 0; i < n.Ops.Length; i++)
        {
            var o = n.Ops[i];
            if (o.Kind == NodeKind.LocalGet && values.TryGetValue(o.Index, out var v)) n.Ops[i] = Clone(v);
            else Replace(o, values);
        }
        if (n.Body != null) Replace(n.Body, values);
        if (n.Else != null) Replace(n.Else, values);
    }

    // A block's last entry can be a read: the value it ends with.
    private static void Replace(List<Node> list, Dictionary<int, Node> values)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Kind == NodeKind.LocalGet && values.TryGetValue(list[i].Index, out var v)) list[i] = Clone(v);
            else Replace(list[i], values);
        }
    }

    private static Node Clone(Node v) => new()
    {
        Kind = v.Kind,
        Op = v.Op,
        Type = v.Type,
        Bits = v.Bits,
        Index = v.Index,
        Ops = [.. v.Ops.Select(Clone)],
    };
}

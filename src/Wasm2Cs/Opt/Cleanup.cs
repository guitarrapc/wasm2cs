namespace Wasm2Cs.Opt;

/// <summary>
/// Dead-code elimination on the tree: writes to locals that are never read (the value stays when
/// it has an effect), and blocks and loops no branch targets (their statements move into the
/// enclosing list, which leaves fewer labels for the C# compiler).
/// </summary>
internal static class Cleanup
{
    public static bool DeadStores(FuncIr f)
    {
        var reads = new int[f.Locals.Count];
        CountReads(f.Body, reads);
        bool changed = false;
        Rewrite(f.Body, reads, ref changed);
        return changed;
    }

    private static void CountReads(Node n, int[] reads)
    {
        if (n.Kind == NodeKind.LocalGet) reads[n.Index]++;
        foreach (var o in n.Ops) CountReads(o, reads);
        if (n.Body != null) foreach (var s in n.Body) CountReads(s, reads);
        if (n.Else != null) foreach (var s in n.Else) CountReads(s, reads);
    }

    private static void Rewrite(Node n, int[] reads, ref bool changed)
    {
        for (int i = 0; i < n.Ops.Length; i++) n.Ops[i] = Expr(n.Ops[i], reads, ref changed);
        if (n.Body != null) Stmts(n.Body, reads, ref changed);
        if (n.Else != null) Stmts(n.Else, reads, ref changed);
    }

    private static void Stmts(List<Node> list, int[] reads, ref bool changed)
    {
        for (int i = 0; i < list.Count; i++)
        {
            var s = Expr(list[i], reads, ref changed);
            if (s.Kind == NodeKind.LocalSet && reads[s.Index] == 0)
            {
                changed = true;
                s = Node.DropOf(s.Ops[0]);
            }
            if (s.Kind == NodeKind.Drop && Fold.IsPure(s.Ops[0]))
            {
                changed = true;
                list.RemoveAt(i--);
                continue;
            }
            if (s.Kind == NodeKind.Drop && s.Ops[0].Kind == NodeKind.LocalTee && reads[s.Ops[0].Index] > 0)
            {
                // A tee whose value is dropped is a set.
                changed = true;
                s = Node.Set(s.Ops[0].Index, s.Ops[0].Ops[0]);
            }
            list[i] = s;
        }
    }

    private static Node Expr(Node n, int[] reads, ref bool changed)
    {
        Rewrite(n, reads, ref changed);
        if (n.Kind == NodeKind.LocalTee && reads[n.Index] == 0)
        {
            changed = true;
            return n.Ops[0];
        }
        return n;
    }

    /// <summary>
    /// Moves the statements of untyped blocks and loops that no branch targets into their parent.
    /// With a step budget loops stay: each counts a step when it is entered.
    /// </summary>
    public static bool Flatten(FuncIr f, bool steps)
    {
        var targets = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        Targets(f.Body, targets);
        bool changed = false;
        Flatten(f.Body, targets, steps, ref changed);
        return changed;
    }

    private static void Targets(Node n, HashSet<Node> t)
    {
        if (n.Target != null) t.Add(n.Target);
        if (n.Targets != null) foreach (var x in n.Targets) t.Add(x);
        foreach (var o in n.Ops) Targets(o, t);
        if (n.Body != null) foreach (var s in n.Body) Targets(s, t);
        if (n.Else != null) foreach (var s in n.Else) Targets(s, t);
    }

    private static void Flatten(Node n, HashSet<Node> targets, bool steps, ref bool changed)
    {
        foreach (var o in n.Ops) Flatten(o, targets, steps, ref changed);
        if (n.Body != null) Flatten(n.Body, targets, steps, ref changed);
        if (n.Else != null) Flatten(n.Else, targets, steps, ref changed);
    }

    private static void Flatten(List<Node> list, HashSet<Node> targets, bool steps, ref bool changed)
    {
        for (int i = 0; i < list.Count; i++)
        {
            var s = list[i];
            Flatten(s, targets, steps, ref changed);
            if ((s.Kind == NodeKind.Block || (s.Kind == NodeKind.Loop && !steps)) && s.BlockType == null && !targets.Contains(s))
            {
                list.RemoveAt(i);
                list.InsertRange(i, s.Body!);
                i += s.Body!.Count - 1;
                changed = true;
            }
        }
    }
}

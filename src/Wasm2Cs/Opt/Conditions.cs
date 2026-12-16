namespace Wasm2Cs.Opt;

/// <summary>
/// A condition kept in a local only for a branch a few statements later is moved into the branch.
/// LLVM's rotated loops compute the exit test from the old counter, then advance the counter, then
/// branch: <c>x = i &lt; n; i = i + 1; br_if x</c>. Kept in a local, the test becomes a setcc, a
/// zero-extension and a test in front of the branch. When the statements in between write a local
/// the test reads, they run on both edges instead: <c>if (i &lt; n) { i = i + 1; br } i = i + 1;</c>
/// evaluates the test where it was and branches on the flags.
/// </summary>
internal static class Conditions
{
    /// <summary>The most statements between the test and the branch.</summary>
    private const int MaxBetween = 3;
    /// <summary>The most nodes the statements between may have when they are duplicated.</summary>
    private const int MaxCopied = 16;

    public static bool Run(FuncIr f)
    {
        bool changed = false;
        Walk(f.Body, ref changed);
        return changed;
    }

    private static void Walk(Node n, ref bool changed)
    {
        foreach (var o in n.Ops) Walk(o, ref changed);
        if (n.Body != null) Stmts(n.Body, ref changed);
        if (n.Else != null) Stmts(n.Else, ref changed);
    }

    private static void Stmts(List<Node> list, ref bool changed)
    {
        for (int i = 0; i < list.Count; i++)
        {
            Walk(list[i], ref changed);
            if (IfBranch(list, i)) changed = true;
            else if (Try(list, i) || Tee(list, i)) changed = true;
        }
    }

    private static bool Try(List<Node> list, int i)
    {
        var set = list[i];
        if (set.Kind != NodeKind.LocalSet || set.Ops[0].Kind != NodeKind.Numeric || !Fold.IsBool(set.Ops[0]) || !OverLocals(set.Ops[0])) return false;
        int x = set.Index;
        var test = set.Ops[0];
        for (int j = i + 1; j < list.Count && j <= i + 1 + MaxBetween; j++)
        {
            var t = list[j];
            if (t.Kind is NodeKind.BrIf or NodeKind.If && t.Ops.Length == 1 && Branches(t.Ops[0], x) is int taken)
            {
                var between = list.GetRange(i + 1, j - i - 1);
                var read = new HashSet<int>();
                Locals(test, read);
                bool written = between.Any(s => read.Contains(s.Index));
                // The local keeps its value on each edge (a later pass drops what nothing reads).
                var on = Node.Set(x, Node.I32(taken));
                var off = Node.Set(x, Node.I32(1 - taken));
                if (t.Kind == NodeKind.If)
                {
                    if (written) return false;
                    t.Ops[0] = Cond(t.Ops[0], test);
                    t.Body!.Insert(0, on);
                    (t.Else ??= []).Insert(0, off);
                    list.RemoveAt(i);
                    return true;
                }
                if (written && between.Sum(Size) > MaxCopied) return false;
                var branch = new Node
                {
                    Kind = NodeKind.If,
                    Op = 0x04,
                    Ops = [Cond(t.Ops[0], test)],
                    // Unchanged operands: the test moves to the branch. Changed ones: the statements in
                    // between run on the branch's edge too, after the test.
                    Body = [on, .. written ? between.Select(Clone) : [], new Node { Kind = NodeKind.Br, Op = 0x0C, Target = t.Target }],
                };
                if (written)
                {
                    list[i] = branch;
                    list[j] = off;
                }
                else
                {
                    list.RemoveAt(i);
                    list[j - 1] = branch;
                    list.Insert(j, off);
                }
                return true;
            }
            // Only plain writes of other locals in between, of values that cannot branch or call,
            // and that do not read the condition.
            if (t.Kind != NodeKind.LocalSet || t.Index == x || !Plain(t.Ops[0]) || Reads(t.Ops[0], x)) return false;
        }
        return false;
    }

    /// <summary>
    /// A branch on a test it also keeps in a local (<c>br_if (local.tee x (i &lt; n))</c>): the branch
    /// tests the comparison and each edge sets the local.
    /// </summary>
    private static bool Tee(List<Node> list, int i)
    {
        var t = list[i];
        if (t.Kind is not (NodeKind.BrIf or NodeKind.If) || t.Ops.Length != 1) return false;
        var c = t.Ops[0];
        var tee = c.Kind == NodeKind.LocalTee ? c : c.Kind == NodeKind.Numeric && c.Op == 0x45 && c.Ops[0].Kind == NodeKind.LocalTee ? c.Ops[0] : null;
        if (tee == null || tee.Ops[0].Kind != NodeKind.Numeric || !Fold.IsBool(tee.Ops[0])) return false;
        int taken = ReferenceEquals(tee, c) ? 1 : 0;
        int x = tee.Index;
        if (ReferenceEquals(tee, c)) t.Ops[0] = tee.Ops[0];
        else c.Ops[0] = tee.Ops[0];
        var on = Node.Set(x, Node.I32(taken));
        var off = Node.Set(x, Node.I32(1 - taken));
        if (t.Kind == NodeKind.If)
        {
            t.Body!.Insert(0, on);
            (t.Else ??= []).Insert(0, off);
            return true;
        }
        list[i] = new Node { Kind = NodeKind.If, Op = 0x04, Ops = [t.Ops[0]], Body = [on, new Node { Kind = NodeKind.Br, Op = 0x0C, Target = t.Target }] };
        list.Insert(i + 1, off);
        return true;
    }

    /// <summary>
    /// The value of <paramref name="x"/> when a condition on it holds: the condition is the local
    /// itself, its eqz, or its comparison with zero. Null for any other condition.
    /// </summary>
    private static int? Branches(Node c, int x)
    {
        if (IsX(c, x)) return 1;
        if (c.Kind == NodeKind.Numeric && c.Op == 0x45 && IsX(c.Ops[0], x)) return 0;
        if (c.Kind == NodeKind.Numeric && c.Op is 0x46 or 0x47 && IsX(c.Ops[0], x) && c.Ops[1] is { Kind: NodeKind.Const, Bits: 0 })
            return c.Op == 0x47 ? 1 : 0;
        return null;
    }

    private static bool IsX(Node n, int x) => n.Kind == NodeKind.LocalGet && n.Index == x;

    /// <summary>The condition with the test in place of the local (cloned: the local's set may stay).</summary>
    private static Node Cond(Node c, Node test)
    {
        if (c.Kind == NodeKind.LocalGet) return Clone(test);
        c.Ops[0] = Clone(test);
        return c;
    }

    /// <summary>An if whose only statement is a branch without a value is a br_if.</summary>
    private static bool IfBranch(List<Node> list, int i)
    {
        var n = list[i];
        if (n.Kind != NodeKind.If || n.BlockType != null || n.Else is { Count: > 0 } || n.Body is not [{ Kind: NodeKind.Br, Ops: [] } br]) return false;
        list[i] = new Node { Kind = NodeKind.BrIf, Op = 0x0D, Ops = [n.Ops[0]], Target = br.Target };
        return true;
    }

    /// <summary>Whether a tree reads only locals and constants, and cannot trap.</summary>
    private static bool OverLocals(Node n)
    {
        switch (n.Kind)
        {
            case NodeKind.Const or NodeKind.LocalGet:
                return true;
            case NodeKind.Numeric when !Fold.MayTrap(n.Op):
            case NodeKind.Select:
                foreach (var o in n.Ops) if (!OverLocals(o)) return false;
                return true;
            default:
                return false;
        }
    }

    /// <summary>Whether a tree computes a value without writing, calling or branching (loads may trap).</summary>
    private static bool Plain(Node n)
    {
        if (n.Kind is not (NodeKind.Const or NodeKind.LocalGet or NodeKind.GlobalGet or NodeKind.Numeric or NodeKind.Select or NodeKind.Load)) return false;
        foreach (var o in n.Ops) if (!Plain(o)) return false;
        return true;
    }

    private static bool Reads(Node n, int x)
    {
        if (n.Kind == NodeKind.LocalGet && n.Index == x) return true;
        foreach (var o in n.Ops) if (Reads(o, x)) return true;
        return false;
    }

    private static void Locals(Node n, HashSet<int> into)
    {
        if (n.Kind == NodeKind.LocalGet) into.Add(n.Index);
        foreach (var o in n.Ops) Locals(o, into);
    }

    private static Node Substitute(Node n, int x, Node v)
    {
        if (n.Kind == NodeKind.LocalGet && n.Index == x) return v;
        for (int k = 0; k < n.Ops.Length; k++) n.Ops[k] = Substitute(n.Ops[k], x, v);
        return n;
    }

    private static int Size(Node n) => 1 + n.Ops.Sum(Size);

    private static Node Clone(Node n) => new()
    {
        Kind = n.Kind,
        Op = n.Op,
        Type = n.Type,
        Bits = n.Bits,
        Index = n.Index,
        Index2 = n.Index2,
        Raw = n.Raw,
        Ops = [.. n.Ops.Select(Clone)],
    };
}

namespace Wasm2Cs.Opt;

/// <summary>
/// Dead stores by liveness: a write to a local that no path reads before the next write (or the end
/// of the function) is taken out, with its value when that has no effect (wasm2go's DCE: a load
/// counts as having none). <see cref="Cleanup.DeadStores"/> only sees locals that are never read;
/// this sees the overwritten ones too: a load a dispatch loop repeats on every pass whose value the
/// next block replaces, a state local set before a direct jump that never reads it.
/// </summary>
internal static class Liveness
{
    public static bool Run(FuncIr f)
    {
        var a = new Analysis(f.Locals.Count);
        // The sets at the starts of loops, to a fixpoint; then one more walk that knows them all.
        a.Stmts(f.Body.Body!, a.Empty());
        a.Final = true;
        a.Stmts(f.Body.Body!, a.Empty());
        if (a.Dead.Count == 0) return false;
        Rewrite(f.Body, a.Dead);
        return true;
    }

    /// <summary>Whether evaluating a value has no effect but its result: no write, call or trap, except a load's.</summary>
    public static bool Removable(Node n)
    {
        switch (n.Kind)
        {
            case NodeKind.Const or NodeKind.LocalGet or NodeKind.GlobalGet or NodeKind.MemorySize or NodeKind.Load:
                break;
            case NodeKind.Numeric:
                if (Fold.MayTrap(n.Op)) return false;
                break;
            case NodeKind.Select:
                break;
            default:
                return false;
        }
        foreach (var o in n.Ops) if (!Removable(o)) return false;
        return true;
    }

    private sealed class Analysis(int locals)
    {
        private readonly int _words = (locals + 63) / 64;
        /// <summary>Live at a branch to a block or an if (its end) or to a loop (its start).</summary>
        private readonly Dictionary<Node, ulong[]> _at = new(ReferenceEqualityComparer.Instance);
        public bool Final;
        public readonly HashSet<Node> Dead = new(ReferenceEqualityComparer.Instance);

        public ulong[] Empty() => new ulong[_words];

        private ulong[] At(Node target) => _at.TryGetValue(target, out var s) ? s : Empty();

        private static ulong[] Union(ulong[] a, ulong[] b)
        {
            var r = (ulong[])a.Clone();
            for (int i = 0; i < r.Length; i++) r[i] |= b[i];
            return r;
        }

        private static bool Has(ulong[] s, int i) => (s[i >> 6] & (1UL << (i & 63))) != 0;

        private static ulong[] With(ulong[] s, int i, bool on)
        {
            var r = (ulong[])s.Clone();
            if (on) r[i >> 6] |= 1UL << (i & 63);
            else r[i >> 6] &= ~(1UL << (i & 63));
            return r;
        }

        /// <summary>What is live before a list of statements, given what is live after it.</summary>
        public ulong[] Stmts(List<Node> list, ulong[] after)
        {
            var live = after;
            for (int i = list.Count - 1; i >= 0; i--) live = Node(list[i], live);
            return live;
        }

        /// <summary>What is live before a node (its operands, then itself), given what is live after it.</summary>
        private ulong[] Node(Node n, ulong[] after)
        {
            ulong[] live;
            switch (n.Kind)
            {
                case NodeKind.LocalGet:
                    return With(after, n.Index, true);
                case NodeKind.LocalSet:
                    if (Final && !Has(after, n.Index)) Dead.Add(n);
                    live = With(after, n.Index, false);
                    break;
                case NodeKind.LocalTee:
                    live = With(after, n.Index, false);
                    break;
                case NodeKind.Br:
                    live = At(n.Target!);
                    break;
                case NodeKind.BrIf:
                    live = Union(after, At(n.Target!));
                    break;
                case NodeKind.BrTable:
                    live = At(n.Target!);
                    foreach (var t in n.Targets!) live = Union(live, At(t));
                    break;
                case NodeKind.Return or NodeKind.Unreachable:
                    live = Empty();
                    break;
                case NodeKind.Block:
                    _at[n] = after;
                    return Stmts(n.Body!, after);
                case NodeKind.If:
                    {
                        _at[n] = after;
                        var then = Stmts(n.Body!, after);
                        live = n.Else is { } e ? Union(then, Stmts(e, after)) : Union(then, after);
                        break;
                    }
                case NodeKind.Loop:
                    {
                        // A branch to the loop goes back to its start: iterate until that set stays
                        // (the last walk takes the set the first one settled on).
                        var start = At(n);
                        if (Final) return Stmts(n.Body!, after);
                        while (true)
                        {
                            _at[n] = start;
                            var next = Stmts(n.Body!, after);
                            if (next.AsSpan().SequenceEqual(start)) return next;
                            start = Union(start, next);
                        }
                    }
                default:
                    live = after;
                    break;
            }
            for (int i = n.Ops.Length - 1; i >= 0; i--) live = Node(n.Ops[i], live);
            return live;
        }
    }

    private static void Rewrite(Node n, HashSet<Node> dead)
    {
        foreach (var o in n.Ops) Rewrite(o, dead);
        if (n.Body != null) Stmts(n.Body, dead);
        if (n.Else != null) Stmts(n.Else, dead);
    }

    private static void Stmts(List<Node> list, HashSet<Node> dead)
    {
        for (int i = 0; i < list.Count; i++)
        {
            var s = list[i];
            Rewrite(s, dead);
            if (s.Kind == NodeKind.LocalSet && dead.Contains(s))
            {
                if (Removable(s.Ops[0])) list.RemoveAt(i--);
                else list[i] = Opt.Node.DropOf(s.Ops[0]);
            }
        }
    }
}

using Wasm2Cs.Wasm;

namespace Wasm2Cs.Opt;

/// <summary>
/// Constant and copy propagation over the tree, with constant folding, simplification and branch
/// folding (an if, br_if or br_table on a constant). Facts about locals (local = constant, local =
/// another local) flow forward through the structured control flow: a block's end meets what falls
/// into it with what every branch to it carries, an if's end meets its arms, and a loop starts
/// without the facts about the locals it writes. Code after an unconditional branch is removed.
/// </summary>
internal sealed class Propagate
{
    /// <summary>The facts where the walk is, or null where the code cannot be reached.</summary>
    private Dictionary<int, Node>? _s = [];
    /// <summary>The facts the branches seen so far carry to each block or if.</summary>
    private readonly Dictionary<Node, Dictionary<int, Node>> _in = new(ReferenceEqualityComparer.Instance);
    private bool _changed;

    public static bool Run(FuncIr f)
    {
        var p = new Propagate();
        p.Stmts(f.Body.Body!);
        return p._changed;
    }

    private void Stmts(List<Node> list)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (_s == null)
            {
                list.RemoveRange(i, list.Count - i);
                _changed = true;
                return;
            }
            var n = Expr(list[i]);
            if (n.Kind == NodeKind.Nop || (n.Kind == NodeKind.Drop && Fold.IsPure(n.Ops[0])))
            {
                list.RemoveAt(i--);
                _changed = true;
                continue;
            }
            list[i] = n;
        }
    }

    private static readonly Node s_nop = new() { Kind = NodeKind.Nop, Op = 0x01 };

    private Node Expr(Node n)
    {
        switch (n.Kind)
        {
            case NodeKind.LocalGet:
                if (_s != null && _s.TryGetValue(n.Index, out var v))
                {
                    _changed = true;
                    return Copy(v);
                }
                return n;
            case NodeKind.Block:
                Stmts(n.Body!);
                Join(n);
                return n;
            case NodeKind.Loop:
                if (_s != null) ForgetWritten(n);
                Stmts(n.Body!);
                return n;
            case NodeKind.If:
                return If(n);
        }
        for (int i = 0; i < n.Ops.Length; i++) n.Ops[i] = Expr(n.Ops[i]);
        switch (n.Kind)
        {
            case NodeKind.LocalSet:
                if (n.Ops[0] is { Kind: NodeKind.LocalGet } g && g.Index == n.Index)
                {
                    _changed = true;
                    return s_nop;
                }
                Write(n.Index, n.Ops[0]);
                return n;
            case NodeKind.LocalTee:
                Write(n.Index, n.Ops[0]);
                return n;
            case NodeKind.Numeric:
                if ((Fold.Constant(n) ?? Fold.Simplify(n)) is { } m)
                {
                    _changed = true;
                    return m;
                }
                return n;
            case NodeKind.Select:
                if (n.Ops[2].Kind == NodeKind.Const && Fold.IsPure(n.Ops[0]) && Fold.IsPure(n.Ops[1]))
                {
                    _changed = true;
                    return (uint)n.Ops[2].Bits != 0 ? n.Ops[0] : n.Ops[1];
                }
                return n;
            case NodeKind.Br:
                Record(n.Target!);
                _s = null;
                return n;
            case NodeKind.BrIf:
                {
                    var c = n.Ops[^1];
                    if (c.Kind == NodeKind.Const)
                    {
                        if ((uint)c.Bits == 0)
                        {
                            _changed = true;
                            return n.Ops.Length == 2 ? n.Ops[0] : s_nop;
                        }
                        if (n.Type == null)
                        {
                            _changed = true;
                            n.Kind = NodeKind.Br;
                            n.Op = 0x0C;
                            n.Ops = n.Ops[..^1];
                            Record(n.Target!);
                            _s = null;
                            return n;
                        }
                    }
                    Record(n.Target!);
                    return n;
                }
            case NodeKind.BrTable:
                {
                    var c = n.Ops[^1];
                    if (c.Kind == NodeKind.Const)
                    {
                        uint k = (uint)c.Bits;
                        n.Target = k < n.Targets!.Length ? n.Targets[k] : n.Target;
                        n.Targets = null;
                        n.Kind = NodeKind.Br;
                        n.Op = 0x0C;
                        n.Ops = n.Ops[..^1];
                        _changed = true;
                        Record(n.Target!);
                    }
                    else
                    {
                        foreach (var t in n.Targets!) Record(t);
                        Record(n.Target!);
                    }
                    _s = null;
                    return n;
                }
            case NodeKind.Return or NodeKind.Unreachable:
                _s = null;
                return n;
        }
        return n;
    }

    private Node If(Node n)
    {
        n.Ops[0] = Expr(n.Ops[0]);
        var c = n.Ops[0];
        if (c.Kind == NodeKind.Const)
        {
            _changed = true;
            n.Kind = NodeKind.Block;
            n.Op = 0x02;
            n.Body = (uint)c.Bits != 0 ? n.Body : n.Else ?? [];
            n.Else = null;
            n.Ops = [];
            Stmts(n.Body!);
            Join(n);
            return n;
        }
        var entry = _s;
        _s = entry == null ? null : new(entry);
        Stmts(n.Body!);
        var then = _s;
        _s = entry;
        if (n.Else != null) Stmts(n.Else);
        _s = Meet(then, _s);
        Join(n);
        return n;
    }

    /// <summary>At the end of a block or if: meets what falls in with what the branches to it carry.</summary>
    private void Join(Node n)
    {
        if (_in.Remove(n, out var b)) _s = Meet(_s, b);
    }

    private void Record(Node target)
    {
        if (_s == null || target.Kind == NodeKind.Loop) return;
        _in[target] = _in.TryGetValue(target, out var cur) ? Meet(cur, _s)! : new(_s);
    }

    /// <summary>The facts both hold (either one when the other's code cannot be reached).</summary>
    private static Dictionary<int, Node>? Meet(Dictionary<int, Node>? a, Dictionary<int, Node>? b)
    {
        if (a == null) return b == null ? null : new(b);
        if (b == null) return a;
        var r = new Dictionary<int, Node>();
        foreach (var (k, v) in a)
            if (b.TryGetValue(k, out var w) && Same(v, w)) r[k] = v;
        return r;
    }

    private static bool Same(Node a, Node b) =>
        a.Kind == b.Kind && (a.Kind == NodeKind.Const ? a.Op == b.Op && a.Bits == b.Bits : a.Index == b.Index);

    private static Node Copy(Node v) => v.Kind == NodeKind.Const
        ? new Node { Kind = NodeKind.Const, Op = v.Op, Type = v.Type, Bits = v.Bits }
        : Node.Get(v.Index, v.Type!.Value);

    private void Write(int x, Node v)
    {
        if (_s == null) return;
        Kill(x);
        if (v.Kind == NodeKind.Const || (v.Kind == NodeKind.LocalGet && v.Index != x)) _s[x] = Copy(v);
    }

    private void Kill(int x)
    {
        _s!.Remove(x);
        List<int>? stale = null;
        foreach (var (k, v) in _s)
            if (v.Kind == NodeKind.LocalGet && v.Index == x) (stale ??= []).Add(k);
        if (stale != null) foreach (int k in stale) _s.Remove(k);
    }

    private void ForgetWritten(Node loop)
    {
        var w = new HashSet<int>();
        Written(loop, w);
        foreach (int x in w) Kill(x);
    }

    internal static void Written(Node n, HashSet<int> w)
    {
        if (n.Kind is NodeKind.LocalSet or NodeKind.LocalTee) w.Add(n.Index);
        foreach (var o in n.Ops) Written(o, w);
        if (n.Body != null) foreach (var s in n.Body) Written(s, w);
        if (n.Else != null) foreach (var s in n.Else) Written(s, w);
    }
}

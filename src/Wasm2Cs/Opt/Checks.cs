namespace Wasm2Cs.Opt;

/// <summary>
/// With explicit bounds checks: loads and stores an earlier access of the same base local already
/// covers, across the structured control flow (the emitter only sees straight-line code). A fact
/// "local x + K bytes are in bounds" comes from an access whose address is x itself (offset o,
/// width w: K = o + w); it holds until x is written (memory never shrinks), meets as the smaller K
/// where paths join, and a loop starts without the facts of the locals it writes. A covered access
/// is x, x + c or a 64-bit x + c wrapped back to 32 bits (c ≥ 0) whose c + o + w is at most K: since
/// x + K fits the memory, x + c cannot wrap. Covered accesses get <see cref="CheckedFlag"/> in their
/// alignment, which the emitter takes as "no check" and clears.
/// </summary>
internal sealed class Checks
{
    /// <summary>A bit of the memarg's alignment field that no valid module sets (0x40 names a memory).</summary>
    public const int CheckedFlag = 0x20;

    private Dictionary<int, ulong>? _s = [];
    private readonly Dictionary<Node, Dictionary<int, ulong>> _in = new(ReferenceEqualityComparer.Instance);

    public static void Run(FuncIr f)
    {
        var c = new Checks();
        c.Stmts(f.Body.Body!);
    }

    private void Stmts(List<Node> list)
    {
        foreach (var n in list) Node(n);
    }

    private void Node(Node n)
    {
        switch (n.Kind)
        {
            case NodeKind.Block:
                Stmts(n.Body!);
                Join(n);
                return;
            case NodeKind.Loop:
                if (_s != null)
                {
                    var w = new HashSet<int>();
                    Propagate.Written(n, w);
                    foreach (int x in w) _s.Remove(x);
                }
                Stmts(n.Body!);
                return;
            case NodeKind.If:
                {
                    Node(n.Ops[0]);
                    var entry = _s;
                    _s = entry == null ? null : new(entry);
                    Stmts(n.Body!);
                    var then = _s;
                    _s = entry;
                    if (n.Else != null) Stmts(n.Else);
                    _s = Meet(then, _s);
                    Join(n);
                    return;
                }
        }
        foreach (var o in n.Ops) Node(o);
        switch (n.Kind)
        {
            case NodeKind.Load or NodeKind.Store when n.Index == 0 && (n.Op <= 0x3E):
                Access(n);
                break;
            case NodeKind.LocalSet or NodeKind.LocalTee:
                _s?.Remove(n.Index);
                break;
            case NodeKind.Br:
                Record(n.Target!);
                _s = null;
                break;
            case NodeKind.BrIf:
                Record(n.Target!);
                break;
            case NodeKind.BrTable:
                foreach (var t in n.Targets!) Record(t);
                Record(n.Target!);
                _s = null;
                break;
            case NodeKind.Return or NodeKind.Unreachable:
                _s = null;
                break;
        }
    }

    private void Access(Node n)
    {
        if (_s == null) return;
        ulong end = n.Bits + (ulong)Width(n.Op);
        if (end < n.Bits) return;
        var a = n.Ops[0];
        if (Base(a) is not ({ } x, { } c)) return;
        // A store whose value writes the base: the access is at the address taken before.
        if (n.Kind == NodeKind.Store)
        {
            var w = new HashSet<int>();
            Propagate.Written(n.Ops[1], w);
            if (w.Contains(x)) return;
        }
        if (_s.TryGetValue(x, out ulong k) && c + end >= c && c + end <= k)
        {
            n.Index2 |= CheckedFlag;
            return;
        }
        // This access checks x itself: x + o + w is in bounds after it.
        if (c == 0) _s[x] = Math.Max(k, end);
    }

    /// <summary>The local and the non-negative constant an address adds to it, if it is one.</summary>
    private static (int?, ulong?) Base(Node a)
    {
        if (a.Kind == NodeKind.LocalGet) return (a.Index, 0);
        // i32.add (local.get x) (i32.const c)
        if (a is { Kind: NodeKind.Numeric, Op: 0x6A } && Const32(a.Ops[1]) is { } c1 && a.Ops[0].Kind == NodeKind.LocalGet)
            return (a.Ops[0].Index, c1);
        // i32.wrap_i64 (i64.add (i64.extend_i32_u (local.get x)) (i64.const c))
        if (a is { Kind: NodeKind.Numeric, Op: 0xA7 } && a.Ops[0] is { Kind: NodeKind.Numeric, Op: 0x7C } add &&
            add.Ops[0] is { Kind: NodeKind.Numeric, Op: 0xAD } ext && ext.Ops[0].Kind == NodeKind.LocalGet &&
            add.Ops[1] is { Kind: NodeKind.Const, Op: 0x42 } k && (long)k.Bits is >= 0 and <= int.MaxValue)
            return (ext.Ops[0].Index, k.Bits);
        return (null, null);
    }

    private static int Width(int op) => op switch
    {
        0x28 or 0x2A or 0x34 or 0x35 or 0x36 or 0x38 or 0x3E => 4,
        0x29 or 0x2B or 0x37 or 0x39 => 8,
        0x2C or 0x2D or 0x30 or 0x31 or 0x3A or 0x3C => 1,
        _ => 2, // 0x2E 0x2F 0x32 0x33 0x3B 0x3D
    };

    private static ulong? Const32(Node n) => n is { Kind: NodeKind.Const, Op: 0x41 } && (int)(uint)n.Bits >= 0 ? (uint)n.Bits : null;

    private static Dictionary<int, ulong>? Meet(Dictionary<int, ulong>? a, Dictionary<int, ulong>? b)
    {
        if (a == null) return b == null ? null : new(b);
        if (b == null) return a;
        var r = new Dictionary<int, ulong>();
        foreach (var (x, k) in a)
            if (b.TryGetValue(x, out ulong l)) r[x] = Math.Min(k, l);
        return r;
    }

    private void Join(Node n)
    {
        if (_in.Remove(n, out var b)) _s = Meet(_s, b);
    }

    private void Record(Node target)
    {
        if (_s == null || target.Kind == NodeKind.Loop) return;
        _in[target] = _in.TryGetValue(target, out var cur) ? Meet(cur, _s)! : new(_s);
    }
}

using Wasm2Cs.Wasm;

namespace Wasm2Cs.Opt;

/// <summary>
/// Idioms wasm has no instruction for, which LLVM spells out byte by byte:
/// <list type="bullet">
/// <item>An integer put together from the bytes of consecutive addresses, little-endian
/// (<c>b[0] | b[1] &lt;&lt; 8 | b[2] &lt;&lt; 16 | b[3] &lt;&lt; 24</c>), is one load of that width.</item>
/// <item>A byte swap (<c>rotr(x &amp; 0x00FF00FF, 8) | (rotl(x, 8) &amp; 0x00FF00FF)</c>) is
/// <see cref="ByteSwap32"/>, which the emitter writes as <c>BinaryPrimitives.ReverseEndianness</c>
/// (a <c>bswap</c>, or with a load a <c>movbe</c>).</item>
/// </list>
/// Runs after the passes that need to know every opcode: the byte swap is not a wasm instruction.
/// </summary>
internal static class Idioms
{
    /// <summary>A unary i32 byte swap: not a wasm instruction (0xC5 is unassigned).</summary>
    public const byte ByteSwap32 = 0xC5;

    public static void Run(FuncIr f, Module m)
    {
        // Loads are merged in memory 0 when it is 32-bit (addresses are i32).
        bool merge = m.TotalMemoryCount > 0 && !m.MemoryOf(0).Is64;
        Walk(f.Body, merge);
    }

    private static void Walk(Node n, bool merge)
    {
        for (int i = 0; i < n.Ops.Length; i++) n.Ops[i] = Visit(n.Ops[i], merge);
        if (n.Body != null) Stmts(n.Body, merge);
        if (n.Else != null) Stmts(n.Else, merge);
    }

    private static void Stmts(List<Node> list, bool merge)
    {
        for (int i = 0; i < list.Count; i++) list[i] = Visit(list[i], merge);
    }

    private static Node Visit(Node n, bool merge)
    {
        // Loads merge from the top of an or tree (its inner ors cover only some of the bytes);
        // a merged tree is left as it is.
        if (merge && n.Kind == NodeKind.Numeric && n.Op is 0x72 or 0x84 && Merge(n) is { } load) return load;
        Walk(n, merge);
        if (n.Kind == NodeKind.Numeric && n.Op == 0x72 && Swap32(n) is { } x)
            return new Node { Kind = NodeKind.Numeric, Op = ByteSwap32, Type = ValType.I32, Ops = [x] };
        return n;
    }

    // ---- Byte swap ----

    private const ulong Mask = 0x00FF00FF;

    /// <summary>The operand of an i32 byte swap written as rotates and masks, or null.</summary>
    private static Node? Swap32(Node or)
    {
        foreach (bool swapped in new[] { false, true })
        {
            var (a, b) = swapped ? (or.Ops[1], or.Ops[0]) : (or.Ops[0], or.Ops[1]);
            // a: rotr(x & M, 8) (or rotl by 24); b: rotl(x, 8) & M (or rotr by 24), either order.
            if (Rot(a, right: 8) is not { } am || Masked(am) is not { } x) continue;
            if (Masked(b) is not { } bm || Rot(bm, right: 24) is not { } y) continue;
            // The same local read twice, or set by a tee in the operand evaluated first and read in the other.
            var (first, second) = swapped ? (y, x) : (x, y);
            if (Same(first, second)) return first;
            if (first.Kind == NodeKind.LocalTee && second.Kind == NodeKind.LocalGet && first.Index == second.Index) return first;
        }
        return null;
    }

    /// <summary>The operand of a rotation right by <paramref name="right"/> bits (or left by 32 minus it).</summary>
    private static Node? Rot(Node n, int right)
    {
        if (n.Kind != NodeKind.Numeric || n.Ops.Length != 2 || n.Ops[1] is not { Kind: NodeKind.Const } c) return null;
        int k = (int)(c.Bits & 31);
        if (n.Op == 0x78 && k == right) return n.Ops[0];
        if (n.Op == 0x77 && k == 32 - right) return n.Ops[0];
        return null;
    }

    /// <summary>x of x &amp; 0x00FF00FF (either order), or null.</summary>
    private static Node? Masked(Node n)
    {
        if (n.Kind != NodeKind.Numeric || n.Op != 0x71) return null;
        if (n.Ops[1] is { Kind: NodeKind.Const } c1 && (uint)c1.Bits == Mask) return n.Ops[0];
        if (n.Ops[0] is { Kind: NodeKind.Const } c0 && (uint)c0.Bits == Mask) return n.Ops[1];
        return null;
    }

    /// <summary>Two reads of the same local (the only operand duplicated safely).</summary>
    private static bool Same(Node a, Node b) =>
        a.Kind == NodeKind.LocalGet && b.Kind == NodeKind.LocalGet && a.Index == b.Index;

    // ---- Loads ----

    /// <summary>A load of <paramref name="Width"/> bytes, zero-extended, shifted left by <paramref name="Shift"/> bits.</summary>
    private readonly record struct Part(Node Load, int Width, int Shift);

    /// <summary>One load for an or of loads that together read consecutive bytes, little-endian; or null.</summary>
    private static Node? Merge(Node or)
    {
        bool i64 = or.Op == 0x84;
        var parts = new List<Part>();
        if (!Parts(or, i64, parts) || parts.Count < 2) return null;
        // Each part reads base + c + offset: the base a local (set by a tee in the part evaluated
        // first, read in the others), c an i32.add's constant, offset the memarg's.
        int local = -1;
        long lowest = long.MaxValue;
        bool adds = false, offsets = false;
        int total = 0;
        for (int i = 0; i < parts.Count; i++)
        {
            var p = parts[i];
            if (p.Load.Index != 0 || p.Shift % 8 != 0) return null;
            var (b, c) = Address(p.Load);
            if (b == null || (b.Kind == NodeKind.LocalTee && i != 0)) return null;
            if (local < 0) local = b.Index;
            else if (b.Index != local) return null;
            adds |= c != 0;
            offsets |= p.Load.Bits != 0;
            long at = c + (long)p.Load.Bits - p.Shift / 8;
            if (lowest == long.MaxValue) lowest = at;
            else if (at != lowest) return null;
            total += p.Width;
        }
        // i32.adds wrap and memarg offsets do not: the parts must all add one way.
        if ((adds && offsets) || total is not (2 or 4 or 8) || total * 8 > (i64 ? 64 : 32)) return null;
        var covered = new bool[total];
        foreach (var p in parts)
            for (int b = 0; b < p.Width; b++)
            {
                int at = p.Shift / 8 + b;
                if (at >= total || covered[at]) return null;
                covered[at] = true;
            }
        int op = (i64, total) switch
        {
            (false, 2) => 0x2F, // i32.load16_u
            (false, 4) => 0x28, // i32.load
            (true, 2) => 0x33,  // i64.load16_u
            (true, 4) => 0x35,  // i64.load32_u
            _ => 0x29,          // i64.load
        };
        var type = i64 ? ValType.I64 : ValType.I32;
        var first = parts[0].Load;
        var firstBase = first.Ops[0].Kind == NodeKind.Numeric ? first.Ops[0].Ops[0] : first.Ops[0];
        if (!adds)
        {
            // base + offset, no wrap: the same bytes as one load at the lowest offset. The first
            // part's address keeps its tee.
            return Load(op, type, first.Ops[0], (ulong)lowest);
        }
        // base + c wraps at 4 GiB, which one load does not: it reads the bytes from base + lowest
        // only when they do not wrap (always, unless the memory is all of 4 GiB), else the parts do.
        var get = Node.Get(local, ValType.I32);
        if (firstBase.Kind == NodeKind.LocalTee)
        {
            if (first.Ops[0].Kind == NodeKind.Numeric) first.Ops[0].Ops[0] = get;
            else first.Ops[0] = get;
        }
        return new Node
        {
            Kind = NodeKind.If,
            Op = 0x04,
            Type = type,
            BlockType = type,
            Ops = [new Node { Kind = NodeKind.Numeric, Op = 0x4D, Type = ValType.I32, Ops = [Plus(firstBase.Kind == NodeKind.LocalTee ? firstBase : Node.Get(local, ValType.I32), lowest), Node.I32(-total)] }],
            Body = [Load(op, type, Plus(Node.Get(local, ValType.I32), lowest), 0)],
            Else = [or],
        };
    }

    private static Node Plus(Node a, long k) =>
        k == 0 ? a : new Node { Kind = NodeKind.Numeric, Op = 0x6A, Type = ValType.I32, Ops = [a, Node.I32((int)k)] };

    private static Node Load(int op, ValType type, Node address, ulong offset) => new()
    {
        Kind = NodeKind.Load,
        Op = op,
        Type = type,
        Ops = [address],
        Bits = offset,
        Index = 0,
        Index2 = 0, // alignment 1: the bytes need not be aligned
    };

    /// <summary>The parts of an or tree (ors of the same type all the way down), or false if a leaf is not one.</summary>
    private static bool Parts(Node n, bool i64, List<Part> parts)
    {
        if (n.Kind == NodeKind.Numeric && n.Op == (i64 ? 0x84 : 0x72))
            return Parts(n.Ops[0], i64, parts) && Parts(n.Ops[1], i64, parts);
        int shift = 0;
        if (n.Kind == NodeKind.Numeric && n.Op == (i64 ? 0x86 : 0x74) && n.Ops[1] is { Kind: NodeKind.Const } c)
        {
            shift = (int)(c.Bits & (i64 ? 63UL : 31UL));
            n = n.Ops[0];
        }
        // i64: an i32 load zero-extended.
        if (i64 && n.Kind == NodeKind.Numeric && n.Op == 0xAD) n = n.Ops[0];
        if (n.Kind != NodeKind.Load) return false;
        int width = n.Op switch
        {
            0x2D or 0x31 => 1, // i32/i64.load8_u
            0x2F or 0x33 => 2, // i32/i64.load16_u
            0x28 or 0x35 => 4, // i32.load, i64.load32_u
            _ => 0,
        };
        if (width == 0) return false;
        parts.Add(new Part(n, width, shift));
        return true;
    }

    /// <summary>The local an address reads (or sets, with a tee) and the constant an i32.add adds to it, or (null, 0).</summary>
    private static (Node? Base, long Offset) Address(Node load)
    {
        var a = load.Ops[0];
        if (a.Kind is NodeKind.LocalGet or NodeKind.LocalTee) return (a, 0);
        if (a.Kind == NodeKind.Numeric && a.Op == 0x6A && a.Ops[0].Kind is NodeKind.LocalGet or NodeKind.LocalTee && a.Ops[1] is { Kind: NodeKind.Const } c)
            return (a.Ops[0], (int)c.Bits);
        return (null, 0);
    }
}

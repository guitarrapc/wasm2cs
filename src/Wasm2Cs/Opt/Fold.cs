using System.Numerics;
using Wasm2Cs.Wasm;

namespace Wasm2Cs.Opt;

/// <summary>Constant folding and algebraic simplification of integer instructions, with wasm's semantics.</summary>
internal static class Fold
{
    /// <summary>Whether evaluating a tree has no effect beyond its value: no write, call, trap or branch.</summary>
    public static bool IsPure(Node n)
    {
        switch (n.Kind)
        {
            case NodeKind.Const or NodeKind.LocalGet or NodeKind.GlobalGet or NodeKind.MemorySize:
                return true;
            case NodeKind.Numeric:
                if (MayTrap(n.Op)) return false;
                break;
            case NodeKind.Select:
                break;
            default:
                return false;
        }
        foreach (var o in n.Ops) if (!IsPure(o)) return false;
        return true;
    }

    /// <summary>Division, remainder and the trapping float-to-integer truncations.</summary>
    public static bool MayTrap(int op) => op is (>= 0x6D and <= 0x70) or (>= 0x7F and <= 0x82) or (>= 0xA8 and <= 0xAB) or (>= 0xAE and <= 0xB1);

    /// <summary>The constant a numeric instruction on constant operands gives, or null.</summary>
    public static Node? Constant(Node n)
    {
        if (n.Kind != NodeKind.Numeric || n.Op > 0xFF) return null;
        foreach (var o in n.Ops) if (o.Kind != NodeKind.Const) return null;
        int op = n.Op;
        if (n.Ops.Length == 1)
        {
            ulong a = n.Ops[0].Bits;
            uint a32 = (uint)a;
            return op switch
            {
                0x45 => B(a32 == 0),
                0x50 => B(a == 0),
                0x67 => Node.I32(BitOperations.LeadingZeroCount(a32)),
                0x68 => Node.I32(a32 == 0 ? 32 : BitOperations.TrailingZeroCount(a32)),
                0x69 => Node.I32(BitOperations.PopCount(a32)),
                0x79 => Node.I64(BitOperations.LeadingZeroCount(a)),
                0x7A => Node.I64(a == 0 ? 64 : BitOperations.TrailingZeroCount(a)),
                0x7B => Node.I64(BitOperations.PopCount(a)),
                0xA7 => Node.I32((int)a32),
                0xAC => Node.I64((int)a32),
                0xAD => Node.I64(a32),
                0xC0 => Node.I32((sbyte)a32),
                0xC1 => Node.I32((short)a32),
                0xC2 => Node.I64((sbyte)a),
                0xC3 => Node.I64((short)a),
                0xC4 => Node.I64((int)a),
                _ => null,
            };
        }
        ulong x = n.Ops[0].Bits, y = n.Ops[1].Bits;
        uint x32 = (uint)x, y32 = (uint)y;
        int sx = (int)x32, sy = (int)y32;
        long lx = (long)x, ly = (long)y;
        return op switch
        {
            0x46 => B(x32 == y32),
            0x47 => B(x32 != y32),
            0x48 => B(sx < sy),
            0x49 => B(x32 < y32),
            0x4A => B(sx > sy),
            0x4B => B(x32 > y32),
            0x4C => B(sx <= sy),
            0x4D => B(x32 <= y32),
            0x4E => B(sx >= sy),
            0x4F => B(x32 >= y32),
            0x51 => B(x == y),
            0x52 => B(x != y),
            0x53 => B(lx < ly),
            0x54 => B(x < y),
            0x55 => B(lx > ly),
            0x56 => B(x > y),
            0x57 => B(lx <= ly),
            0x58 => B(x <= y),
            0x59 => B(lx >= ly),
            0x5A => B(x >= y),
            0x6A => Node.I32((int)(x32 + y32)),
            0x6B => Node.I32((int)(x32 - y32)),
            0x6C => Node.I32((int)(x32 * y32)),
            0x6D => sy == 0 || (sx == int.MinValue && sy == -1) ? null : Node.I32(sx / sy),
            0x6E => y32 == 0 ? null : Node.I32((int)(x32 / y32)),
            0x6F => sy == 0 ? null : Node.I32(sy == -1 ? 0 : sx % sy),
            0x70 => y32 == 0 ? null : Node.I32((int)(x32 % y32)),
            0x71 => Node.I32((int)(x32 & y32)),
            0x72 => Node.I32((int)(x32 | y32)),
            0x73 => Node.I32((int)(x32 ^ y32)),
            0x74 => Node.I32((int)(x32 << (int)(y32 & 31))),
            0x75 => Node.I32(sx >> (int)(y32 & 31)),
            0x76 => Node.I32((int)(x32 >> (int)(y32 & 31))),
            0x77 => Node.I32((int)BitOperations.RotateLeft(x32, (int)(y32 & 31))),
            0x78 => Node.I32((int)BitOperations.RotateRight(x32, (int)(y32 & 31))),
            0x7C => Node.I64((long)(x + y)),
            0x7D => Node.I64((long)(x - y)),
            0x7E => Node.I64((long)(x * y)),
            0x7F => ly == 0 || (lx == long.MinValue && ly == -1) ? null : Node.I64(lx / ly),
            0x80 => y == 0 ? null : Node.I64((long)(x / y)),
            0x81 => ly == 0 ? null : Node.I64(ly == -1 ? 0 : lx % ly),
            0x82 => y == 0 ? null : Node.I64((long)(x % y)),
            0x83 => Node.I64((long)(x & y)),
            0x84 => Node.I64((long)(x | y)),
            0x85 => Node.I64((long)(x ^ y)),
            0x86 => Node.I64((long)(x << (int)(y & 63))),
            0x87 => Node.I64(lx >> (int)(y & 63)),
            0x88 => Node.I64((long)(x >> (int)(y & 63))),
            0x89 => Node.I64((long)BitOperations.RotateLeft(x, (int)(y & 63))),
            0x8A => Node.I64((long)BitOperations.RotateRight(x, (int)(y & 63))),
            _ => null,
        };
    }

    private static Node B(bool v) => Node.I32(v ? 1 : 0);

    /// <summary>
    /// A simpler tree that gives the same value (x + 0, x * 1, x &amp; -1, eqz of eqz of a comparison and
    /// the like), or null.
    /// </summary>
    public static Node? Simplify(Node n)
    {
        if (n.Kind != NodeKind.Numeric || n.Op > 0xFF) return null;
        int op = n.Op;
        if (n.Ops.Length == 1)
        {
            // eqz(eqz(c)) where c is already 0 or 1.
            if (op == 0x45 && n.Ops[0] is { Kind: NodeKind.Numeric, Op: 0x45 or 0x50 } inner && IsBool(inner.Ops[0])) return inner.Ops[0];
            return null;
        }
        var l = n.Ops[0];
        var r = n.Ops[1];
        // The operands' width (a comparison of i64s leaves an i32).
        bool is64 = l.Type == ValType.I64;
        if (!is64 && l.Type != ValType.I32) return null;
        ulong ones = is64 ? ulong.MaxValue : uint.MaxValue;
        if (r.Kind == NodeKind.Const)
        {
            ulong c = r.Bits & ones;
            ulong shift = c & (is64 ? 63u : 31u);
            switch (op)
            {
                case 0x6A or 0x6B or 0x72 or 0x73 or 0x7C or 0x7D or 0x84 or 0x85 when c == 0: return l;
                case (>= 0x74 and <= 0x78) or (>= 0x86 and <= 0x8A) when shift == 0: return l;
                case 0x6C or 0x7E when c == 1: return l;
                case 0x71 or 0x83 when c == ones: return l;
                // x != 0 as a condition of a comparison: the comparison itself.
                case 0x47 when c == 0 && IsBool(l): return l;
                case 0x46 when c == 0: return new Node { Kind = NodeKind.Numeric, Op = 0x45, Type = ValType.I32, Ops = [l] };
                case 0x51 when c == 0: return new Node { Kind = NodeKind.Numeric, Op = 0x50, Type = ValType.I32, Ops = [l] };
            }
        }
        if (l.Kind == NodeKind.Const)
        {
            ulong c = l.Bits & ones;
            switch (op)
            {
                case 0x6A or 0x72 or 0x73 or 0x7C or 0x84 or 0x85 when c == 0: return r;
                case 0x6C or 0x7E when c == 1: return r;
                case 0x71 or 0x83 when c == ones: return r;
            }
        }
        return null;
    }

    /// <summary>Whether an i32 tree is always 0 or 1 (a comparison or eqz).</summary>
    public static bool IsBool(Node n) =>
        (n.Kind == NodeKind.Numeric && n.Op is >= 0x45 and <= 0x66) || (n.Kind == NodeKind.Const && n.Type == ValType.I32 && n.Bits <= 1);
}

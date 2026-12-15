using Wasm2Cs.Wasm;

namespace Wasm2Cs.Opt;

/// <summary>Operand counts and result types of the instructions the tree models.</summary>
internal static class OpInfo
{
    /// <summary>A numeric instruction (0x45..0xC4): its operand count and result type.</summary>
    public static (int Arity, ValType Type) Numeric(byte op) => op switch
    {
        0x45 or 0x50 => (1, ValType.I32),
        <= 0x66 => (2, ValType.I32),
        <= 0x69 => (1, ValType.I32),
        <= 0x78 => (2, ValType.I32),
        <= 0x7B => (1, ValType.I64),
        <= 0x8A => (2, ValType.I64),
        <= 0x91 => (1, ValType.F32),
        <= 0x98 => (2, ValType.F32),
        <= 0x9F => (1, ValType.F64),
        <= 0xA6 => (2, ValType.F64),
        <= 0xAB => (1, ValType.I32),
        <= 0xB1 => (1, ValType.I64),
        <= 0xB6 => (1, ValType.F32),
        <= 0xBB => (1, ValType.F64),
        0xBC => (1, ValType.I32),
        0xBD => (1, ValType.I64),
        0xBE => (1, ValType.F32),
        0xBF => (1, ValType.F64),
        <= 0xC1 => (1, ValType.I32),
        <= 0xC4 => (1, ValType.I64),
        _ => throw new UnsupportedException($"opcode 0x{op:x2}"),
    };

    /// <summary>The type a load (0x28..0x35) leaves.</summary>
    public static ValType LoadType(byte op) => op switch
    {
        0x28 => ValType.I32,
        0x29 => ValType.I64,
        0x2A => ValType.F32,
        0x2B => ValType.F64,
        <= 0x2F => ValType.I32,
        _ => ValType.I64,
    };

    /// <summary>An atomic instruction (0xFE prefix, not the fence): operands popped and result type.</summary>
    public static (int Pops, ValType? Type) Atomic(uint sub) => sub switch
    {
        0x00 => (2, ValType.I32),
        0x01 or 0x02 => (3, ValType.I32),
        0x10 => (1, ValType.I32),
        0x11 => (1, ValType.I64),
        0x12 or 0x13 => (1, ValType.I32),
        >= 0x14 and <= 0x16 => (1, ValType.I64),
        >= 0x17 and <= 0x1D => (2, null),
        >= 0x1E and <= 0x47 => (2, RmwType(sub - 0x1E)),
        >= 0x48 and <= 0x4E => (3, RmwType(sub - 0x48)),
        _ => throw new UnsupportedException($"opcode 0xfe {sub}"),
    };

    // Each read-modify-write group: i32, i64, i32.8, i32.16, i64.8, i64.16, i64.32.
    private static ValType RmwType(uint k) => (k % 7) is 0 or 2 or 3 ? ValType.I32 : ValType.I64;
}

using Wasm2Cs.Wasm;

namespace Wasm2Cs.Opt;

/// <summary>The kind of an <see cref="Node"/>.</summary>
internal enum NodeKind : byte
{
    Const,
    LocalGet,
    LocalSet,
    LocalTee,
    GlobalGet,
    GlobalSet,
    Load,
    Store,
    /// <summary>A numeric instruction (0x45..0xC4) or a saturating truncation (0xFC 0..7).</summary>
    Numeric,
    Select,
    Drop,
    Call,
    CallIndirect,
    Block,
    Loop,
    If,
    Br,
    BrIf,
    BrTable,
    Return,
    Unreachable,
    Nop,
    MemorySize,
    MemoryGrow,
    /// <summary>
    /// Any other instruction with a fixed number of operands and at most one result (atomics, bulk
    /// memory, table and reference instructions): its opcode and immediates are kept as bytes.
    /// </summary>
    Other,
}

/// <summary>
/// A function body as a tree (as Binaryen keeps one): an instruction's operands are its children, in
/// the order they are evaluated; a block holds statements and, last, the value it ends with. Branches
/// name their target node instead of a depth, so code can move between blocks (inlining).
/// </summary>
internal sealed class Node
{
    public NodeKind Kind;
    /// <summary>The opcode: one byte, or the prefix in the high byte and the sub-opcode below it.</summary>
    public int Op;
    /// <summary>The type of the value it leaves, or null for none.</summary>
    public ValType? Type;
    public Node[] Ops = [];

    /// <summary>Const: the bits of the constant. Load and store: the offset.</summary>
    public ulong Bits;
    /// <summary>Local, global, function, type or memory index.</summary>
    public int Index;
    /// <summary>Call indirect: the table. Load and store: the alignment (log2).</summary>
    public int Index2;

    // Blocks, loops and ifs.
    public List<Node>? Body;
    public List<Node>? Else;
    /// <summary>Block, loop, if: the type of its result (at most one), or null.</summary>
    public ValType? BlockType;

    // Branches.
    public Node? Target;
    public Node[]? Targets;

    /// <summary>Block: the body of a call the inliner put here.</summary>
    public bool Inlined;

    /// <summary>Other: the opcode and immediates as they were encoded.</summary>
    public byte[]? Raw;

    public bool IsControl => Kind is NodeKind.Block or NodeKind.Loop or NodeKind.If;

    /// <summary>The value a branch to this construct carries: a loop's parameters (none), else its result.</summary>
    public ValType? BranchType => Kind == NodeKind.Loop ? null : BlockType;

    public static Node I32(int v) => new() { Kind = NodeKind.Const, Op = 0x41, Type = ValType.I32, Bits = (ulong)(uint)v };
    public static Node I64(long v) => new() { Kind = NodeKind.Const, Op = 0x42, Type = ValType.I64, Bits = (ulong)v };
    public static Node Get(int local, ValType t) => new() { Kind = NodeKind.LocalGet, Op = 0x20, Type = t, Index = local };
    public static Node Set(int local, Node value) => new() { Kind = NodeKind.LocalSet, Op = 0x21, Index = local, Ops = [value] };
    public static Node Tee(int local, Node value, ValType t) => new() { Kind = NodeKind.LocalTee, Op = 0x22, Type = t, Index = local, Ops = [value] };
    public static Node DropOf(Node value) => new() { Kind = NodeKind.Drop, Op = 0x1A, Ops = [value] };

    public int ConstI32 => (int)(uint)Bits;
    public long ConstI64 => (long)Bits;

    public override string ToString() => Kind + (Type is { } t ? ":" + t : "") + "(" + string.Join(", ", Ops.Select(o => o.ToString())) + ")";
}

/// <summary>A function as a tree: its locals (parameters first) and its body.</summary>
internal sealed class FuncIr
{
    public required int Index;
    public required FuncType Type;
    public required List<ValType> Locals;
    /// <summary>The function body: a block whose result is the function's (at most one).</summary>
    public required Node Body;

    public int AddLocal(ValType t)
    {
        Locals.Add(t);
        return Locals.Count - 1;
    }
}

using Wasm2Cs.Wasm;

namespace Wasm2Cs.Opt;

/// <summary>A function the optimizer leaves as it is (an instruction or a type it does not model).</summary>
internal sealed class UnsupportedException(string message) : Exception(message);

/// <summary>
/// Reads a function body into a tree (<see cref="FuncIr"/>). The stack machine allows a value to
/// wait on the stack while statements run; a waiting value that is not a constant, or a local the
/// statement may write, goes into a new local first, so that every operand is evaluated where its
/// instruction is. Code after an unconditional branch is left out.
/// </summary>
internal sealed class TreeBuilder
{
    private readonly Module _m;
    private readonly FuncIr _f;
    private readonly List<Node> _stack = [];
    private readonly List<Frame> _frames = [];

    private sealed class Frame
    {
        public required Node Node;
        public required List<Node> Stmts;
        public int Height;
        public bool Dead;
        /// <summary>Where, in the parent's statements, a value waiting below the construct is spilled.</summary>
        public int SpillAt;
    }

    private TreeBuilder(Module m, FuncIr f)
    {
        _m = m;
        _f = f;
    }

    /// <summary>The tree of function <paramref name="funcIndex"/>; throws <see cref="UnsupportedException"/>.</summary>
    public static FuncIr Build(Module m, int funcIndex, ReadOnlySpan<byte> code, ValType[] locals)
    {
        var type = m.FuncTypeOf(funcIndex);
        if (type.Results.Length > 1) throw new UnsupportedException("several results");
        var root = new Node { Kind = NodeKind.Block, Op = 0x02, BlockType = type.Results.Length == 1 ? type.Results[0] : null, Body = [] };
        var f = new FuncIr { Index = funcIndex, Type = type, Locals = [.. type.Params, .. locals], Body = root };
        var b = new TreeBuilder(m, f);
        b._frames.Add(new Frame { Node = root, Stmts = root.Body });
        var r = new WasmReader(code);
        while (b._frames.Count > 0) b.Instr(ref r);
        if (!r.AtEnd) throw new WasmFormatException("code past the function's end");
        return f;
    }

    private Frame Top => _frames[^1];

    private Node Pop()
    {
        if (_stack.Count <= Top.Height) throw new WasmFormatException($"function {_f.Index}: stack underflow");
        var v = _stack[^1];
        _stack.RemoveAt(_stack.Count - 1);
        return v;
    }

    private Node[] PopN(int n)
    {
        var a = new Node[n];
        for (int i = n - 1; i >= 0; i--) a[i] = Pop();
        return a;
    }

    private void Push(Node n)
    {
        if (n.Type == null) Statement(n);
        else _stack.Add(n);
    }

    /// <summary>Appends a statement, first spilling the values waiting below it that it could disturb.</summary>
    private void Statement(Node s)
    {
        var fr = Top;
        for (int i = fr.Height; i < _stack.Count; i++)
        {
            var e = _stack[i];
            if (e.Kind == NodeKind.Const) continue;
            if (e.Kind == NodeKind.LocalGet && !Writes(s, e.Index)) continue;
            int t = _f.AddLocal(e.Type!.Value);
            fr.Stmts.Add(Node.Set(t, e));
            _stack[i] = Node.Get(t, e.Type.Value);
        }
        fr.Stmts.Add(s);
    }

    /// <summary>Whether a tree writes local <paramref name="x"/>.</summary>
    internal static bool Writes(Node n, int x)
    {
        if ((n.Kind is NodeKind.LocalSet or NodeKind.LocalTee) && n.Index == x) return true;
        foreach (var o in n.Ops) if (Writes(o, x)) return true;
        if (n.Body != null) foreach (var s in n.Body) if (Writes(s, x)) return true;
        if (n.Else != null) foreach (var s in n.Else) if (Writes(s, x)) return true;
        return false;
    }

    private ValType? ReadBlockType(ref WasmReader r)
    {
        byte b = r.PeekByte();
        if (b == 0x40) { r.ReadByte(); return null; }
        if (b is 0x7F or 0x7E or 0x7D or 0x7C or 0x70 or 0x6F) { r.ReadByte(); return (ValType)b; }
        if (b is 0x63 or 0x64) throw new UnsupportedException("typed reference block type");
        if ((b & 0xC0) == 0x40) throw new UnsupportedException($"block type 0x{b:x2}");
        long idx = r.ReadS33();
        if (idx < 0 || idx >= _m.Types.Count) throw new WasmFormatException("unknown type");
        var t = _m.Types[(int)idx];
        if (t.Params.Length == 0 && t.Results.Length == 0) return null;
        if (t.Params.Length == 0 && t.Results.Length == 1) return t.Results[0];
        throw new UnsupportedException("block with parameters or several results");
    }

    private void Begin(Node n)
    {
        // Values waiting below the construct: constants and locals stay, the rest is spilled now; a
        // local the construct writes is spilled at its end (SpillAt).
        var fr = Top;
        for (int i = fr.Height; i < _stack.Count; i++)
        {
            var e = _stack[i];
            if (e.Kind is NodeKind.Const or NodeKind.LocalGet) continue;
            int t = _f.AddLocal(e.Type!.Value);
            fr.Stmts.Add(Node.Set(t, e));
            _stack[i] = Node.Get(t, e.Type.Value);
        }
        n.Body = [];
        _frames.Add(new Frame { Node = n, Stmts = n.Body, Height = _stack.Count, SpillAt = fr.Stmts.Count });
    }

    private void End()
    {
        var fr = Top;
        var n = fr.Node;
        if (!fr.Dead)
        {
            if (n.BlockType != null) fr.Stmts.Add(Pop());
            if (_stack.Count != fr.Height) throw new WasmFormatException($"function {_f.Index}: values left at the end of a block");
        }
        else
        {
            _stack.RemoveRange(fr.Height, _stack.Count - fr.Height);
        }
        _frames.RemoveAt(_frames.Count - 1);
        if (_frames.Count == 0) return;
        var parent = Top;
        // Locals waiting below that the construct writes: read them before it.
        int at = fr.SpillAt;
        for (int i = parent.Height; i < _stack.Count; i++)
        {
            var e = _stack[i];
            if (e.Kind == NodeKind.LocalGet && Writes(n, e.Index))
            {
                int t = _f.AddLocal(e.Type!.Value);
                parent.Stmts.Insert(at++, Node.Set(t, e));
                _stack[i] = Node.Get(t, e.Type.Value);
            }
        }
        n.Type = n.BlockType;
        if (n.Type == null) parent.Stmts.Add(n);
        else _stack.Add(n);
    }

    /// <summary>Ends the reachable code of the current construct after <paramref name="s"/>.</summary>
    private void Transfer(Node s, ref WasmReader r)
    {
        Statement(s);
        _stack.RemoveRange(Top.Height, _stack.Count - Top.Height);
        Top.Dead = true;
        SkipDead(ref r);
    }

    private Node Label(uint depth)
    {
        if (depth >= _frames.Count) throw new WasmFormatException("unknown label");
        return _frames[_frames.Count - 1 - (int)depth].Node;
    }

    private Node[] BranchValues(Node target) => target.BranchType != null ? [Pop()] : [];

    private void Instr(ref WasmReader r)
    {
        int start = r.Position;
        byte op = r.ReadByte();
        switch (op)
        {
            case 0x00: Transfer(new Node { Kind = NodeKind.Unreachable, Op = 0x00 }, ref r); break;
            case 0x01: break;
            case 0x02: { var bt = ReadBlockType(ref r); Begin(new Node { Kind = NodeKind.Block, Op = 0x02, BlockType = bt }); break; }
            case 0x03: { var bt = ReadBlockType(ref r); Begin(new Node { Kind = NodeKind.Loop, Op = 0x03, BlockType = bt }); break; }
            case 0x04:
                {
                    var bt = ReadBlockType(ref r);
                    var c = Pop();
                    var n = new Node { Kind = NodeKind.If, Op = 0x04, BlockType = bt, Ops = [c] };
                    // The condition is evaluated before the arms: spill what waits below it first.
                    Begin(n);
                    break;
                }
            case 0x05:
                {
                    var fr = Top;
                    if (fr.Node.Kind != NodeKind.If || fr.Node.Else != null) throw new WasmFormatException("else without if");
                    if (!fr.Dead)
                    {
                        if (fr.Node.BlockType != null) fr.Stmts.Add(Pop());
                        if (_stack.Count != fr.Height) throw new WasmFormatException("values left at else");
                    }
                    else _stack.RemoveRange(fr.Height, _stack.Count - fr.Height);
                    fr.Node.Else = [];
                    fr.Stmts = fr.Node.Else;
                    fr.Dead = false;
                    break;
                }
            case 0x0B: End(); break;
            case 0x0C:
                {
                    var t = Label(r.ReadU32());
                    Transfer(new Node { Kind = NodeKind.Br, Op = 0x0C, Target = t, Ops = BranchValues(t) }, ref r);
                    break;
                }
            case 0x0D:
                {
                    var t = Label(r.ReadU32());
                    var c = Pop();
                    var vals = BranchValues(t);
                    Push(new Node { Kind = NodeKind.BrIf, Op = 0x0D, Target = t, Ops = [.. vals, c], Type = t.BranchType });
                    break;
                }
            case 0x0E:
                {
                    uint n = r.ReadU32();
                    var ts = new Node[n];
                    for (int i = 0; i < n; i++) ts[i] = Label(r.ReadU32());
                    var d = Label(r.ReadU32());
                    var idx = Pop();
                    var vals = BranchValues(d);
                    Transfer(new Node { Kind = NodeKind.BrTable, Op = 0x0E, Targets = ts, Target = d, Ops = [.. vals, idx] }, ref r);
                    break;
                }
            case 0x0F:
                Transfer(new Node { Kind = NodeKind.Return, Op = 0x0F, Ops = _f.Type.Results.Length == 1 ? [Pop()] : [] }, ref r);
                break;
            case 0x10:
                {
                    int fi = (int)r.ReadU32();
                    var t = _m.FuncTypeOf(fi);
                    if (t.Results.Length > 1) throw new UnsupportedException("call with several results");
                    Push(new Node { Kind = NodeKind.Call, Op = 0x10, Index = fi, Ops = PopN(t.Params.Length), Type = t.Results.Length == 1 ? t.Results[0] : null });
                    break;
                }
            case 0x11:
                {
                    int ti = (int)r.ReadU32();
                    int table = (int)r.ReadU32();
                    var t = _m.Types[ti];
                    if (t.Results.Length > 1) throw new UnsupportedException("call with several results");
                    var callee = Pop();
                    Push(new Node { Kind = NodeKind.CallIndirect, Op = 0x11, Index = ti, Index2 = table, Ops = [.. PopN(t.Params.Length), callee], Type = t.Results.Length == 1 ? t.Results[0] : null });
                    break;
                }
            case 0x1A: Statement(Node.DropOf(Pop())); break;
            case 0x1B:
                {
                    var c = Pop(); var b = Pop(); var a = Pop();
                    Push(new Node { Kind = NodeKind.Select, Op = 0x1B, Ops = [a, b, c], Type = a.Type });
                    break;
                }
            case 0x1C:
                {
                    uint n = r.ReadU32();
                    if (n != 1) throw new WasmFormatException("select with several types");
                    var t = r.ReadValType();
                    var c = Pop(); var b = Pop(); var a = Pop();
                    Push(new Node { Kind = NodeKind.Select, Op = 0x1C, Ops = [a, b, c], Type = t });
                    break;
                }
            case 0x20: { int x = Local(r.ReadU32()); Push(Node.Get(x, _f.Locals[x])); break; }
            case 0x21: { int x = Local(r.ReadU32()); Statement(Node.Set(x, Pop())); break; }
            case 0x22:
                {
                    int x = Local(r.ReadU32());
                    var v = Pop();
                    // A tee writes its local where it is evaluated, and the local may wait below:
                    // that read goes into a new local first, after every value waiting below it
                    // that is evaluated before it.
                    var tee = Node.Tee(x, v, _f.Locals[x]);
                    int last = -1;
                    for (int i = Top.Height; i < _stack.Count; i++)
                        if (_stack[i].Kind == NodeKind.LocalGet && _stack[i].Index == x) last = i;
                    for (int i = Top.Height; i <= last; i++)
                    {
                        var e = _stack[i];
                        if (e.Kind == NodeKind.Const || (e.Kind == NodeKind.LocalGet && e.Index != x)) continue;
                        int t = _f.AddLocal(e.Type!.Value);
                        Top.Stmts.Add(Node.Set(t, e));
                        _stack[i] = Node.Get(t, e.Type.Value);
                    }
                    _stack.Add(tee);
                    break;
                }
            case 0x23: { int g = (int)r.ReadU32(); Push(new Node { Kind = NodeKind.GlobalGet, Op = 0x23, Index = g, Type = _m.GlobalTypeOf(g).Type }); break; }
            case 0x24: { int g = (int)r.ReadU32(); Statement(new Node { Kind = NodeKind.GlobalSet, Op = 0x24, Index = g, Ops = [Pop()] }); break; }
            case 0x25: { int t = (int)r.ReadU32(); Push(Other(start, ref r, 1, _m.TableTypeOf(t).ElemType)); break; }
            case 0x26: { r.ReadU32(); Push(Other(start, ref r, 2, null)); break; }
            case >= 0x28 and <= 0x35: Load(op, ref r); break;
            case >= 0x36 and <= 0x3E: Store(op, ref r); break;
            case 0x3F:
                {
                    int mem = (int)r.ReadU32();
                    Push(new Node { Kind = NodeKind.MemorySize, Op = 0x3F, Index = mem, Type = _m.MemoryOf(mem).Is64 ? ValType.I64 : ValType.I32 });
                    break;
                }
            case 0x40:
                {
                    int mem = (int)r.ReadU32();
                    Push(new Node { Kind = NodeKind.MemoryGrow, Op = 0x40, Index = mem, Ops = [Pop()], Type = _m.MemoryOf(mem).Is64 ? ValType.I64 : ValType.I32 });
                    break;
                }
            case 0x41: Push(Node.I32(r.ReadS32())); break;
            case 0x42: Push(Node.I64(r.ReadS64())); break;
            case 0x43: Push(new Node { Kind = NodeKind.Const, Op = 0x43, Type = ValType.F32, Bits = r.ReadFixedU32() }); break;
            case 0x44: Push(new Node { Kind = NodeKind.Const, Op = 0x44, Type = ValType.F64, Bits = r.ReadFixedU64() }); break;
            case >= 0x45 and <= 0xC4:
                {
                    var (arity, type) = OpInfo.Numeric(op);
                    Push(new Node { Kind = NodeKind.Numeric, Op = op, Ops = PopN(arity), Type = type });
                    break;
                }
            case 0xD0: { var t = r.ReadHeapType(); Push(Other(start, ref r, 0, t)); break; }
            case 0xD1: Push(Other(start, ref r, 1, ValType.I32)); break;
            case 0xD2: { r.ReadU32(); Push(Other(start, ref r, 0, ValType.FuncRef)); break; }
            case 0xFC: Prefixed(start, ref r); break;
            case 0xFE: Atomic(start, ref r); break;
            default: throw new UnsupportedException($"opcode 0x{op:x2}");
        }
    }

    private int Local(uint x)
    {
        if (x >= _f.Locals.Count) throw new WasmFormatException("unknown local");
        return (int)x;
    }

    /// <summary>An instruction kept as its bytes, from <paramref name="start"/> to the reader's position.</summary>
    private Node Other(int start, ref WasmReader r, int pops, ValType? type)
    {
        int end = r.Position;
        r.Position = start;
        var raw = r.ReadBytes(end - start).ToArray();
        return new Node { Kind = NodeKind.Other, Op = raw[0], Raw = raw, Ops = PopN(pops), Type = type };
    }

    private (int Mem, int Align, ulong Offset) MemArg(ref WasmReader r)
    {
        uint align = r.ReadU32();
        int mem = 0;
        if ((align & 0x40) != 0) mem = (int)r.ReadU32();
        ulong offset = r.ReadU64();
        _m.MemoryOf(mem);
        return (mem, (int)(align & ~0x40u), offset);
    }

    private void Load(byte op, ref WasmReader r)
    {
        var (mem, align, offset) = MemArg(ref r);
        var a = Pop();
        Push(new Node { Kind = NodeKind.Load, Op = op, Index = mem, Index2 = align, Bits = offset, Ops = [a], Type = OpInfo.LoadType(op) });
    }

    private void Store(byte op, ref WasmReader r)
    {
        var (mem, align, offset) = MemArg(ref r);
        var v = Pop();
        var a = Pop();
        Statement(new Node { Kind = NodeKind.Store, Op = op, Index = mem, Index2 = align, Bits = offset, Ops = [a, v] });
    }

    private void Prefixed(int start, ref WasmReader r)
    {
        uint sub = r.ReadU32();
        switch (sub)
        {
            case <= 7:
                Push(new Node { Kind = NodeKind.Numeric, Op = 0xFC00 | (int)sub, Ops = [Pop()], Type = sub < 4 ? ValType.I32 : ValType.I64 });
                break;
            case 8: r.ReadU32(); r.ReadU32(); Push(Other(start, ref r, 3, null)); break;
            case 9: r.ReadU32(); Push(Other(start, ref r, 0, null)); break;
            case 10: r.ReadU32(); r.ReadU32(); Push(Other(start, ref r, 3, null)); break;
            case 11: r.ReadU32(); Push(Other(start, ref r, 3, null)); break;
            case 12: r.ReadU32(); r.ReadU32(); Push(Other(start, ref r, 3, null)); break;
            case 13: r.ReadU32(); Push(Other(start, ref r, 0, null)); break;
            case 14: r.ReadU32(); r.ReadU32(); Push(Other(start, ref r, 3, null)); break;
            case 15: { int t = (int)r.ReadU32(); Push(Other(start, ref r, 2, _m.TableTypeOf(t).Limits.Is64 ? ValType.I64 : ValType.I32)); break; }
            case 16: { int t = (int)r.ReadU32(); Push(Other(start, ref r, 0, _m.TableTypeOf(t).Limits.Is64 ? ValType.I64 : ValType.I32)); break; }
            case 17: r.ReadU32(); Push(Other(start, ref r, 3, null)); break;
            default: throw new UnsupportedException($"opcode 0xfc {sub}");
        }
    }

    private void Atomic(int start, ref WasmReader r)
    {
        uint sub = r.ReadU32();
        if (sub == 0x03)
        {
            if (r.ReadByte() != 0) throw new WasmFormatException("atomic.fence");
            Push(Other(start, ref r, 0, null));
            return;
        }
        MemArg(ref r);
        var (pops, type) = OpInfo.Atomic(sub);
        Push(Other(start, ref r, pops, type));
    }

    /// <summary>Skips the unreachable code up to the current construct's else or end (left for the caller).</summary>
    private void SkipDead(ref WasmReader r)
    {
        int depth = 0;
        while (true)
        {
            byte op = r.PeekByte();
            if (depth == 0 && op is 0x0B or 0x05) return;
            r.ReadByte();
            switch (op)
            {
                case 0x02: case 0x03: case 0x04: ReadBlockTypeAny(ref r); depth++; break;
                case 0x0B: depth--; break;
                case 0x05: break;
                case 0x06: case 0x07: case 0x18: case 0x19: case 0x1F:
                    throw new UnsupportedException("exception handling");
                default:
                    Wasm2Cs.CodeGen.FunctionEmitter.SkipImmediates(op, ref r);
                    break;
            }
        }
    }

    private static void ReadBlockTypeAny(ref WasmReader r)
    {
        r.SkipBlockType();
    }
}

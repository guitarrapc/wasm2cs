using Wasm2Cs.Wasm;

namespace Wasm2Cs.Opt;

/// <summary>
/// The functions that return one integer constant whenever they return. A call of one leaves that
/// constant, so a caller's test of the result folds and the code that handled the other values is
/// removed. Go's wasm code is the case this is for: every function returns 1 to unwind the stack
/// (a goroutine switch or a panic) and 0 when it returns normally, and the panic functions
/// (<c>runtime.sigpanic</c>, <c>runtime.panicIndex</c>, ...) only unwind. Without this, the code
/// after each nil and bounds check's panic call joins the hot path again, and the register
/// allocator spills around it.
/// </summary>
internal sealed class Returns
{
    private readonly int _imported;
    /// <summary>Per defined function: the constant (its bits) it returns, or null.</summary>
    private readonly ulong?[] _const;

    /// <param name="keep">Functions a host can replace (table calls, overrides): never assumed.</param>
    public Returns(Module m, IEnumerable<int> keep)
    {
        _imported = m.ImportedFuncCount;
        int n = m.Functions.Count;
        _const = new ulong?[n];
        var skip = new HashSet<int>(keep);
        for (int i = 0; i < n; i++)
        {
            if (skip.Contains(_imported + i)) continue;
            var t = m.FuncTypeOf(_imported + i);
            if (t.Results.Length != 1 || t.Results[0] is not (ValType.I32 or ValType.I64)) continue;
            var f = m.Functions[i];
            _const[i] = Scan(m.Bytes.AsSpan(f.BodyStart, f.BodyEnd - f.BodyStart));
        }
    }

    public int Count => _const.Count(c => c != null);

    /// <summary>The constant a call of function <paramref name="index"/> leaves, or null.</summary>
    public ulong? Of(int index) => index >= _imported ? _const[index - _imported] : null;

    /// <summary>
    /// Looks at every way out of the body: a <c>return</c>, a branch to the function's own label and
    /// falling off its end. Each must take its value from a constant pushed right before it, and all
    /// constants must be the same. Anything else (a value made another way, a tail call, exception
    /// handling) gives null. A way out that is never taken only makes the answer null more often.
    /// </summary>
    private static ulong? Scan(ReadOnlySpan<byte> code)
    {
        var r = new WasmReader(code);
        ulong? value = null;
        // The constant the last instruction pushed, if it was an integer constant.
        ulong? last = null;
        // Whether the last instruction ends straight-line code (nothing falls through it).
        bool stop = false;
        int depth = 0;
        bool Exit(ulong? v, ref ulong? value)
        {
            if (v == null || (value != null && value != v)) return false;
            value = v;
            return true;
        }
        while (!r.AtEnd)
        {
            byte op = r.ReadByte();
            ulong? push = null;
            bool ends = false;
            switch (op)
            {
                case 0x02 or 0x03 or 0x04:
                    {
                        byte b = r.PeekByte();
                        if (b == 0x40 || (b & 0xC0) == 0x40) r.ReadByte();
                        else r.ReadS33();
                        depth++;
                        break;
                    }
                case 0x05:
                    break;
                case 0x0B:
                    if (depth == 0)
                    {
                        // The function's end: what falls off it is a way out too.
                        if (!stop && !Exit(last, ref value)) return null;
                        return value;
                    }
                    depth--;
                    break;
                case 0x0C or 0x0D:
                    {
                        uint l = r.ReadU32();
                        if (l == depth)
                        {
                            // br_if's operand on top is its condition, not the value.
                            if (op == 0x0D || !Exit(last, ref value)) return null;
                        }
                        ends = op == 0x0C;
                        break;
                    }
                case 0x0E:
                    {
                        uint k = r.ReadU32();
                        for (uint j = 0; j <= k; j++)
                            if (r.ReadU32() == depth) return null;
                        ends = true;
                        break;
                    }
                case 0x0F:
                    if (!Exit(last, ref value)) return null;
                    ends = true;
                    break;
                case 0x00:
                    ends = true;
                    break;
                case 0x41:
                    push = (ulong)(uint)r.ReadS32();
                    break;
                case 0x42:
                    push = (ulong)r.ReadS64();
                    break;
                case 0x06 or 0x07 or 0x08 or 0x09 or 0x0A or 0x12 or 0x13 or 0x14 or 0x15 or 0x18 or 0x19 or 0x1F:
                    // Exception handling, tail calls, call_ref: left alone.
                    return null;
                default:
                    Wasm2Cs.CodeGen.FunctionEmitter.SkipImmediates(op, ref r);
                    break;
            }
            last = push;
            stop = ends;
        }
        return null;
    }

    /// <summary>
    /// Replaces the value of each call that leaves a known constant with that constant (the call
    /// stays, as a statement before it); returns whether it changed any.
    /// </summary>
    public bool Run(FuncIr f)
    {
        bool changed = false;
        Visit(f.Body.Body!, ref changed);
        return changed;
    }

    private void Visit(List<Node> list, ref bool changed)
    {
        for (int i = 0; i < list.Count; i++)
        {
            var n = list[i];
            // A call whose value is dropped stays as it is.
            if (n.Kind == NodeKind.Drop && n.Ops[0].Kind == NodeKind.Call)
            {
                Visit(n.Ops[0], ref changed);
                continue;
            }
            // A call the statement evaluates first (local.set x (call), if (i32.eqz (call)), ...)
            // moves out in front of it, and the statement uses the constant (which propagation can
            // follow).
            var parent = n;
            while (parent.Ops.Length > 0 && parent.Ops[0].Kind != NodeKind.Call) parent = parent.Ops[0];
            if (parent.Ops.Length > 0 && Replace(parent.Ops[0]) is { } v)
            {
                var call = parent.Ops[0];
                Visit(call, ref changed);
                parent.Ops[0] = v.Body![1];
                list.Insert(i++, Node.DropOf(call));
                Visit(n, ref changed);
                changed = true;
                continue;
            }
            Visit(n, ref changed);
            if (Replace(n) is { } b) { list[i] = b; changed = true; }
        }
    }

    private void Visit(Node n, ref bool changed)
    {
        for (int i = 0; i < n.Ops.Length; i++)
        {
            Visit(n.Ops[i], ref changed);
            if (Replace(n.Ops[i]) is { } b) { n.Ops[i] = b; changed = true; }
        }
        if (n.Body != null) Visit(n.Body, ref changed);
        if (n.Else != null) Visit(n.Else, ref changed);
    }

    private Node? Replace(Node call)
    {
        if (call.Kind != NodeKind.Call || call.Type == null || Of(call.Index) is not { } c) return null;
        var t = call.Type.Value;
        var k = t == ValType.I32 ? Node.I32((int)(uint)c) : Node.I64((long)c);
        return new Node { Kind = NodeKind.Block, Op = 0x02, Type = t, BlockType = t, Body = [Node.DropOf(call), k] };
    }
}

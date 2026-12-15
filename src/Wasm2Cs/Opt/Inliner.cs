using Wasm2Cs.Wasm;

namespace Wasm2Cs.Opt;

/// <summary>
/// Leaf-function inlining at the wasm level, with wasm2go's policy: a callee with no call in its
/// body (so no recursion and bounded growth) is spliced into its callers as a block: its parameters
/// and locals become new locals of the caller, a return becomes a branch to the block. The C#
/// compiler cannot do this across the generated methods as freely: it inlines small methods only,
/// and never one that takes the module and a pointer-heavy body like these.
/// </summary>
internal sealed class Inliner
{
    /// <summary>The largest callee body inlined, in wasm bytes.</summary>
    public const int MaxBody = 4096;
    /// <summary>The most a callee may add to the module: body size times its call sites.</summary>
    public const int MaxProduct = 131072;
    /// <summary>The most bytes inlined into one caller.</summary>
    public const int CallerBudget = 65536;
    /// <summary>
    /// A caller grows by at most 1/<c>CallerGrowth</c> of its own size (and at least
    /// <see cref="MinCallerBudget"/>): the generated C# of the largest functions is what the C#
    /// compiler spends its memory on, and a kernel's two copies in one assembly took it past 11 GB
    /// with the flat budget alone.
    /// </summary>
    public const int CallerGrowth = 4;
    public const int MinCallerBudget = 2048;
    /// <summary>
    /// Calls outside every loop of the caller run once per call of the caller, so only callees up to
    /// this size (about a call's own cost) are inlined there; calls inside a loop take the budget.
    /// </summary>
    public const int Tiny = 24;

    /// <summary>
    /// An opcode that is not wasm, which the optimizer leaves where it inlined a call and the
    /// emitter turns into the step that call would have counted (with a step budget).
    /// </summary>
    public const byte StepOp = 0xFF;

    private readonly Module _m;
    private readonly bool _steps;
    /// <summary>The caller's locals that inlined bodies use, by type (not shared between threads:
    /// see <see cref="Run"/>).</summary>
    [ThreadStatic] private static Dictionary<ValType, List<int>>? t_pool;
    private static Dictionary<ValType, List<int>> _pool => t_pool ??= [];
    /// <summary>Per defined function: whether it can be inlined (a leaf within the limits).</summary>
    private readonly bool[] _eligible;
    private readonly int[] _size;

    /// <param name="keep">Functions whose calls stay calls: those a host can redirect (table calls).</param>
    public Inliner(Module m, bool steps, IEnumerable<int> keep)
    {
        _m = m;
        _steps = steps;
        int n = m.Functions.Count;
        _eligible = new bool[n];
        _size = new int[n];
        var sites = new int[n];
        var leaf = new bool[n];
        for (int i = 0; i < n; i++)
        {
            var f = m.Functions[i];
            _size[i] = f.BodyEnd - f.BodyStart;
            leaf[i] = Scan(m.Bytes.AsSpan(f.BodyStart, f.BodyEnd - f.BodyStart), sites, m.ImportedFuncCount);
        }
        for (int i = 0; i < n; i++)
        {
            if (!leaf[i] || _size[i] > MaxBody || (long)_size[i] * sites[i] > MaxProduct) continue;
            var t = m.FuncTypeOf(m.ImportedFuncCount + i);
            if (t.Results.Length > 1) continue;
            _eligible[i] = true;
        }
        foreach (int f in keep)
            if (f >= m.ImportedFuncCount) _eligible[f - m.ImportedFuncCount] = false;
    }

    /// <summary>
    /// Counts the direct calls of a body into <paramref name="sites"/>; returns whether the body is a
    /// leaf (no call of any kind, no exception handling: what the tree cannot take is left out too).
    /// </summary>
    private static bool Scan(ReadOnlySpan<byte> code, int[] sites, int imported)
    {
        var r = new WasmReader(code);
        bool leaf = true;
        while (!r.AtEnd)
        {
            byte op = r.ReadByte();
            switch (op)
            {
                case 0x02 or 0x03 or 0x04:
                    {
                        byte b = r.PeekByte();
                        if (b == 0x40 || (b & 0xC0) == 0x40) r.ReadByte();
                        else r.ReadS33();
                        break;
                    }
                case 0x10:
                    {
                        uint x = r.ReadU32();
                        if (x >= imported && x - imported < sites.Length) sites[x - imported]++;
                        leaf = false;
                        break;
                    }
                case 0x06:
                    {
                        byte b = r.PeekByte();
                        if (b == 0x40 || (b & 0xC0) == 0x40) r.ReadByte();
                        else r.ReadS33();
                        leaf = false;
                        break;
                    }
                case 0x07 or 0x08 or 0x09 or 0x0A or 0x11 or 0x12 or 0x13 or 0x18 or 0x19 or 0xFD:
                    // Calls, tail calls, exception handling, SIMD: not a leaf (or not one the tree takes).
                    Wasm2Cs.CodeGen.FunctionEmitter.SkipImmediates(op, ref r);
                    leaf = false;
                    break;
                case 0x14 or 0x15 or 0x1F:
                    // call_ref, return_call_ref, try_table: the rest of the body is not scanned.
                    return false;
                default:
                    Wasm2Cs.CodeGen.FunctionEmitter.SkipImmediates(op, ref r);
                    break;
            }
        }
        return leaf;
    }

    /// <summary>The bytes inlined into a caller of <paramref name="size"/> bytes.</summary>
    private static int Budget(int size) => Math.Min(CallerBudget, Math.Max(MinCallerBudget, size / CallerGrowth));

    /// <summary>Splices eligible callees into <paramref name="f"/>; returns whether it did any.</summary>
    public bool Run(FuncIr f)
    {
        _pool.Clear();
        var own = _m.Functions[f.Index - _m.ImportedFuncCount];
        int budget = Budget(own.BodyEnd - own.BodyStart);
        bool changed = false;
        Visit(f.Body, f, ref budget, ref changed, false);
        return changed;
    }

    private void Visit(Node n, FuncIr f, ref int budget, ref bool changed, bool loop)
    {
        for (int i = 0; i < n.Ops.Length; i++)
        {
            Visit(n.Ops[i], f, ref budget, ref changed, loop);
            if (Splice(n.Ops[i], f, ref budget, loop) is { } b) { n.Ops[i] = b; changed = true; }
        }
        bool inner = loop || n.Kind == NodeKind.Loop;
        if (n.Body != null) Visit(n.Body, f, ref budget, ref changed, inner);
        if (n.Else != null) Visit(n.Else, f, ref budget, ref changed, inner);
    }

    private void Visit(List<Node> list, FuncIr f, ref int budget, ref bool changed, bool loop)
    {
        for (int i = 0; i < list.Count; i++)
        {
            Visit(list[i], f, ref budget, ref changed, loop);
            if (Splice(list[i], f, ref budget, loop) is { } b) { list[i] = b; changed = true; }
        }
    }

    /// <summary>The block that replaces a call, or null to keep the call.</summary>
    private Node? Splice(Node call, FuncIr f, ref int budget, bool loop)
    {
        if (call.Kind != NodeKind.Call || call.Index < _m.ImportedFuncCount) return null;
        int d = call.Index - _m.ImportedFuncCount;
        if (!_eligible[d] || _size[d] > budget || call.Index == f.Index) return null;
        if (!loop && _size[d] > Tiny) return null;
        var fn = _m.Functions[d];
        foreach (var t in fn.Locals)
            if (t is not (ValType.I32 or ValType.I64 or ValType.F32 or ValType.F64 or ValType.FuncRef or ValType.ExternRef)) return null;
        FuncIr callee;
        try
        {
            callee = TreeBuilder.Build(_m, call.Index, _m.Bytes.AsSpan(fn.BodyStart, fn.BodyEnd - fn.BodyStart), fn.Locals);
        }
        catch (UnsupportedException)
        {
            _eligible[d] = false;
            return null;
        }
        budget -= _size[d];
        // The callee's locals become locals of the caller. Inlined bodies never nest (callees are
        // leaves) and their locals live only inside them, so every inlined body shares them.
        // An argument that holds an inlined body runs it while the parameters are being set, so
        // such a call gets locals of its own.
        bool shared = !call.Ops.Any(HasInlined);
        var map = new int[callee.Locals.Count];
        var taken = new Dictionary<ValType, int>();
        for (int i = 0; i < map.Length; i++)
        {
            var t = callee.Locals[i];
            if (!shared)
            {
                map[i] = f.AddLocal(t);
                continue;
            }
            if (!_pool.TryGetValue(t, out var list)) _pool[t] = list = [];
            int k = taken.GetValueOrDefault(t);
            taken[t] = k + 1;
            if (k == list.Count) list.Add(f.AddLocal(t));
            map[i] = list[k];
        }
        var root = callee.Body;
        Remap(root, map, root);
        var head = new List<Node>(map.Length + root.Body!.Count + 1);
        int np = callee.Type.Params.Length;
        for (int i = 0; i < np; i++) head.Add(Node.Set(map[i], call.Ops[i]));
        // A wasm function's locals start at zero on every call.
        for (int i = np; i < map.Length; i++) head.Add(Node.Set(map[i], Zero(callee.Locals[i])));
        if (_steps) head.Add(new Node { Kind = NodeKind.Other, Op = StepOp, Raw = [StepOp] });
        head.AddRange(root.Body);
        root.Body = head;
        root.Type = root.BlockType;
        root.Inlined = true;
        return root;
    }

    private static bool HasInlined(Node n)
    {
        if (n.Inlined) return true;
        foreach (var o in n.Ops) if (HasInlined(o)) return true;
        if (n.Body != null) foreach (var x in n.Body) if (HasInlined(x)) return true;
        if (n.Else != null) foreach (var x in n.Else) if (HasInlined(x)) return true;
        return false;
    }

    private static Node Zero(ValType t) => t switch
    {
        ValType.I32 => Node.I32(0),
        ValType.I64 => Node.I64(0),
        ValType.F32 => new Node { Kind = NodeKind.Const, Op = 0x43, Type = ValType.F32 },
        ValType.F64 => new Node { Kind = NodeKind.Const, Op = 0x44, Type = ValType.F64 },
        ValType.FuncRef or ValType.ExternRef => new Node { Kind = NodeKind.Other, Op = 0xD0, Type = t, Raw = [0xD0, (byte)t] },
        _ => throw new UnsupportedException("local of type " + t),
    };

    /// <summary>Renames the callee's locals and turns its returns into branches to its block.</summary>
    private static void Remap(Node n, int[] map, Node root)
    {
        if (n.Kind is NodeKind.LocalGet or NodeKind.LocalSet or NodeKind.LocalTee) n.Index = map[n.Index];
        else if (n.Kind == NodeKind.Return)
        {
            n.Kind = NodeKind.Br;
            n.Op = 0x0C;
            n.Target = root;
        }
        foreach (var o in n.Ops) Remap(o, map, root);
        if (n.Body != null) foreach (var s in n.Body) Remap(s, map, root);
        if (n.Else != null) foreach (var s in n.Else) Remap(s, map, root);
    }
}

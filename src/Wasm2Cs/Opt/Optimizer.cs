using Wasm2Cs.Wasm;

namespace Wasm2Cs.Opt;

/// <summary>
/// Generation-time passes on a function's tree. A function the tree does not model is left as it is.
/// </summary>
internal static class Optimizer
{
    /// <summary>The optimized body and locals (beyond the parameters) of a function, or null to keep it.</summary>
    public static (byte[] Code, ValType[] Locals)? Run(Module m, int funcIndex, Function f, Inliner? inliner, bool steps, bool boundsChecks = false, Returns? returns = null)
    {
        FuncIr ir;
        try
        {
            ir = TreeBuilder.Build(m, funcIndex, m.Bytes.AsSpan(f.BodyStart, f.BodyEnd - f.BodyStart), f.Locals);
        }
        catch (UnsupportedException)
        {
            return null;
        }
        inliner?.Run(ir);
        returns?.Run(ir);
        // Until nothing changes (a cap guards against passes undoing each other).
        for (int i = 0; i < 8; i++)
        {
            bool changed = Propagate.Run(ir);
            changed |= Cleanup.DeadStores(ir);
            changed |= Liveness.Run(ir);
            changed |= Conditions.Run(ir);
            changed |= Cleanup.Flatten(ir, steps);
            if (!changed) break;
        }
        Remat.Run(ir);
        Idioms.Run(ir, m);
        // Explicit checks of memory 0 (32-bit): the ones an earlier access covers are marked.
        if (boundsChecks && m.TotalMemoryCount > 0 && !m.MemoryOf(0).Is64) Checks.Run(ir);
        Coalesce.Run(ir, ir.Type.Params.Length + f.Locals.Length);
        var code = TreeEncoder.Encode(ir);
        return (code, [.. ir.Locals.Skip(ir.Type.Params.Length)]);
    }
}

namespace Wasm2Cs.Runtime;

/// <summary>
/// The pending tail call of the current thread (the tail-call proposal's return_call and
/// return_call_indirect).
/// </summary>
/// <remarks>
/// A function that makes tail calls is translated into a body method, which on a tail call stores
/// the callee and its arguments here and returns, and a wrapper that calls the body and then runs
/// pending calls in a loop until none is left. Each call in the loop goes to the callee's body
/// method (<see cref="FuncRef.TailFn"/>), so a chain of tail calls runs at constant stack depth
/// however long it is, across modules too. <see cref="Thunk"/> points to a method of the caller's
/// module that reads the arguments back and calls <see cref="Fn"/> with them.
/// </remarks>
public static class TailCall
{
    /// <summary>The pending call (a <c>delegate*&lt;R&gt;</c>), or 0 when none is pending.</summary>
    [ThreadStatic] public static nint Thunk;

    /// <summary>The method to call: a function pointer whose first parameter is the instance.</summary>
    [ThreadStatic] public static nint Fn;

    /// <summary>The instance <see cref="Fn"/> belongs to.</summary>
    [ThreadStatic] public static object? Instance;

    [ThreadStatic] private static long[]? t_ints;
    [ThreadStatic] private static object?[]? t_refs;

    /// <summary>The arguments of numeric type, as bits, by parameter index.</summary>
    public static long[] Ints(int n)
    {
        var a = t_ints;
        if (a is null || a.Length < n) t_ints = a = new long[Math.Max(n, 16)];
        return a;
    }

    /// <summary>The arguments of reference type, by parameter index.</summary>
    public static object?[] Refs(int n)
    {
        var a = t_refs;
        if (a is null || a.Length < n) t_refs = a = new object?[Math.Max(n, 16)];
        return a;
    }

    /// <summary>The arguments of numeric type, as last stored.</summary>
    public static long[] IntArgs => t_ints!;

    /// <summary>The arguments of reference type, as last stored.</summary>
    public static object?[] RefArgs => t_refs!;
}

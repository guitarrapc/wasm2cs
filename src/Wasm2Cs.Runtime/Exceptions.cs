namespace Wasm2Cs.Runtime;

/// <summary>
/// An exception tag (exception handling). Tags are compared by identity: a module that imports a
/// tag catches exactly the exceptions thrown with the instance it was given.
/// </summary>
/// <param name="typeId">The canonical id (<see cref="TypeRegistry"/>) of the tag's function type.</param>
public sealed class Tag(int typeId, string? name = null)
{
    public readonly int TypeId = typeId;
    public string? Name { get; } = name;
    public override string ToString() => Name ?? "tag";
}

/// <summary>
/// A WebAssembly exception: thrown by <c>throw</c>, caught by <c>try_table</c> or <c>try</c>, and
/// the value of an <c>exnref</c>. Traps (<see cref="WasmTrap"/>) are not WebAssembly exceptions
/// and no WebAssembly handler catches them.
/// </summary>
public sealed class WasmException(Tag tag, object?[] values) : Exception("uncaught WebAssembly exception")
{
    /// <summary>The tag the exception was thrown with.</summary>
    public readonly Tag Tag = tag;

    /// <summary>The exception's values, boxed, in the order of the tag's parameters.</summary>
    public readonly object?[] Values = values;

    /// <summary>
    /// Set by a legacy <c>delegate</c> while the exception is on its way to the handler it was
    /// delegated to (an id local to the function), so that the handlers in between let it pass. 0
    /// otherwise.
    /// </summary>
    public int Delegate;

    /// <summary>The exception <c>throw_ref</c> throws: <paramref name="exn"/>, or a trap when it is null.</summary>
    public static Exception ThrowRef(object? exn)
    {
        if (exn is not WasmException e) return new WasmTrap(WasmTrap.NullExceptionReference);
        e.Delegate = 0;
        return e;
    }
}

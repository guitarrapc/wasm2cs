namespace Wasm2Cs.Runtime;

/// <summary>A WebAssembly trap raised by generated code or the runtime.</summary>
public sealed class WasmTrap : Exception
{
    public WasmTrap(string message) : base(message) { }
    public WasmTrap(string message, Exception inner) : base(message, inner) { }

    public const string Unreachable = "unreachable";
    public const string MemoryOutOfBounds = "out of bounds memory access";
    public const string TableOutOfBounds = "out of bounds table access";
    public const string UndefinedElement = "undefined element";
    public const string UninitializedElement = "uninitialized element";
    public const string IndirectCallTypeMismatch = "indirect call type mismatch";
    public const string IntegerDivideByZero = "integer divide by zero";
    public const string IntegerOverflow = "integer overflow";
    public const string InvalidConversion = "invalid conversion to integer";
    public const string NullReference = "null reference";
    public const string NullExceptionReference = "null exception reference";
    public const string UnalignedAtomic = "unaligned atomic";
    public const string ExpectedSharedMemory = "expected shared memory";

    /// <summary>
    /// Maps an exception escaping generated code to the trap it stands for: .NET raises its own
    /// arithmetic exceptions for integer division, which are wasm traps.
    /// </summary>
    public static WasmTrap? From(Exception e) => e switch
    {
        WasmTrap t => t,
        DivideByZeroException => new WasmTrap(IntegerDivideByZero, e),
        OverflowException => new WasmTrap(IntegerOverflow, e),
        ArithmeticException => new WasmTrap(IntegerOverflow, e),
        _ => null,
    };
}

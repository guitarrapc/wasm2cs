namespace Wasm2Cs.Runtime;

/// <summary>Marks a member of a generated module class as the export of the given wasm name.</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Property, AllowMultiple = false)]
public sealed class WasmExportAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}

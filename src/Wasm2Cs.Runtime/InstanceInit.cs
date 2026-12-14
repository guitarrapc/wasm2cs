namespace Wasm2Cs.Runtime;

/// <summary>How a generated module's constructor initializes the new instance.</summary>
public enum InstanceInit
{
    /// <summary>Instantiation as the spec has it: globals, tables, data segments, then the start function.</summary>
    Full,

    /// <summary>
    /// The memories already hold the active data segments (<c>InstallDataSegments</c>, or a
    /// <see cref="MemoryImage"/> of such a memory): they are not written again, so the pages an
    /// image shares stay shared. The start function runs.
    /// </summary>
    DataInstalled,

    /// <summary>
    /// For an instance that resumes from a saved state: globals and tables are initialized, but the
    /// active data segments are not written into the memories and the start function does not run.
    /// The host passes memories that hold the saved contents and then calls <c>RestoreGlobals</c>.
    /// </summary>
    Resume,
}

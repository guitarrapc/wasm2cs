namespace Wasm2Cs.CodeGen;

public enum DataMode
{
    /// <summary>Data segments are written into the source as base64 literals.</summary>
    Inline,

    /// <summary>
    /// Data segments are written to <c>{ClassName}.data.bin</c>, which the project embeds as a
    /// resource of that logical name.
    /// </summary>
    Resource,

    /// <summary>
    /// <see cref="Resource"/>, deflate-compressed: <c>{ClassName}.data.deflate</c>, decompressed
    /// when an instance first needs it.
    /// </summary>
    CompressedResource,
}

public sealed class TranslateOptions
{
    /// <summary>Namespace of the generated code.</summary>
    public string Namespace { get; set; } = "Wasm";

    /// <summary>Name of the generated module class.</summary>
    public string ClassName { get; set; } = "Module";

    /// <summary>
    /// Check every memory access against the memory's size and trap when it is out of bounds.
    /// Off by default, as in wasm2go: a wasm32 memory is then a guarded <c>LinearMemory</c> (the
    /// generated constructor makes one when it defines the memory) and its accesses carry no check;
    /// an access outside it faults inside the reservation, and the fault is a trap where
    /// <c>GuardTraps.Available</c> (64-bit Linux, macOS and Windows) and ends the process elsewhere.
    /// Turn the checks on for a 32-bit host. memory64 is always checked.
    /// </summary>
    public bool BoundsChecks { get; set; }

    public DataMode DataMode { get; set; } = DataMode.Inline;

    /// <summary>Approximate size in characters of each generated source file of function bodies.</summary>
    public int MaxFileChars { get; set; } = 4 << 20;

    /// <summary>
    /// Bytes of wasm code per nested class of function bodies. Roslyn compiles the methods of one
    /// type one after another and only different types in parallel, so a module whose functions
    /// are all members of one class builds on one core. When the module's code is larger than
    /// this, its functions go into nested static classes (<c>F_0</c>, <c>F_1</c>, ...) of about
    /// this much code each, in function order, and calls between them name the class. 0 keeps
    /// every function in the module's class.
    /// </summary>
    public int NestedClassBytes { get; set; } = 64 << 10;

    /// <summary>Use names from the name section in method names.</summary>
    public bool UseNames { get; set; } = true;

    /// <summary>
    /// Functions whose body is larger than this many bytes of wasm have their large blocks and
    /// loops moved into methods of their own, so that no generated method grows past the sizes
    /// at which .NET's JIT stops optimizing (it compiles such methods with MinOpts). 0 turns
    /// outlining off (the default): ahead-of-time compiled builds (ReadyToRun, NativeAOT) do not
    /// fall back to MinOpts, and there the copy in and out of outlined regions only costs time.
    /// 16000 is a good value for code that runs under the JIT.
    /// </summary>
    public int OutlineThreshold { get; set; }

    /// <summary>
    /// Functions (by name in the name section, or exported name) put in table 0 just past its
    /// entries, in this order, and called through those entries: every direct call to one becomes
    /// a call through its entry, which a host may replace with a function of its own of the same
    /// type (calling what the entry held to do the function's own work). Empty by default.
    /// </summary>
    public IReadOnlyList<string> TableCalls { get; set; } = [];

    /// <summary>
    /// Add the class <c>WasiImports</c>, which implements the module's <c>wasi_snapshot_preview1</c>
    /// imports with <c>Wasm2Cs.Wasi.WasiPreview1</c> (the generated code then needs the
    /// Wasm2Cs.Wasi library). Off by default: the host implements the interface itself.
    /// </summary>
    public bool Wasi { get; set; }

    /// <summary>
    /// The exported functions the generated class exposes, by export name, and the roots of
    /// dead-code elimination together with the start function, the functions of element segments
    /// and those a global refers to. Null (the default) keeps every export; an empty list keeps none.
    /// </summary>
    public IReadOnlyCollection<string>? EntryExports { get; set; }

    /// <summary>
    /// Translate every function of the module. By default a function that no root reaches through
    /// direct calls and <c>ref.func</c> (see <see cref="EntryExports"/>) is left out.
    /// </summary>
    public bool KeepDeadFunctions { get; set; }

    /// <summary>
    /// Count the steps the code takes (one per function entry and per pass through a loop header)
    /// so that the host can limit them (<c>SetStepLimit</c>), read them (<c>Steps</c>) and stop the
    /// code from another thread (<c>Interrupt</c>). Off by default.
    /// </summary>
    public bool StepBudget { get; set; }

    /// <summary>
    /// Plain loads and stores (not only the atomic ones) as acquire loads and release stores where
    /// the host's memory model is weaker than x86's (arm64), through <c>Ordered</c>: code that
    /// shares a memory between threads and orders its accesses the way x86 does (such as a kernel
    /// whose barriers are compiler barriers only) then runs on those hosts as on x86. On x86 the
    /// accesses stay plain. Off by default.
    /// </summary>
    public bool OrderedMemory { get; set; }

    /// <summary>
    /// Without counting steps, test at each loop header whether the host has called
    /// <c>Interrupt</c> (from any thread), and stop the code there with a trap. Cheaper than
    /// <see cref="StepBudget"/>, which this cannot be combined with: no step limit, no step count,
    /// nothing at function entries or around calls. Off by default.
    /// </summary>
    public bool InterruptChecks { get; set; }

    /// <summary>
    /// With <see cref="StepBudget"/>, take steps at loop headers only (one per pass), counted in the
    /// instance: no step at function entries and nothing around calls. Cheaper, and still
    /// deterministic (code that runs on passes a loop header, or recurses until the stack ends).
    /// The functions of <see cref="OuterLoopSteps"/> keep the count in a local, as interpreters'
    /// dispatch loops want. Off by default.
    /// </summary>
    public bool StepsAtLoopsOnly { get; set; }

    /// <summary>
    /// With <see cref="StepBudget"/> or <see cref="InterruptChecks"/>, functions (by name in the name section, or exported name)
    /// whose loops take a step only when no other loop of the function holds them: a loop nested
    /// in another takes none. For a function whose inner loops always end (an interpreter's loop
    /// over the instructions of a block, inside its loop over blocks), whose hottest loop then
    /// skips the count. The outer loops and the function's entry still take theirs, so the host
    /// still notices an <c>Interrupt</c> there. Empty by default.
    /// </summary>
    public IReadOnlyList<string> OuterLoopSteps { get; set; } = [];

    /// <summary>
    /// Run the generation-time optimizations. Within straight-line code, a load of an address that
    /// was just loaded or stored (same base, offset and width, no store that may alias, call or
    /// label between) takes the value it already has, which the .NET JIT cannot do across the
    /// unsafe memory accesses. A jump to a loop that starts with a br_table on a local, right after
    /// the local is set to a constant, goes straight to the case's target. A bounds check that an
    /// earlier one of the same address implies is left out. Before that, each function goes
    /// through the tree optimizer: constant and copy propagation, constant folding and
    /// simplification, branch folding, removal of unreachable code, dead stores and unused blocks,
    /// and the inlining of small leaf functions (<see cref="Inline"/>). On by default.
    /// </summary>
    public bool Optimize { get; set; } = true;

    /// <summary>
    /// With <see cref="Optimize"/>, splice small leaf functions (no call in their body) into their
    /// callers, as wasm2go does. On by default.
    /// </summary>
    public bool Inline { get; set; } = true;

    /// <summary>
    /// With <see cref="Inline"/>, also splice into loops small functions that make calls but have a
    /// way through without one and no loop (an accessor whose slow path calls out); their calls
    /// stay calls. On by default; costs code size (the Linux kernel's C# grows by about 6%).
    /// </summary>
    public bool InlineCalls { get; set; } = true;

    /// <summary>
    /// With <see cref="Optimize"/>, a function that starts with a dispatch loop on its first
    /// parameter (Go's wasm code resumes a function at any of its blocks this way) and has loops
    /// gets two methods: the one calls reach, which takes the entries that start the function from
    /// the top, and a copy with every entry, which the first hands the others to (a goroutine
    /// resumed in the middle of a function). Without the entries into the middle of its loops, the
    /// .NET JIT sees ordinary loops in the first. On by default; costs code size.
    /// </summary>
    public bool SplitResumeEntries { get; set; } = true;

    /// <summary>Tests turn this off to compare against every check (with <see cref="BoundsChecks"/>).</summary>
    internal bool ElideCoveredChecks { get; set; } = true;

    /// <summary>
    /// C# bodies that replace exported functions, each run when the CPU has the feature it names, the
    /// translated body staying the fallback (wasm2go's assembly overrides, in C#). See
    /// docs/cs-overrides.md. Null by default.
    /// </summary>
    public CsOverrideManifest? CsOverrides { get; set; }

    /// <summary>
    /// Functions (by name in the name section, or exported name) that run only while a C# condition
    /// holds, mapped to it: the method starts with <c>if (!(condition)) throw W.Unreachable();</c>,
    /// and is neither inlined nor read for its results. For code the host knows it never enters,
    /// such as an emulator's JIT where the host offers none: a condition the .NET compilers fold
    /// (<c>System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported</c> under NativeAOT)
    /// lets them drop the rest of the body and the functions only it calls. <c>false</c> translates
    /// the body as the trap alone, so that what only it calls is left out of the C# too. Empty by default.
    /// </summary>
    public IReadOnlyDictionary<string, string> Gates { get; set; } = new Dictionary<string, string>();

    /// <summary>
    /// Check the host's stack: enough functions for every recursion to pass one (through direct
    /// calls, tables, references or the host), and for no long run of calls to pass none, start by
    /// comparing the stack pointer with the thread's limit (<c>Wasm2Cs.Runtime.StackGuard</c>) and
    /// trap (<c>call stack exhausted</c>) when little of the stack is left. Without it a recursion
    /// that is too deep overflows the stack, which ends a .NET process. Off by default.
    /// </summary>
    public bool StackChecks { get; set; }

    /// <summary>
    /// Mark the functions whose body is at most this many bytes of wasm with
    /// <c>MethodImplOptions.AggressiveInlining</c>, for the .NET compilers to inline them into their
    /// callers: a call costs a translated function more than the few instructions of a small
    /// body (the frame, and the registers saved for it). The translator's own inlining
    /// (<see cref="Inline"/>) takes functions that call nothing; this reaches the small ones that
    /// do call. The machine code grows with it (CPython: 48 gives 6 % more and 4 % fewer
    /// instructions in a loop of calls; 160 nearly doubles it for 7 %). 0, the default, marks none.
    /// </summary>
    public int InlineHintBytes { get; set; }

    /// <summary>Make the module class and its import interfaces public.</summary>
    public bool Public { get; set; } = true;
}

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Wasm2Cs.Wasm;

namespace Wasm2Cs.CodeGen;

/// <summary>The files a translation produces.</summary>
public sealed class TranslationResult
{
    /// <summary>C# source files by file name.</summary>
    public Dictionary<string, string> Sources { get; } = [];

    /// <summary>Binary files by file name (the data blob in <see cref="DataMode.Resource"/> mode).</summary>
    public Dictionary<string, byte[]> Binaries { get; } = [];

    /// <summary>How each imported function is bound: the interface, its property on <c>Imports</c>, and the method.</summary>
    public List<ImportedFunction> ImportedFunctions { get; } = [];

    /// <summary>Imported memories, tables and globals, by their property on <c>Imports</c>.</summary>
    public List<ImportedValue> ImportedValues { get; } = [];

    /// <summary>Defined functions left out because no root reaches them (dead-code elimination).</summary>
    public int DeadFunctions { get; internal set; }

    /// <summary>Functions that start with a stack check (<see cref="TranslateOptions.StackChecks"/>).</summary>
    public int StackCheckedFunctions { get; internal set; }
}

public sealed record ImportedValue(string Module, string Name, ExternalKind Kind, string Property, ValType? GlobalType);

/// <param name="TypeKey">What <c>TypeRegistry.Get</c> takes for the import's type: its signature, or the canonical form of a type written with GC's encodings.</param>
public sealed record ImportedFunction(string Module, string Name, string Interface, string Property, string Method, FuncType Type, string TypeKey);

/// <summary>Translates a whole module into a C# partial class.</summary>
public sealed class ModuleEmitter
{
    private readonly ConcurrentDictionary<FuncType, string> _typeIds = new();
    /// <summary>GC type ids: canonical form -> (field, supertype's field or null, order of declaration).</summary>
    private readonly ConcurrentDictionary<string, (string Field, string? Super, int Order)> _gcTypeIds = new();
    private readonly ConcurrentDictionary<int, string> _canon = new();
    private int _gcOrder;
    private readonly ConcurrentDictionary<int, bool> _refs = new();

    /// <summary>Function indices per MakeRef method (see the function references).</summary>
    private const int RefChunk = 512;
    private readonly string[] _funcNames;
    private readonly HashSet<string> _memberNames = new(StringComparer.Ordinal);

    public Module Module { get; }
    public TranslateOptions Options { get; }
    /// <summary>Whether function bodies go through the tree optimizer (<see cref="Opt.Optimizer"/>) first.</summary>
    internal bool Passes => Options.Optimize;
    /// <summary>The leaf-function inliner, made before the functions are emitted.</summary>
    internal Opt.Inliner? Inliner { get; private set; }
    /// <summary>The functions known to return one constant (<see cref="Opt.Returns"/>).</summary>
    internal Opt.Returns? Returns { get; private set; }
    public string ClassName => Options.ClassName;

    public ModuleEmitter(Module module, TranslateOptions options)
    {
        Module = module;
        Options = options;
        _funcNames = new string[module.TotalFuncCount];
        var used = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < _funcNames.Length; i++)
        {
            string n = "F" + i.ToString(CultureInfo.InvariantCulture);
            if (options.UseNames && module.FunctionNames.TryGetValue(i, out var name))
            {
                string s = Sanitize(name, allowKeyword: true);
                if (s.Length > 40) s = s[..40];
                s = s.TrimStart('@');
                n += "_" + s;
            }
            _funcNames[i] = n;
            used.Add(n);
        }
        foreach (var n in used) _memberNames.Add(n);
    }

    /// <summary>Translates <paramref name="module"/>.</summary>
    public static TranslationResult Translate(Module module, TranslateOptions options)
    {
        var overrides = CsOverrides.Resolve(module, options.CsOverrides);
        var slots = TableCalls.Apply(module, options.TableCalls);
        foreach (int f in overrides.Keys)
            if (slots.ContainsKey(f)) throw new WasmFormatException($"C# overrides: \"{overrides[f].Label}\" is also in the table calls");
        if (options.StepsAtLoopsOnly && !options.StepBudget)
            throw new ArgumentException("steps at loops only need a step budget", nameof(options));
        if (options.StepBudget && options.InterruptChecks)
            throw new ArgumentException("a step budget and interrupt checks cannot be combined: the step budget notices an Interrupt too", nameof(options));
        var outer = ResolveNames(module, options.OuterLoopSteps, "outer loop steps");
        var gates = new Dictionary<int, string>();
        foreach (var (name, condition) in options.Gates)
        {
            if (string.IsNullOrWhiteSpace(condition)) throw new ArgumentException($"gates: {name} has no condition", nameof(options));
            foreach (int f in ResolveNames(module, [name], "gates"))
            {
                if (overrides.ContainsKey(f)) throw new WasmFormatException($"gates: {name} also has a C# override");
                if (slots.ContainsKey(f)) throw new WasmFormatException($"gates: {name} is also in the table calls");
                gates[f] = condition.Trim();
            }
        }
        return new ModuleEmitter(module, options) { TableCallSlots = slots, Overrides = overrides, OuterLoopStepFuncs = outer, Gates = gates }.Run();
    }

    /// <summary>The functions <paramref name="names"/> name (in the name section, or exports), by index.</summary>
    private static HashSet<int> ResolveNames(Module module, IReadOnlyList<string> names, string what)
    {
        var set = new HashSet<int>();
        if (names.Count == 0) return set;
        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (index, name) in module.FunctionNames) byName.TryAdd(name, index);
        foreach (var e in module.Exports)
            if (e.Kind == ExternalKind.Func) byName.TryAdd(e.Name, e.Index);
        foreach (var n in names)
        {
            if (!byName.TryGetValue(n, out int f)) throw new WasmFormatException($"{what}: no function named {n}");
            set.Add(f);
        }
        return set;
    }

    /// <summary>The functions that run only while their condition holds (<see cref="TranslateOptions.Gates"/>), by index.</summary>
    internal IReadOnlyDictionary<int, string> Gates { get; private init; } = new Dictionary<int, string>();

    /// <summary>The functions whose nested loops take no step (<see cref="TranslateOptions.OuterLoopSteps"/>), by index.</summary>
    internal IReadOnlySet<int> OuterLoopStepFuncs { get; private init; } = new HashSet<int>();

    /// <summary>The table 0 entry that direct calls to a function go through, by function index.</summary>
    internal IReadOnlyDictionary<int, int> TableCallSlots { get; private init; } = new Dictionary<int, int>();

    /// <summary>The functions a C# override replaces (<see cref="TranslateOptions.CsOverrides"/>), by index.</summary>
    internal IReadOnlyDictionary<int, CsOverrideFunction> Overrides { get; private init; } = new Dictionary<int, CsOverrideFunction>();

    /// <summary>The export a fork runs (wasm2go's POSIX extension): <c>() -> i32</c>, its exit status.</summary>
    public const string ForkChildExport = "__wasip1_posix_extension_fork_child";

    private bool? _canFork;

    /// <summary>
    /// Whether the module can fork with <c>--wasi</c>: it imports the POSIX extension's
    /// <c>proc_fork</c> and exports <see cref="ForkChildExport"/>.
    /// </summary>
    public bool CanFork => _canFork ??= Options.Wasi && ForkChild is not null
        && Module.FuncImports.Any(i => i.Module == WasiBinding.PosixModule && i.Name == "proc_fork");

    /// <summary>The function a fork runs, or null.</summary>
    public int? ForkChild =>
        Module.Exports.FirstOrDefault(x => x.Kind == ExternalKind.Func && x.Name == ForkChildExport) is { } e
        && Module.FuncTypeOf(e.Index).Equals(new FuncType([], [ValType.I32])) ? e.Index : null;

    // ------------------------------------------------------------------ naming

    public string FuncName(int idx) => _funcNames[idx];

    /// <summary>The nested class of each defined function (see <see cref="TranslateOptions.NestedClassBytes"/>), or null when they are all members of the module's class.</summary>
    private int[]? _nestedClass;

    /// <summary>The nested class of function bodies <paramref name="part"/>.</summary>
    internal static string NestedClassName(int part) => "F_" + part.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// How code anywhere in the module's class names function <paramref name="idx"/>: with its
    /// nested class when functions are split into nested classes.
    /// </summary>
    public string FuncRef(int idx) =>
        _nestedClass is { } parts && idx >= Module.ImportedFuncCount
            ? NestedClassName(parts[idx - Module.ImportedFuncCount]) + "." + _funcNames[idx]
            : _funcNames[idx];

    /// <summary>Puts the defined functions, in order, into nested classes of about <see cref="TranslateOptions.NestedClassBytes"/> of wasm code each.</summary>
    private void AssignNestedClasses()
    {
        var fs = Module.Functions;
        long size = Options.NestedClassBytes, total = 0;
        foreach (var f in fs) total += f.BodyEnd - f.BodyStart;
        if (size <= 0 || total <= size) return;
        var parts = new int[fs.Count];
        long acc = 0;
        for (int i = 0; i < fs.Count; i++)
        {
            parts[i] = (int)(acc / size);
            acc += fs[i].BodyEnd - fs[i].BodyStart;
        }
        for (int p = 0; p <= parts[^1]; p++) _memberNames.Add(NestedClassName(p));
        _nestedClass = parts;
    }

    /// <summary>Functions that make tail calls: their body method is named with <see cref="TailBodySuffix"/>.</summary>
    internal ConcurrentDictionary<int, bool> TailFuncs { get; } = new();

    /// <summary>The thunks tail calls use, by signature.</summary>
    private readonly ConcurrentDictionary<string, FuncType> _tailThunks = new();

    internal const string TailBodySuffix = "_tc";

    /// <summary>The thunk that runs the pending tail call to a function of type <paramref name="t"/>.</summary>
    internal string TailThunk(FuncType t)
    {
        string sig = Signature(t);
        _tailThunks.TryAdd(sig, t);
        return "TT_" + sig;
    }

    private string TailEntry(int f) => FuncRef(f) + (TailFuncs.ContainsKey(f) ? TailBodySuffix : "");

    public string GlobalRef(int idx)
    {
        string g = "m.G" + idx.ToString(CultureInfo.InvariantCulture);
        return IsCellGlobal(idx) ? g + ".Value" : g;
    }

    private HashSet<int>? _exportedMutable;

    /// <summary>
    /// Whether global <paramref name="idx"/> lives in a <c>GlobalCell</c> shared with other modules:
    /// imported globals, and exported mutable ones.
    /// </summary>
    public bool IsCellGlobal(int idx)
    {
        if (idx < Module.ImportedGlobalCount) return true;
        _exportedMutable ??= [.. Module.Exports.Where(x => x.Kind == ExternalKind.Global && Module.GlobalTypeOf(x.Index).Mutable).Select(x => x.Index)];
        return _exportedMutable.Contains(idx);
    }

    public void NeedRef(int f) => _refs.TryAdd(f, true);

    private readonly ConcurrentDictionary<int, bool> _dataUsed = new();

    /// <summary>Notes that function code names data segment <paramref name="seg"/> (<c>memory.init</c>, <c>data.drop</c>).</summary>
    public void NeedData(int seg) => _dataUsed.TryAdd(seg, true);

    /// <summary>
    /// Whether the class has a field for data segment <paramref name="i"/>: a passive segment, or
    /// one that code names. An active segment is dropped once written, so only <c>memory.init</c>
    /// and <c>data.drop</c> read its (empty) field: Go's tens of thousands of segments need none.
    /// </summary>
    private bool HasDataField(int i) => Module.Datas[i].Mode != SegmentMode.Active || _dataUsed.ContainsKey(i);

    public string TypeIdField(FuncType t) => _typeIds.GetOrAdd(t, _ => "T" + Signature(t));

    /// <summary>
    /// The field (or constant) with the canonical id of type <paramref name="typeIndex"/>: a plain
    /// function type's signature id, or, for a type written with GC's encodings, the id of its
    /// canonical form, registered with its supertype.
    /// </summary>
    public string TypeIdFieldOf(int typeIndex)
    {
        var m = Module;
        if ((uint)typeIndex >= (uint)m.TypeDefs.Count) throw new WasmFormatException("unknown type");
        var d = m.TypeDefs[typeIndex];
        if (!d.IsGc) return TypeIdField(m.Types[typeIndex]);
        lock (_gcTypeIds)
        {
            string canon = Canon(typeIndex);
            if (_gcTypeIds.TryGetValue(canon, out var have)) return have.Field;
            string? super = d.Super is int s ? TypeIdFieldOf(s) : null;
            var entry = ("TG" + typeIndex.ToString(CultureInfo.InvariantCulture), super, _gcOrder++);
            _gcTypeIds[canon] = entry;
            return entry.Item1;
        }
    }

    /// <summary>
    /// The canonical form of a type: its rec group written out (types of the group by their
    /// position in it, types outside by their own canonical form) and its position in the group.
    /// Two types are the same type exactly when their forms are equal.
    /// </summary>
    public string Canon(int typeIndex)
    {
        if (_canon.TryGetValue(typeIndex, out var c)) return c;
        var m = Module;
        var d = m.TypeDefs[typeIndex];
        var sb = new StringBuilder("rec(");
        for (int j = d.GroupStart; j < d.GroupStart + d.GroupSize; j++)
        {
            var t = m.TypeDefs[j];
            if (j > d.GroupStart) sb.Append(';');
            sb.Append(t.Final ? 'F' : 'S');
            if (t.Super is int s) sb.Append('^').Append(CanonRef(s, d));
            switch (t.Kind)
            {
                case CompKind.Func:
                    sb.Append("func(");
                    foreach (var p in t.Params) sb.Append(CanonType(p, d)).Append(',');
                    sb.Append("->");
                    foreach (var p in t.Results) sb.Append(CanonType(p, d)).Append(',');
                    sb.Append(')');
                    break;
                case CompKind.Struct:
                    sb.Append("struct(");
                    foreach (var f in t.Fields) sb.Append(f.Mutable ? "m" : "").Append(CanonType(f.Storage, d)).Append(',');
                    sb.Append(')');
                    break;
                case CompKind.Array:
                    sb.Append("array(").Append(t.Fields[0].Mutable ? "m" : "").Append(CanonType(t.Fields[0].Storage, d)).Append(')');
                    break;
            }
        }
        sb.Append(")#").Append(typeIndex - d.GroupStart);
        c = sb.ToString();
        _canon[typeIndex] = c;
        return c;
    }

    private string CanonRef(int t, TypeDef within) =>
        t >= within.GroupStart && t < within.GroupStart + within.GroupSize
            ? "@" + (t - within.GroupStart).ToString(CultureInfo.InvariantCulture)
            : "<" + Canon(t) + ">";

    private string CanonType(PType p, TypeDef within)
    {
        if (!p.IsRef) return p.Code.ToString("x2", CultureInfo.InvariantCulture);
        string n = p.Nullable ? "n" : "r";
        return p.Heap < 0 ? n + p.AbstractByte.ToString("x2", CultureInfo.InvariantCulture) : n + CanonRef((int)p.Heap, within);
    }

    public static string Signature(FuncType t)
    {
        var sb = new StringBuilder();
        foreach (var p in t.Params) sb.Append(TypeChar(p));
        sb.Append('_');
        foreach (var r in t.Results) sb.Append(TypeChar(r));
        return sb.ToString();
    }

    /// <summary>
    /// The fixed id of a signature that <c>TypeRegistry.Encode</c> gives at run time (the same
    /// encoding), or 0: a constant, so that call_indirect compares with an immediate instead of
    /// reading a static field (and, under NativeAOT, checking that the class is initialized).
    /// </summary>
    public static int TypeIdCode(string signature)
    {
        int sep = signature.IndexOf('_');
        if (sep < 0 || signature.Length - 1 > 8 || sep > 15 || signature.Length - 1 - sep > 3) return 0;
        int id = 1 << 30 | (signature.Length - 1 - sep) << 28 | sep << 24, shift = 0;
        foreach (char c in signature)
        {
            if (c == '_') continue;
            int code = "ilfdvrxe".IndexOf(c);
            if (code < 0) return 0;
            id |= code << shift;
            shift += 3;
        }
        return id;
    }

    private static char TypeChar(ValType t) => t switch
    {
        ValType.I32 => 'i',
        ValType.I64 => 'l',
        ValType.F32 => 'f',
        ValType.F64 => 'd',
        ValType.V128 => 'v',
        ValType.FuncRef => 'r',
        ValType.ExternRef => 'x',
        ValType.ExnRef => 'e',
        ValType.AnyRef => 'a',
        _ => '?',
    };

    public static string CsType(ValType t) => t switch
    {
        ValType.I32 => "int",
        ValType.I64 => "long",
        ValType.F32 => "float",
        ValType.F64 => "double",
        ValType.FuncRef or ValType.ExternRef or ValType.ExnRef or ValType.AnyRef => "object?",
        ValType.V128 => "Vector128<byte>",
        _ => throw new NotSupportedException($"value type {t} is not supported"),
    };

    public static string Zero(ValType t) => t switch
    {
        ValType.I32 => "0",
        ValType.I64 => "0L",
        ValType.F32 => "0f",
        ValType.F64 => "0d",
        ValType.V128 => "default",
        _ => "null",
    };

    public static string ReturnType(ValType[] results) => results.Length switch
    {
        0 => "void",
        1 => CsType(results[0]),
        _ => "(" + string.Join(", ", results.Select(CsType)) + ")",
    };

    public static string FunctionPointerType(FuncType t, string first)
    {
        var sb = new StringBuilder("delegate*<");
        sb.Append(first);
        foreach (var p in t.Params) sb.Append(", ").Append(CsType(p));
        sb.Append(", ").Append(ReturnType(t.Results)).Append('>');
        return sb.ToString();
    }

    private static readonly HashSet<string> s_keywords =
    [
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class", "const",
        "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event", "explicit", "extern",
        "false", "finally", "fixed", "float", "for", "foreach", "goto", "if", "implicit", "in", "int", "interface",
        "internal", "is", "lock", "long", "namespace", "new", "null", "object", "operator", "out", "override",
        "params", "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
        "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true", "try", "typeof",
        "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual", "void", "volatile", "while",
    ];

    public static string Sanitize(string name, bool allowKeyword = false)
    {
        var sb = new StringBuilder(name.Length + 1);
        foreach (char c in name)
            sb.Append(char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_');
        if (sb.Length == 0 || char.IsAsciiDigit(sb[0])) sb.Insert(0, '_');
        string s = sb.ToString();
        if (s_keywords.Contains(s)) s = allowKeyword ? s + "_" : "@" + s;
        return s;
    }

    public static string Pascal(string name)
    {
        var parts = name.Split(['_', '-', '.', ' ', '/', ':'], StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder();
        foreach (var p in parts)
        {
            var s = Sanitize(p, allowKeyword: true).TrimStart('_');
            if (s.Length == 0) continue;
            sb.Append(char.ToUpperInvariant(s[0])).Append(s, 1, s.Length - 1);
        }
        if (sb.Length == 0 || char.IsAsciiDigit(sb[0])) sb.Insert(0, '_');
        return sb.ToString();
    }

    private string UniqueMember(string name)
    {
        string s = name;
        while (s_reserved.Contains(s) || !_memberNames.Add(s)) s += "_";
        return s;
    }

    private static readonly HashSet<string> s_reserved =
    [
        "W", "Math", "MathF", "BitConverter", "BitOperations", "Table", "TableEntry", "FuncRef", "LinearMemory",
        "GlobalCell", "TypeRegistry", "TailCall", "Simd", "Vector128", "Atomics", "Tag", "WasmException", "WasmTrap", "StepBudget", "StackGuard", "IStackLimited", "Imports", "WasiImports", "WasiPosixImports", "WasiThreadsImports", "imports_", "__Fork", "Ref", "Refs", "InstanceInit", "GlobalWords", "SaveGlobals", "RestoreGlobals", "InstallDataSegments", "Unsafe", "System", "M", "Mem0", "Tab0",
    ];

    // ------------------------------------------------------------------ translation

    private sealed record ImportGroup(string Module, string Interface, string Field, string Property, List<(int Func, string Method)> Funcs);

    private const ulong LinearMemory64Max = 1UL << 48;

    private TranslationResult Run()
    {
        var m = Module;

        // Reserve member names that the class declares.
        for (int i = 0; i < m.TotalGlobalCount; i++) _memberNames.Add("G" + i);
        if (Options.StepBudget) foreach (var api in (string[])["Steps", "SetStepLimit", "Interrupt"]) _memberNames.Add(api);
        else if (Options.InterruptChecks) _memberNames.Add("Interrupt");
        for (int i = 0; i < m.TotalMemoryCount; i++) _memberNames.Add("Mem" + i);
        for (int i = 0; i < m.TotalTableCount; i++) _memberNames.Add("Tab" + i);
        for (int i = 0; i < m.Datas.Count; i++) _memberNames.Add("D" + i);
        for (int i = 0; i < m.TotalTagCount; i++) _memberNames.Add("Tag" + i);
        for (int i = 0; i < m.Elems.Count; i++) _memberNames.Add("E" + i);

        // Functions referenced from element segments and globals need FuncRefs.
        foreach (var e in m.Elems)
        {
            if (e.FuncIndices != null) foreach (var f in e.FuncIndices) { if (f >= 0) NeedRef(f); }
            else foreach (var x in e.Exprs!) ScanConstRefs(x);
        }
        foreach (var g in m.Globals) ScanConstRefs(g.Init);
        foreach (var t in m.Tables) if (t.Init != null) ScanConstRefs(t.Init);
        foreach (var x in EntryExports) NeedRef(x.Index);

        var result = new TranslationResult();
        AssignNestedClasses();

        // Function bodies, in parallel.
        if (Passes && Options.Inline) Inliner = new Opt.Inliner(m, Options.StepBudget && !Options.StepsAtLoopsOnly, TableCallSlots.Keys.Concat(Overrides.Keys).Concat(Gates.Keys), Options.InlineCalls);
        if (Passes) Returns = new Opt.Returns(m, TableCallSlots.Keys.Concat(Overrides.Keys).Concat(Gates.Keys));
        int n = m.Functions.Count;
        var bodies = new string[n];
        var uses = new HashSet<int>[n];
        var refs = new HashSet<int>[n];
        var callsOut = new bool[n];
        var errors = new ConcurrentBag<Exception>();
        Parallel.For(0, n, i =>
        {
            try
            {
                var fe = new FunctionEmitter(this, m.ImportedFuncCount + i);
                bodies[i] = fe.Emit();
                if (Overrides.TryGetValue(m.ImportedFuncCount + i, out var ovr))
                    bodies[i] = CsOverrides.Emit(this, m.ImportedFuncCount + i, ovr) + bodies[i];
                uses[i] = fe.Uses;
                refs[i] = fe.Refs;
                callsOut[i] = fe.CallsOut;
            }
            catch (Exception ex)
            {
                errors.Add(new InvalidOperationException($"function {m.ImportedFuncCount + i} ({FuncName(m.ImportedFuncCount + i)}): {ex.Message}", ex));
            }
        });
        if (!errors.IsEmpty) throw errors.First();

        var live = LiveFunctions(uses);
        for (int i = 0; i < n; i++)
        {
            if (!live[i]) { bodies[i] = ""; continue; }
            foreach (int f in refs[i]) NeedRef(f);
        }
        result.DeadFunctions = live.Count(x => !x);
        if (Options.StackChecks)
        {
            var check = StackChecked(uses, callsOut, live);
            string limit = SharedStack ? ClassName + ".__stackLimit" : "m.__stackLimit", span = SharedStack ? ClassName + ".__stackSpan" : "m.__stackSpan";
            string line = $"            byte __sp; if ((nuint)(&__sp) - {limit} > {span}) StackGuard.Enter(&__sp, ref {limit}, ref {span});\n";
            for (int i = 0; i < n; i++)
            {
                if (!live[i]) continue;
                if (check[i]) result.StackCheckedFunctions++;
                bodies[i] = bodies[i].Replace(FunctionEmitter.StackCheckMarker, check[i] ? line : "", StringComparison.Ordinal);
            }
        }

        // Tail calls name the callee's body method, known only now.
        for (int i = 0; i < n; i++)
        {
            if (!bodies[i].Contains(FunctionEmitter.TailEntryMarker, StringComparison.Ordinal)) continue;
            bodies[i] = System.Text.RegularExpressions.Regex.Replace(bodies[i], "\u0001TE([0-9]+)\u0001",
                x => TailEntry(int.Parse(x.Groups[1].Value, CultureInfo.InvariantCulture)));
        }

        int file = 0, open = -1;
        var cur = new StringBuilder();
        void Flush()
        {
            if (cur.Length == 0) return;
            if (open >= 0) cur.Append("}\n");
            open = -1;
            result.Sources[$"{ClassName}.Functions{file.ToString(CultureInfo.InvariantCulture)}.cs"] = FileHeader() + cur + "}\n";
            file++;
            cur.Clear();
        }
        for (int i = 0; i < n; i++)
        {
            if (bodies[i].Length == 0) continue;
            if (cur.Length > 0 && cur.Length + bodies[i].Length > Options.MaxFileChars) Flush();
            if (_nestedClass is { } parts && parts[i] != open)
            {
                // The bodies keep the indentation of members of the module's class.
                if (open >= 0) cur.Append("}\n\n");
                open = parts[i];
                cur.Append("internal static partial class ").Append(NestedClassName(open)).Append("\n{\n");
            }
            cur.Append(bodies[i]).Append('\n');
            bodies[i] = null!;
        }
        Flush();

        result.Sources[$"{ClassName}.cs"] = MainFile(result);
        if (Options.Wasi && WasiBinding.Emit(FileHeader(), ClassName, m, FuncRef, result.ImportedFunctions) is { } wasi)
            result.Sources[$"{ClassName}.Wasi.cs"] = wasi;
        return result;
    }

    /// <summary>
    /// The defined functions to translate, by defined index: every one when
    /// <see cref="TranslateOptions.KeepDeadFunctions"/>, else those the roots reach through direct
    /// calls and <c>ref.func</c>. The roots are the start function, the exports the class exposes,
    /// and every function a reference is taken to outside function bodies (element segments,
    /// globals): a <c>call_indirect</c> or <c>call_ref</c> may reach any of them.
    /// </summary>
    private bool[] LiveFunctions(HashSet<int>[] uses)
    {
        var m = Module;
        int n = m.Functions.Count, imported = m.ImportedFuncCount;
        var live = new bool[n];
        if (Options.KeepDeadFunctions)
        {
            Array.Fill(live, true);
            return live;
        }
        var work = new Stack<int>();
        void Add(int f)
        {
            int i = f - imported;
            if (i < 0 || i >= n || live[i]) return;
            live[i] = true;
            work.Push(i);
        }
        if (m.Start is int start) Add(start);
        foreach (var x in EntryExports) Add(x.Index);
        foreach (int f in _refs.Keys) Add(f);
        while (work.Count > 0)
            foreach (int f in uses[work.Pop()]) Add(f);
        return live;
    }

    /// <summary>
    /// Whether threads may run in one instance at once (a shared memory): the stack limit the
    /// checks read is then the thread's, not the instance's.
    /// </summary>
    private bool SharedStack => Module.Memories.Any(x => x.Shared) || Module.MemoryImports.Any(x => x.Memory!.Shared);

    /// <summary>
    /// Whether a function reference of another instance can be in a table or a value of this module:
    /// through a table others see, a global or a function type with a reference, or a host that
    /// sets the slots of <see cref="TranslateOptions.TableCalls"/>. A module without any of these
    /// (most C programs) calls only its own functions through its tables.
    /// </summary>
    internal bool ForeignReferences => _foreignReferences ??=
        Module.HasGcTypes || Module.TableImports.Count > 0 || Options.TableCalls.Count > 0
        || Module.Exports.Any(x => x.Kind == ExternalKind.Table || x.Kind == ExternalKind.Global && !IsNumber(Module.GlobalTypeOf(x.Index).Type))
        || Enumerable.Range(0, Module.GlobalImports.Count).Any(i => !IsNumber(Module.GlobalTypeOf(i).Type))
        || Module.Types.Any(t => !t.Params.All(IsNumber) || !t.Results.All(IsNumber));
    private bool? _foreignReferences;

    private static bool IsNumber(ValType t) => t is ValType.I32 or ValType.I64 or ValType.F32 or ValType.F64 or ValType.V128;

    /// <summary>The most calls in a row, each into a function without a stack check, that <see cref="StackChecked"/> leaves.</summary>
    internal const int MaxUncheckedCalls = 24;

    /// <summary>
    /// The live defined functions that start with a stack check: a set that every cycle of the
    /// call graph passes through, and that every path of more than <see cref="MaxUncheckedCalls"/>
    /// calls passes through, so that the stack used between two checks is bounded.
    /// </summary>
    /// <remarks>
    /// The graph has the direct calls (<paramref name="uses"/>, which also holds the references
    /// taken: more edges, never fewer), and one node more for the calls whose target is not
    /// known: every function that makes one (<paramref name="callsOut"/>: through a table, a
    /// reference or an import) has an edge to it, and it has an edge to every function a
    /// reference is taken to and every export. The functions that make such a call are in the
    /// set. The rest is chosen greedily: in each strongly connected component of what is left,
    /// the function with the most calls in and out, weighted by the square of its size (a check
    /// costs a large function less than a small one, and keeps small ones inlinable), until no
    /// cycle is left; then the middle of the longest path, until none is too long.
    /// The choice is deterministic.
    /// </remarks>
    private bool[] StackChecked(HashSet<int>[] uses, bool[] callsOut, bool[] live)
    {
        int n = uses.Length, imported = Module.ImportedFuncCount, unknown = n;
        var succ = new int[n + 1][];
        var targets = new SortedSet<int>();
        foreach (int f in _refs.Keys) if (f >= imported && f - imported < n && live[f - imported]) targets.Add(f - imported);
        succ[unknown] = [.. targets];
        var marked = new bool[n + 1];
        for (int i = 0; i < n; i++)
        {
            if (!live[i]) { succ[i] = []; continue; }
            var to = new SortedSet<int>();
            foreach (int f in uses[i])
            {
                int w = f - imported;
                if (w == i) marked[i] = true;
                else if (w >= 0 && w < n && live[w]) to.Add(w);
            }
            // A function that makes a call to an unknown target is checked: that breaks every
            // cycle through the unknown node, with fewer functions than choosing among them does.
            if (callsOut[i])
            {
                marked[i] = true;
                to.Add(unknown);
            }
            succ[i] = [.. to];
        }
        var size = new long[n + 1];
        for (int i = 0; i < n; i++) size[i] = Math.Max(1, Module.Functions[i].BodyEnd - Module.Functions[i].BodyStart);

        // Cycles: one function of each component at a time.
        var comp = new int[n + 1];
        var indeg = new int[n + 1];
        var outdeg = new int[n + 1];
        while (true)
        {
            var order = Components(succ, marked, live, comp);
            Array.Clear(indeg);
            Array.Clear(outdeg);
            var count = new Dictionary<int, int>();
            foreach (int v in order) count[comp[v]] = count.GetValueOrDefault(comp[v]) + 1;
            foreach (int v in order)
            {
                if (count[comp[v]] < 2) continue;
                foreach (int w in succ[v])
                {
                    if (marked[w] || comp[w] != comp[v]) continue;
                    outdeg[v]++;
                    indeg[w]++;
                }
            }
            var best = new Dictionary<int, int>();
            foreach (int v in order)
            {
                if (v == unknown || count[comp[v]] < 2) continue;
                if (!best.TryGetValue(comp[v], out int b) || Score(v) > Score(b) || Score(v) == Score(b) && v < b) best[comp[v]] = v;
            }
            if (best.Count == 0) break;
            foreach (int v in best.Values) marked[v] = true;
        }

        // Long paths: what is left has no cycle, and Components gives it callees first.
        var depth = new int[n + 1];
        var next = new int[n + 1];
        while (true)
        {
            var order = Components(succ, marked, live, comp);
            int deepest = -1;
            foreach (int v in order)
            {
                depth[v] = v == unknown ? 0 : 1;
                next[v] = -1;
                foreach (int w in succ[v])
                {
                    if (marked[w]) continue;
                    int d = depth[w] + (v == unknown ? 0 : 1);
                    if (d > depth[v]) { depth[v] = d; next[v] = w; }
                }
                if (deepest < 0 || depth[v] > depth[deepest] || depth[v] == depth[deepest] && v < deepest) deepest = v;
            }
            if (deepest < 0 || depth[deepest] <= MaxUncheckedCalls) break;
            int at = deepest;
            for (int steps = depth[deepest] / 2; steps > 0 || at == unknown;)
            {
                if (at != unknown) steps--;
                at = next[at];
            }
            marked[at] = true;
        }
        return marked[..n];

        double Score(int v) => (double)indeg[v] * outdeg[v] * size[v] * size[v];
    }

    /// <summary>
    /// Tarjan's strongly connected components of the graph without the marked nodes, without
    /// recursion: <paramref name="comp"/> gets each node's component, and the nodes are returned
    /// with every node after those it has an edge to in another component.
    /// </summary>
    private static List<int> Components(int[][] succ, bool[] marked, bool[] live, int[] comp)
    {
        int n = succ.Length, counter = 0, comps = 0;
        var index = new int[n];
        var low = new int[n];
        var onStack = new bool[n];
        Array.Fill(index, -1);
        var order = new List<int>(n);
        var stack = new Stack<int>();
        var work = new Stack<(int Node, int Edge)>();
        for (int root = 0; root < n; root++)
        {
            if (marked[root] || index[root] >= 0 || root < live.Length && !live[root]) continue;
            Visit(root);
            while (work.Count > 0)
            {
                var (v, e) = work.Pop();
                bool descended = false;
                for (; e < succ[v].Length; e++)
                {
                    int w = succ[v][e];
                    if (marked[w]) continue;
                    if (index[w] < 0)
                    {
                        work.Push((v, e));
                        Visit(w);
                        descended = true;
                        break;
                    }
                    if (onStack[w]) low[v] = Math.Min(low[v], index[w]);
                }
                if (descended) continue;
                if (work.Count > 0) low[work.Peek().Node] = Math.Min(low[work.Peek().Node], low[v]);
                if (low[v] != index[v]) continue;
                int x;
                do
                {
                    x = stack.Pop();
                    onStack[x] = false;
                    comp[x] = comps;
                    order.Add(x);
                } while (x != v);
                comps++;
            }
        }
        return order;

        void Visit(int v)
        {
            index[v] = low[v] = counter++;
            stack.Push(v);
            onStack[v] = true;
            work.Push((v, 0));
        }
    }

    /// <summary>The function exports the class exposes (<see cref="TranslateOptions.EntryExports"/>).</summary>
    private IReadOnlyList<Export> EntryExports => _entryExports ??= SelectEntryExports();
    private IReadOnlyList<Export>? _entryExports;

    private List<Export> SelectEntryExports()
    {
        var funcs = Module.Exports.Where(x => x.Kind == ExternalKind.Func).ToList();
        if (Options.EntryExports is not { } names) return funcs;
        foreach (var name in names)
            if (!funcs.Any(x => x.Name == name))
                throw new WasmFormatException($"entry exports: no exported function named {name}");
        return [.. funcs.Where(x => names.Contains(x.Name))];
    }

    private void ScanConstRefs(ConstExpr e)
    {
        var r = new WasmReader(e.Code);
        while (!r.AtEnd)
        {
            byte op = r.ReadByte();
            if (op == 0xD2) NeedRef((int)r.ReadU32());
            else if (op == 0x0B) break;
            else FunctionEmitter.SkipImmediates(op, ref r);
        }
    }

    /// <param name="first">The declaration that carries the class's attributes. The code reads no
    /// local it has not written (C# sees to that), so the methods need no zeroed frame.</param>
    private string FileHeader(bool first = false) =>
        "// <auto-generated>\n// Generated by wasm2cs. Do not edit.\n// </auto-generated>\n" +
        "#pragma warning disable\n" +
        "using System;\nusing System.Numerics;\nusing System.Runtime.Intrinsics;\nusing Wasm2Cs.Runtime;\n\n" +
        $"namespace {Options.Namespace};\n\n" +
        (first ? "[System.Runtime.CompilerServices.SkipLocalsInit]\n" : "") +
        $"{Visibility} sealed unsafe partial class {ClassName}{(first && Options.StackChecks && !SharedStack ? " : IStackLimited" : "")}\n{{\n";

    private string Visibility => Options.Public ? "public" : "internal";

    /// <summary>Renders a constant expression as a C# expression (inside the constructor: <c>m</c> is <c>this</c>).</summary>
    private string ConstExprCs(ConstExpr e, ValType type)
    {
        var stack = new Stack<string>();
        var r = new WasmReader(e.Code);
        while (true)
        {
            byte op = r.ReadByte();
            switch (op)
            {
                case 0x0B:
                    if (stack.Count != 1) throw new WasmFormatException("type mismatch in constant expression");
                    return stack.Pop();
                case 0x41: stack.Push("unchecked((int)" + r.ReadS32().ToString(CultureInfo.InvariantCulture) + ")"); break;
                case 0x42: stack.Push("unchecked((long)" + r.ReadS64().ToString(CultureInfo.InvariantCulture) + "L)"); break;
                case 0x43: stack.Push(FunctionEmitter.F32Literal(r.ReadFixedU32())); break;
                case 0x44: stack.Push(FunctionEmitter.F64Literal(r.ReadFixedU64())); break;
                case 0xFD:
                    {
                        if (r.ReadU32() != 12) throw new NotSupportedException("constant expression SIMD opcode");
                        var b = r.ReadBytes(16);
                        stack.Push("Simd.Const(0x" + BitConverter.ToUInt64(b[..8]).ToString("X16", CultureInfo.InvariantCulture) + "UL, 0x"
                            + BitConverter.ToUInt64(b[8..]).ToString("X16", CultureInfo.InvariantCulture) + "UL)");
                        break;
                    }
                case 0x23:
                    {
                        int g = (int)r.ReadU32();
                        stack.Push(GlobalRef(g).Replace("m.", "this."));
                        break;
                    }
                case 0xD0: r.ReadHeapType(); stack.Push("null"); break;
                case 0xFB:
                    {
                        uint sub = r.ReadU32();
                        switch (sub)
                        {
                            case 0: case 1:
                                {
                                    int t = (int)r.ReadU32();
                                    var d = Module.TypeDefs[t];
                                    string[]? vals = null;
                                    if (sub == 0)
                                    {
                                        vals = new string[d.Fields.Length];
                                        for (int i = vals.Length - 1; i >= 0; i--) vals[i] = stack.Pop();
                                    }
                                    stack.Push(FunctionEmitter.NewStructCs(this, d, t, vals));
                                    break;
                                }
                            case 6: case 7:
                                {
                                    int t = (int)r.ReadU32();
                                    var p = Module.TypeDefs[t].Fields[0].Storage;
                                    string n = stack.Pop();
                                    string cs = FunctionEmitter.StorageCs(p);
                                    stack.Push(sub == 6
                                        ? $"Gc.New<{cs}>({TypeIdFieldOf(t)}, {FunctionEmitter.ToStorage(p, stack.Pop())}, {n})"
                                        : $"Gc.NewDefault<{cs}>({TypeIdFieldOf(t)}, {n})");
                                    break;
                                }
                            case 8:
                                {
                                    int t = (int)r.ReadU32();
                                    int k = (int)r.ReadU32();
                                    var p = Module.TypeDefs[t].Fields[0].Storage;
                                    var vals = new string[k];
                                    for (int i = k - 1; i >= 0; i--) vals[i] = FunctionEmitter.ToStorage(p, stack.Pop());
                                    string cs = FunctionEmitter.StorageCs(p);
                                    stack.Push($"new GcArray<{cs}>({TypeIdFieldOf(t)}, new {cs}[] {{ {string.Join(", ", vals)} }})");
                                    break;
                                }
                            case 26: case 27: break; // the same object
                            case 28: stack.Push($"Gc.RefI31({stack.Pop()})"); break;
                            default: throw new NotSupportedException($"constant expression opcode 0xfb {sub}");
                        }
                        break;
                    }
                case 0xD2: stack.Push("this.Ref(" + r.ReadU32().ToString(CultureInfo.InvariantCulture) + ")"); break;
                case 0x6A: case 0x7C: { var b = stack.Pop(); var a = stack.Pop(); stack.Push($"unchecked({a} + {b})"); break; }
                case 0x6B: case 0x7D: { var b = stack.Pop(); var a = stack.Pop(); stack.Push($"unchecked({a} - {b})"); break; }
                case 0x6C: case 0x7E: { var b = stack.Pop(); var a = stack.Pop(); stack.Push($"unchecked({a} * {b})"); break; }
                default: throw new NotSupportedException($"constant expression opcode 0x{op:x2}");
            }
        }
    }

    private string MainFile(TranslationResult result)
    {
        var m = Module;
        var sb = new StringBuilder();
        sb.Append(FileHeader(first: true));
        string C = ClassName;

        // ---- imports ----
        var groups = new List<ImportGroup>();
        var byModule = new Dictionary<string, ImportGroup>(StringComparer.Ordinal);
        var ifaceNames = new HashSet<string>(StringComparer.Ordinal);
        for (int f = 0; f < m.ImportedFuncCount; f++)
        {
            var imp = m.FuncImports[f];
            if (!byModule.TryGetValue(imp.Module, out var g))
            {
                string baseName = Pascal(imp.Module);
                string iface = "I" + baseName;
                while (!ifaceNames.Add(iface)) iface += "_";
                g = new ImportGroup(imp.Module, iface, "imp_" + iface[1..], UniqueProp(baseName), []);
                byModule[imp.Module] = g;
                groups.Add(g);
            }
            string method = Sanitize(imp.Name);
            while (g.Funcs.Any(x => x.Method == method)) method += "_";
            g.Funcs.Add((f, method));
            int fti = m.FuncTypeIndexOf(f);
            result.ImportedFunctions.Add(new ImportedFunction(imp.Module, imp.Name, g.Interface, g.Property, method, m.FuncTypeOf(f),
                m.TypeDefs[fti].IsGc ? Canon(fti) : Signature(m.Types[fti])));
        }

        sb.Append("    // ---------------------------------------------------------------- imports\n\n");
        foreach (var g in groups)
        {
            sb.Append($"    /// <summary>Functions the module imports from \"{Escape(g.Module)}\".</summary>\n");
            sb.Append($"    public interface {g.Interface}\n    {{\n");
            foreach (var (f, method) in g.Funcs)
            {
                var t = m.FuncTypeOf(f);
                sb.Append($"        /// <summary>\"{Escape(m.FuncImports[f].Name)}\"</summary>\n");
                sb.Append("        ").Append(ReturnType(t.Results)).Append(' ').Append(method).Append('(').Append(C).Append(" m");
                for (int i = 0; i < t.Params.Length; i++) sb.Append(", ").Append(CsType(t.Params[i])).Append(" p").Append(i);
                sb.Append(");\n");
            }
            sb.Append("    }\n\n");
        }

        // The Imports class.
        sb.Append("    /// <summary>Everything the module imports.</summary>\n");
        sb.Append("    public sealed class Imports\n    {\n");
        foreach (var g in groups)
            sb.Append($"        public {g.Interface}? {g.Property} {{ get; init; }}\n");
        var otherImports = new List<(Import Imp, string Prop, int Index)>();
        int mi = 0, ti = 0, gi = 0, xi = 0;
        foreach (var imp in m.Imports)
        {
            switch (imp.Kind)
            {
                case ExternalKind.Memory:
                    {
                        string p = UniqueProp(Pascal(imp.Module) + "_" + Pascal(imp.Name));
                        sb.Append($"        /// <summary>Memory \"{Escape(imp.Module)}\".\"{Escape(imp.Name)}\".</summary>\n");
                        sb.Append($"        public LinearMemory? {p} {{ get; init; }}\n");
                        otherImports.Add((imp, p, mi++));
                        result.ImportedValues.Add(new ImportedValue(imp.Module, imp.Name, imp.Kind, p, null));
                        break;
                    }
                case ExternalKind.Table:
                    {
                        string p = UniqueProp(Pascal(imp.Module) + "_" + Pascal(imp.Name));
                        sb.Append($"        public Table? {p} {{ get; init; }}\n");
                        otherImports.Add((imp, p, ti++));
                        result.ImportedValues.Add(new ImportedValue(imp.Module, imp.Name, imp.Kind, p, null));
                        break;
                    }
                case ExternalKind.Global:
                    {
                        string p = UniqueProp(Pascal(imp.Module) + "_" + Pascal(imp.Name));
                        sb.Append($"        public GlobalCell<{CsType(imp.Global!.Type)}>? {p} {{ get; init; }}\n");
                        otherImports.Add((imp, p, gi++));
                        result.ImportedValues.Add(new ImportedValue(imp.Module, imp.Name, imp.Kind, p, imp.Global.Type));
                        break;
                    }
                case ExternalKind.Tag:
                    {
                        string p = UniqueProp(Pascal(imp.Module) + "_" + Pascal(imp.Name));
                        sb.Append($"        /// <summary>Tag \"{Escape(imp.Module)}\".\"{Escape(imp.Name)}\".</summary>\n");
                        sb.Append($"        public Tag? {p} {{ get; init; }}\n");
                        otherImports.Add((imp, p, xi++));
                        result.ImportedValues.Add(new ImportedValue(imp.Module, imp.Name, imp.Kind, p, null));
                        break;
                    }
            }
        }
        if (m.Memories.Count > 0)
        {
            _reserveProp = UniqueProp("MemoryReservePages");
            sb.Append("\n        /// <summary>\n");
            sb.Append("        /// Pages of address space each memory the module defines reserves (null: <see cref=\"LinearMemory\"/>'s\n");
            sb.Append("        /// default); the memory never grows past them. A memory64 memory's accesses are compared with its\n");
            sb.Append("        /// reservation, so this is each instance's own limit: an instance that needs little memory reserves\n");
            sb.Append("        /// little address space.\n");
            sb.Append("        /// </summary>\n");
            sb.Append($"        public ulong? {_reserveProp} {{ get; init; }}\n");
        }
        if (CanFork)
        {
            // The imports of a fork (proc_fork): the WASI bindings of the child's process, its
            // own copy of each imported memory, and the rest as they are.
            sb.Append("\n        /// <summary>The imports of a fork whose process is <paramref name=\"wasi\"/>.</summary>\n");
            sb.Append("        internal Imports __Fork(global::Wasm2Cs.Wasi.WasiPreview1 wasi) => new()\n        {\n");
            foreach (var g in groups)
            {
                string v = g.Module switch
                {
                    WasiBinding.ModuleName => $"{g.Property} is null ? null : new {WasiBinding.ClassName}(wasi)",
                    WasiBinding.PosixModule => $"{g.Property} is null ? null : new {WasiBinding.PosixClassName}(wasi)",
                    WasiBinding.ThreadsModule => $"{g.Property} is null ? null : new {WasiBinding.ThreadsClassName}(new global::Wasm2Cs.Wasi.WasiThreads(wasi))",
                    _ => g.Property,
                };
                sb.Append($"            {g.Property} = {v},\n");
            }
            foreach (var (imp, p, _) in otherImports)
                sb.Append(imp.Kind == ExternalKind.Memory ? $"            {p} = {p}?.Fork(),\n" : $"            {p} = {p},\n");
            if (_reserveProp != null) sb.Append($"            {_reserveProp} = {_reserveProp},\n");
            sb.Append("        };\n");
        }
        sb.Append("    }\n\n");

        // ---- fields ----
        sb.Append("    // ---------------------------------------------------------------- state\n\n");
        foreach (var g in groups) sb.Append($"    internal readonly {g.Interface} {g.Field};\n");
        for (int i = 0; i < m.TotalMemoryCount; i++) sb.Append($"    internal readonly LinearMemory Mem{i};\n");
        for (int i = 0; i < m.TotalTableCount; i++) sb.Append($"    internal readonly Table Tab{i};\n");
        for (int i = 0; i < m.TotalGlobalCount; i++)
        {
            var gt = m.GlobalTypeOf(i);
            if (IsCellGlobal(i)) sb.Append($"    internal readonly GlobalCell<{CsType(gt.Type)}> G{i};\n");
            else sb.Append($"    internal {CsType(gt.Type)} G{i};\n");
        }
        for (int i = 0; i < m.TotalTagCount; i++) sb.Append($"    internal readonly Tag Tag{i};\n");
        for (int i = 0; i < m.Datas.Count; i++) if (HasDataField(i)) sb.Append($"    internal ReadOnlyMemory<byte> D{i};\n");
        for (int i = 0; i < m.Elems.Count; i++) sb.Append($"    internal object?[]? E{i};\n");
        sb.Append($"    private readonly FuncRef?[] _refs = new FuncRef?[{m.TotalFuncCount}];\n\n");
        if (Options.StackChecks)
        {
            // What the stack checks compare the stack pointer with: StackGuard.Enter sets them to
            // the limit of the thread that runs the code, whenever the pointer is outside them.
            sb.Append(SharedStack ? "    [ThreadStatic] internal static nuint __stackLimit;\n    [ThreadStatic] internal static nuint __stackSpan;\n\n"
                : "    internal nuint __stackLimit, __stackSpan;\n    void IStackLimited.ForgetStackLimit() => __stackLimit = __stackSpan = 0;\n\n");
        }
        if (Options.StepBudget)
        {
            sb.Append("    // ---------------------------------------------------------------- step budget\n\n");
            sb.Append("    internal long __stepsLeft;\n");
            sb.Append("    internal readonly StepBudget __steps = new();\n\n");
            sb.Append("    /// <summary>The steps the code has taken: one per function entry and per pass through a loop header.</summary>\n");
            sb.Append("    public ulong Steps => __steps.Steps(__stepsLeft);\n\n");
            sb.Append("    /// <summary>Has the code trap with \"step limit reached\" once it has taken <paramref name=\"n\"/> more steps; 0 removes the limit.</summary>\n");
            sb.Append("    public void SetStepLimit(ulong n) => __steps.SetLimit(n, ref __stepsLeft);\n\n");
            sb.Append("    /// <summary>Has the code trap with \"interrupted\" within the next 65536 steps it takes. Callable from any thread.</summary>\n");
            sb.Append("    public void Interrupt() => __steps.Interrupt();\n\n");
            sb.Append("    /// <summary>The step budget itself, for <see cref=\"StepBudget.SliceEnd\"/>.</summary>\n");
            sb.Append("    public StepBudget StepBudget => __steps;\n\n");
        }
        else if (Options.InterruptChecks)
        {
            sb.Append("    // ---------------------------------------------------------------- interrupt checks\n\n");
            sb.Append("    internal readonly StepBudget __steps = new();\n\n");
            sb.Append("    /// <summary>Has the code trap with \"interrupted\" at the next loop header it reaches (or in a wait). Callable from any thread.</summary>\n");
            sb.Append("    public void Interrupt() => __steps.Interrupt();\n\n");
        }
        if (Options.Wasi) sb.Append("    /// <summary>The imports the instance was made with, for the instances of more threads (wasi-threads).</summary>\n    internal readonly Imports imports_;\n\n");

        // ---- constructor ----
        sb.Append("    /// <summary>Instantiates the module: initializes globals, tables and memories and runs the start function.</summary>\n");
        if (Options.Wasi)
        {
            // wasi-threads: a thread's instance shares the shared memories the module defines.
            sb.Append($"    public {C}(Imports imports) : this(imports, null, InstanceInit.Full)\n    {{\n    }}\n\n");
            sb.Append(ResumeCtorDoc);
            sb.Append($"    public {C}(Imports imports, InstanceInit init) : this(imports, null, init)\n    {{\n    }}\n\n");
            sb.Append("    /// <summary>An instance that uses the shared memories of <paramref name=\"shareMemoriesOf\"/> in place of the ones the module defines (wasi-threads).</summary>\n");
            sb.Append($"    internal {C}(Imports imports, {C}? shareMemoriesOf, InstanceInit init = InstanceInit.Full, {C}? forkOf = null)\n    {{\n");
        }
        else
        {
            sb.Append($"    public {C}(Imports imports) : this(imports, InstanceInit.Full)\n    {{\n    }}\n\n");
            sb.Append(ResumeCtorDoc);
            sb.Append($"    public {C}(Imports imports, InstanceInit init)\n    {{\n");
        }
        sb.Append("        ArgumentNullException.ThrowIfNull(imports);\n");
        if (Options.Wasi) sb.Append("        imports_ = imports;\n");
        foreach (var g in groups)
            sb.Append($"        {g.Field} = imports.{g.Property} ?? throw new ArgumentException(\"missing import module \\\"{Escape(g.Module)}\\\"\", nameof(imports));\n");
        foreach (var (imp, prop, idx) in otherImports)
        {
            switch (imp.Kind)
            {
                case ExternalKind.Memory:
                    sb.Append($"        Mem{idx} = imports.{prop} ?? throw new ArgumentException(\"missing memory import {Escape(imp.Module)}.{Escape(imp.Name)}\", nameof(imports));\n");
                    if (!Options.BoundsChecks)
                        sb.Append($"        if (!Mem{idx}.Guarded) throw new ArgumentException(\"the module was translated without bounds checks and needs a guarded LinearMemory\", nameof(imports));\n");
                    sb.Append($"        if (Mem{idx}.Pages < {imp.Memory!.Min}UL || Mem{idx}.MaxPages > {imp.Memory.Max ?? (imp.Memory.Is64 ? LinearMemory64Max : 65536)}UL || Mem{idx}.Is64 != {imp.Memory.Is64.ToString().ToLowerInvariant()} || Mem{idx}.Shared != {imp.Memory.Shared.ToString().ToLowerInvariant()}) throw new ArgumentException(\"incompatible memory import {Escape(imp.Module)}.{Escape(imp.Name)}\", nameof(imports));\n");
                    break;
                case ExternalKind.Table:
                    sb.Append($"        Tab{idx} = imports.{prop} ?? throw new ArgumentException(\"missing table import {Escape(imp.Module)}.{Escape(imp.Name)}\", nameof(imports));\n");
                    sb.Append($"        if (Tab{idx}.Size < {imp.Table!.Limits.Min}U || Tab{idx}.Max > {Math.Min(imp.Table.Limits.Max ?? uint.MaxValue, uint.MaxValue)}U) throw new ArgumentException(\"incompatible table import {Escape(imp.Module)}.{Escape(imp.Name)}\", nameof(imports));\n");
                    break;
                case ExternalKind.Global:
                    sb.Append($"        G{idx} = imports.{prop} ?? throw new ArgumentException(\"missing global import {Escape(imp.Module)}.{Escape(imp.Name)}\", nameof(imports));\n");
                    break;
                case ExternalKind.Tag:
                    sb.Append($"        Tag{idx} = imports.{prop} ?? throw new ArgumentException(\"missing tag import {Escape(imp.Module)}.{Escape(imp.Name)}\", nameof(imports));\n");
                    sb.Append($"        if (Tag{idx}.TypeId != {TypeIdField(m.TagTypeOf(idx))}) throw new ArgumentException(\"incompatible tag import {Escape(imp.Module)}.{Escape(imp.Name)}\", nameof(imports));\n");
                    break;
            }
        }
        for (int i = 0; i < m.Memories.Count; i++)
        {
            var l = m.Memories[i];
            int memIdx = m.ImportedMemoryCount + i;
            string share = Options.Wasi && l.Shared ? $"shareMemoriesOf?.Mem{memIdx} ?? " : "";
            if (CanFork) share = $"forkOf?.Mem{memIdx}.Fork() ?? " + share;
            sb.Append($"        Mem{memIdx} = {share}new LinearMemory({l.Min}UL, {(l.Max.HasValue ? l.Max + "UL" : "null")}, reservePages: imports.{_reserveProp}, guarded: {(!Options.BoundsChecks).ToString().ToLowerInvariant()}, shared: {l.Shared.ToString().ToLowerInvariant()}{(l.Is64 ? ", is64: true" : "")});\n");
        }
        for (int i = m.ImportedTagCount; i < m.TotalTagCount; i++)
            sb.Append($"        Tag{i} = new Tag({TypeIdField(m.TagTypeOf(i))});\n");
        for (int i = 0; i < m.Tables.Count; i++)
        {
            var t = m.Tables[i];
            sb.Append($"        Tab{m.ImportedTableCount + i} = new Table({Math.Min(t.Limits.Min, uint.MaxValue)}U, {(t.Limits.Max.HasValue ? (t.Limits.Max > uint.MaxValue ? t.Limits.Max + "UL" : t.Limits.Max + "U") : "null")}, {(t.ElemType == ValType.FuncRef).ToString().ToLowerInvariant()});\n");
            if (t.Init != null && t.Limits.Min > 0)
                sb.Append($"        Tab{m.ImportedTableCount + i}.Fill(0, {ConstExprCs(t.Init, t.ElemType)}, {t.Limits.Min}U);\n");
        }
        for (int i = 0; i < m.Globals.Count; i++)
        {
            int gi2 = m.ImportedGlobalCount + i;
            string init = ConstExprCs(m.Globals[i].Init, m.Globals[i].Type.Type);
            if (IsCellGlobal(gi2)) init = $"new GlobalCell<{CsType(m.Globals[i].Type.Type)}>({init})";
            sb.Append($"        G{gi2} = {init};\n");
        }
        // Segments.
        bool hasData = m.Datas.Count > 0;
        // A resumed instance writes no active segment: it reads the blob only for passive ones.
        if (hasData) sb.Append(m.Datas.Any(d => d.Mode != SegmentMode.Active)
            ? "        byte[] data = __Data();\n"
            : "        byte[] data = init == InstanceInit.Full ? __Data() : null!;\n");
        for (int i = 0; i < m.Elems.Count; i++)
        {
            var e = m.Elems[i];
            string items = ElemItems(e);
            switch (e.Mode)
            {
                case SegmentMode.Active when e.FuncIndices is { Length: > 0 }:
                    // Functions: each entry's reference is made when it is first called or read.
                    sb.Append($"        Tab{e.Table}.InitLazy(unchecked((uint)({ConstExprCs(e.Offset!, ValType.I32)})), {FuncIndexList(e.FuncIndices)}, Ref);\n");
                    break;
                case SegmentMode.Active:
                    sb.Append($"        W.TableInitActive(Tab{e.Table}, unchecked((uint)({ConstExprCs(e.Offset!, ValType.I32)})), {items});\n");
                    break;
                case SegmentMode.Passive:
                    sb.Append($"        E{i} = {items};\n");
                    break;
            }
        }
        var blob = new MemoryStream();
        var segOffsets = new int[m.Datas.Count];
        for (int i = 0; i < m.Datas.Count; i++)
        {
            var d = m.Datas[i];
            segOffsets[i] = (int)blob.Length;
            blob.Write(m.Bytes, d.DataStart, d.DataLength);
        }
        for (int i = 0; i < m.Datas.Count; i++)
        {
            var d = m.Datas[i];
            string span = $"data.AsSpan({segOffsets[i]}, {d.DataLength})";
            if (ActiveRun(i, d.Memory) is int end)
            {
                sb.Append("        if (init == InstanceInit.Full) ");
                AppendActiveRun(sb, $"Mem{d.Memory}", i, end, segOffsets);
                i = end - 1;
            }
            else if (d.Mode == SegmentMode.Active)
                sb.Append("        if (init == InstanceInit.Full) ").Append(m.MemoryOf(d.Memory).Is64
                    ? $"W.InitActive(Mem{d.Memory}, unchecked((ulong)({ConstExprCs(d.Offset!, ValType.I64)})), {span});\n"
                    : $"W.InitActive(Mem{d.Memory}, unchecked((uint)({ConstExprCs(d.Offset!, ValType.I32)})), {span});\n");
            else
                sb.Append($"        D{i} = data.AsMemory({segOffsets[i]}, {d.DataLength});\n");
        }
        if (CanFork && Enumerable.Range(0, m.Datas.Count).Any(HasDataField))
        {
            // A fork has the data segments its parent has not dropped.
            sb.Append("        if (forkOf != null)\n        {\n");
            for (int i = 0; i < m.Datas.Count; i++) if (HasDataField(i)) sb.Append($"            D{i} = forkOf.D{i};\n");
            sb.Append("        }\n");
        }
        if (m.Start is int start)
            sb.Append($"        if (init != InstanceInit.Resume) {FuncRef(start)}(this);\n");
        sb.Append("    }\n\n");
        if (CanFork)
        {
            sb.Append("    /// <summary>A fork of this instance (proc_fork): its memories copied (copy-on-write on Linux), its globals, imports bound to <paramref name=\"wasi\"/>.</summary>\n");
            sb.Append($"    internal {C} __Fork(global::Wasm2Cs.Wasi.WasiPreview1 wasi)\n    {{\n");
            sb.Append($"        var child = new {C}(imports_.__Fork(wasi), null, InstanceInit.Resume, this);\n");
            sb.Append("        child.RestoreGlobals(SaveGlobals());\n");
            sb.Append("        return child;\n    }\n\n");
        }
        EmitSavedState(sb, segOffsets);
        EmitTableCallSlots(sb);

        // ---- data ----
        if (hasData)
        {
            var bytes = blob.ToArray();
            // The segments' bytes, one blob: instances made at the same time share it (passive
            // segments are slices of it), and it goes once no instance holds a segment of it.
            sb.Append("    private static readonly WeakReference<byte[]?> __data = new(null);\n\n");
            sb.Append("    private static byte[] __Data()\n    {\n");
            sb.Append("        lock (__data)\n        {\n");
            sb.Append("            if (__data.TryGetTarget(out var cached) && cached != null) return cached;\n");
            sb.Append("            var b = __LoadData();\n            __data.SetTarget(b);\n            return b;\n        }\n    }\n\n");
            if (Options.DataMode is DataMode.Resource or DataMode.CompressedResource)
            {
                bool deflate = Options.DataMode == DataMode.CompressedResource;
                string res = deflate ? $"{C}.data.deflate" : $"{C}.data.bin";
                if (deflate)
                {
                    var z = new MemoryStream();
                    using (var ds = new System.IO.Compression.DeflateStream(z, System.IO.Compression.CompressionLevel.SmallestSize, leaveOpen: true))
                        ds.Write(bytes);
                    result.Binaries[res] = z.ToArray();
                }
                else result.Binaries[res] = bytes;
                sb.Append($"    private static byte[] __LoadData()\n    {{\n");
                sb.Append($"        using var s = typeof({C}).Assembly.GetManifestResourceStream(\"{res}\") ?? throw new InvalidOperationException(\"embedded resource {res} is missing\");\n");
                if (deflate)
                {
                    sb.Append($"        using var z = new System.IO.Compression.DeflateStream(s, System.IO.Compression.CompressionMode.Decompress);\n");
                    sb.Append($"        var b = new byte[{bytes.Length}];\n        z.ReadExactly(b);\n        return b;\n    }}\n\n");
                }
                else sb.Append("        var b = new byte[s.Length];\n        s.ReadExactly(b);\n        return b;\n    }\n\n");
            }
            else
            {
                sb.Append("    private static byte[] __LoadData() => Convert.FromBase64String(\n");
                string b64 = Convert.ToBase64String(bytes);
                const int chunk = 4096;
                for (int i = 0; i < b64.Length; i += chunk)
                {
                    sb.Append("        \"").Append(b64, i, Math.Min(chunk, b64.Length - i)).Append('"');
                    sb.Append(i + chunk < b64.Length ? " +\n" : ");\n\n");
                }
                if (b64.Length == 0) sb.Append("        \"\");\n\n");
            }
        }

        // ---- function references ----
        sb.Append("    /// <summary>The reference to function <paramref name=\"index\"/>.</summary>\n");
        sb.Append("    internal FuncRef Ref(int index) => _refs[index] ??= MakeRef(index);\n\n");
        if (m.Elems.Any(e => e.FuncIndices is { Length: > 0 }))
        {
            // An element segment's function indices are constant data (a span over the assembly's
            // image), not one call per entry in the constructor: a kernel's table has thousands.
            sb.Append("    /// <summary>The references to functions <paramref name=\"indices\"/> (-1: null).</summary>\n");
            sb.Append("    private object?[] Refs(ReadOnlySpan<int> indices)\n    {\n");
            sb.Append("        var items = new object?[indices.Length];\n");
            sb.Append("        for (int i = 0; i < items.Length; i++) if (indices[i] >= 0) items[i] = Ref(indices[i]);\n");
            sb.Append("        return items;\n    }\n\n");
        }
        // One switch over every referenced function makes one method of a megabyte and more of
        // native code for a kernel (thousands of cases), and NativeAOT on arm64 miscompiles a
        // method that large: its jump table's address comes out wrong. The cases are split into
        // methods of RefChunk indices each, behind a switch on the chunk.
        var refChunks = _refs.Keys.Order().GroupBy(f => f / RefChunk).ToList();
        sb.Append("    private FuncRef MakeRef(int index)\n    {\n        switch (index / " + RefChunk + ")\n        {\n");
        foreach (var g in refChunks)
            sb.Append($"            case {g.Key}: return MakeRef{g.Key}(index);\n");
        sb.Append("            default: throw new InvalidOperationException(\"function \" + index + \" has no reference\");\n");
        sb.Append("        }\n    }\n\n");
        foreach (var g in refChunks)
        {
            sb.Append($"    private FuncRef MakeRef{g.Key}(int index)\n    {{\n        switch (index)\n        {{\n");
            foreach (int f in g)
            {
                var t = m.FuncTypeOf(f);
                string fp = FunctionPointerType(t, C);
                string name = m.FunctionNames.TryGetValue(f, out var nm) ? nm : (f < m.ImportedFuncCount ? m.FuncImports[f].Module + "." + m.FuncImports[f].Name : "f" + f);
                string tail = TailFuncs.ContainsKey(f) ? $", (nint)({fp})&{TailEntry(f)}" : "";
                sb.Append($"            case {f}: return new FuncRef((nint)({fp})&{FuncRef(f)}, this, {TypeIdFieldOf(m.FuncTypeIndexOf(f))}, \"{Escape(name)}\"{tail});\n");
            }
            sb.Append("            default: throw new InvalidOperationException(\"function \" + index + \" has no reference\");\n");
            sb.Append("        }\n    }\n\n");
        }

        // ---- tail call thunks ----
        foreach (var (sig, t) in _tailThunks.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            string ret = ReturnType(t.Results);
            sb.Append($"    internal static {ret} TT_{sig}()\n    {{\n");
            var args = new StringBuilder("inst!");
            for (int i = 0; i < t.Params.Length; i++)
            {
                string ix = i.ToString(CultureInfo.InvariantCulture);
                args.Append(", ").Append(t.Params[i] switch
                {
                    ValType.I32 => $"(int)a[{ix}]",
                    ValType.I64 => $"a[{ix}]",
                    ValType.F32 => $"BitConverter.Int32BitsToSingle((int)a[{ix}])",
                    ValType.F64 => $"BitConverter.Int64BitsToDouble(a[{ix}])",
                    ValType.V128 => $"(Vector128<byte>)o[{ix}]!",
                    _ => $"o[{ix}]",
                });
            }
            if (t.Params.Any(p => p is ValType.I32 or ValType.I64 or ValType.F32 or ValType.F64)) sb.Append("        var a = TailCall.IntArgs;\n");
            if (t.Params.Any(p => p is not (ValType.I32 or ValType.I64 or ValType.F32 or ValType.F64))) sb.Append("        var o = TailCall.RefArgs;\n");
            sb.Append("        var inst = TailCall.Instance;\n        TailCall.Instance = null;\n");
            sb.Append("        ").Append(t.Results.Length == 0 ? "" : "return ").Append($"(({FunctionPointerType(t, "object")})TailCall.Fn)({args});\n    }}\n\n");
        }

        // ---- import wrappers ----
        foreach (var g in groups)
        {
            foreach (var (f, method) in g.Funcs)
            {
                var t = m.FuncTypeOf(f);
                sb.Append("    internal static ").Append(ReturnType(t.Results)).Append(' ').Append(FuncName(f)).Append('(').Append(C).Append(" m");
                for (int i = 0; i < t.Params.Length; i++) sb.Append(", ").Append(CsType(t.Params[i])).Append(" p").Append(i);
                sb.Append(") => m.").Append(g.Field).Append('.').Append(method).Append("(m");
                for (int i = 0; i < t.Params.Length; i++) sb.Append(", p").Append(i);
                sb.Append(");\n");
            }
        }
        sb.Append('\n');

        // ---- exports ----
        sb.Append("    // ---------------------------------------------------------------- exports\n\n");
        foreach (var x in m.Exports)
        {
            if (x.Kind == ExternalKind.Func && !EntryExports.Contains(x)) continue;
            string member = UniqueMember(Sanitize(x.Name, allowKeyword: true));
            sb.Append($"    [WasmExport(\"{Escape(x.Name)}\")]\n");
            switch (x.Kind)
            {
                case ExternalKind.Func:
                    {
                        var t = m.FuncTypeOf(x.Index);
                        sb.Append("    public ").Append(ReturnType(t.Results)).Append(' ').Append(member).Append('(');
                        sb.Append(string.Join(", ", t.Params.Select((p, i) => CsType(p) + " p" + i)));
                        var call = new StringBuilder(FuncRef(x.Index)).Append("(this");
                        for (int i = 0; i < t.Params.Length; i++) call.Append(", p").Append(i);
                        call.Append(')');
                        // The thread may be another than the last one, on a part of that one's stack.
                        string forget = Options.StackChecks && !SharedStack ? "__stackLimit = __stackSpan = 0;" : "";
                        if (Options.BoundsChecks && forget != "")
                        {
                            sb.Append(")\n    {\n        ").Append(forget).Append("\n        ")
                                .Append(t.Results.Length > 0 ? "return " : "").Append(call).Append(";\n    }\n\n");
                            break;
                        }
                        if (Options.BoundsChecks)
                        {
                            sb.Append(") => ").Append(call).Append(";\n\n");
                            break;
                        }
                        // A fault in a guarded memory arrives as a NullReferenceException.
                        if (forget != "") forget = "        " + forget + "\n";
                        sb.Append(")\n    {\n" + forget + "        GuardTraps.EnterThread();\n        try\n        {\n            ");
                        if (t.Results.Length > 0) sb.Append("return ");
                        sb.Append(call).Append(";\n        }\n");
                        sb.Append("        catch (NullReferenceException e) when (GuardTraps.Take())\n        {\n");
                        sb.Append("            throw new WasmTrap(WasmTrap.MemoryOutOfBounds, e);\n        }\n    }\n\n");
                        break;
                    }
                case ExternalKind.Global:
                    {
                        var gt = m.GlobalTypeOf(x.Index);
                        string field = IsCellGlobal(x.Index) ? $"G{x.Index}.Value" : $"G{x.Index}";
                        sb.Append($"    public {CsType(gt.Type)} {member}\n    {{\n        get => {field};\n");
                        if (gt.Mutable) sb.Append($"        set => {field} = value;\n");
                        sb.Append("    }\n\n");
                        break;
                    }
                case ExternalKind.Memory:
                    sb.Append($"    public LinearMemory {member} => Mem{x.Index};\n\n");
                    break;
                case ExternalKind.Table:
                    sb.Append($"    public Table {member} => Tab{x.Index};\n\n");
                    break;
                case ExternalKind.Tag:
                    sb.Append($"    public Tag {member} => Tag{x.Index};\n\n");
                    break;
            }
        }
        sb.Append("    /// <summary>The reference to an exported function, for tables of other modules.</summary>\n");
        sb.Append("    public FuncRef ExportedFunction(string name) => name switch\n    {\n");
        foreach (var x in EntryExports)
            sb.Append($"        \"{Escape(x.Name)}\" => Ref({x.Index}),\n");
        sb.Append("        _ => throw new ArgumentException(\"no exported function \" + name, nameof(name)),\n    };\n\n");

        sb.Append("    /// <summary>An exported global as a cell another module can import.</summary>\n");
        sb.Append("    public object ExportedGlobal(string name) => name switch\n    {\n");
        foreach (var x in m.Exports.Where(x => x.Kind == ExternalKind.Global))
        {
            string ct = CsType(m.GlobalTypeOf(x.Index).Type);
            sb.Append(IsCellGlobal(x.Index)
                ? $"        \"{Escape(x.Name)}\" => G{x.Index},\n"
                : $"        \"{Escape(x.Name)}\" => new GlobalCell<{ct}>(G{x.Index}),\n");
        }
        sb.Append("        _ => throw new ArgumentException(\"no exported global \" + name, nameof(name)),\n    };\n\n");

        // ---- type ids ----
        foreach (var (t, field) in _typeIds.OrderBy(kv => kv.Value, StringComparer.Ordinal))
            sb.Append(TypeIdCode(Signature(t)) is int id and not 0
                ? $"    internal const int {field} = {id}; // TypeRegistry.Get(\"{Signature(t)}\")\n"
                : $"    internal static readonly int {field} = TypeRegistry.Get(\"{Signature(t)}\");\n");
        // GC types: a supertype's field before its subtypes' (static fields initialize in order).
        foreach (var (canon, e) in _gcTypeIds.OrderBy(kv => kv.Value.Order))
            sb.Append($"    internal static readonly int {e.Field} = TypeRegistry.Define(\"{Escape(canon)}\", {e.Super ?? "0"});\n");

        sb.Append("}\n");
        return sb.ToString();
    }

    /// <summary>A constant for each table-call slot, so that a host finds a slot without the function's name.</summary>
    private void EmitTableCallSlots(StringBuilder sb)
    {
        if (TableCallSlots.Count == 0) return;
        var names = Options.TableCalls;
        int first = TableCallSlots.Values.Min();
        sb.Append("    // ---------------------------------------------------------------- table calls\n\n");
        sb.Append("    /// <summary>The first slot of table 0 that <c>--table-calls</c> added.</summary>\n");
        sb.Append($"    public const uint {UniqueMember("TableCallSlotsStart")} = {first}U;\n\n");
        for (int i = 0; i < names.Count; i++)
        {
            sb.Append($"    /// <summary>The slot of table 0 that direct calls to <c>{Escape(names[i])}</c> go through.</summary>\n");
            sb.Append($"    public const uint {UniqueMember(Pascal(names[i]) + "Slot")} = {first + i}U;\n\n");
        }
    }

    private const string ResumeCtorDoc =
        "    /// <summary>\n" +
        "    /// Instantiates the module. With <see cref=\"InstanceInit.DataInstalled\"/>, the memories already hold the\n" +
        "    /// data segments, which are not written again. With <see cref=\"InstanceInit.Resume\"/>, they hold saved\n" +
        "    /// contents: no data segment is written and the start function does not run; call <c>RestoreGlobals</c> next.\n" +
        "    /// </summary>\n";

    /// <summary>
    /// The members that save and restore an instance's state with its memory:
    /// <c>SaveGlobals</c> / <c>RestoreGlobals</c>, and <c>InstallDataSegments</c> for a memory of the host's.
    /// </summary>
    private void EmitSavedState(StringBuilder sb, int[] segOffsets)
    {
        var m = Module;
        // The module's own mutable globals of number types: imported ones are the host's, immutable
        // ones the constructor sets, and references cannot be saved.
        var saved = new List<(int Index, ValType Type)>();
        for (int i = m.ImportedGlobalCount; i < m.TotalGlobalCount; i++)
        {
            var gt = m.GlobalTypeOf(i);
            if (gt.Mutable && gt.Type is ValType.I32 or ValType.I64 or ValType.F32 or ValType.F64 or ValType.V128)
                saved.Add((i, gt.Type));
        }
        int words = saved.Sum(g => g.Type == ValType.V128 ? 2 : 1);
        sb.Append("    // ---------------------------------------------------------------- saved state\n\n");
        sb.Append("    /// <summary>The words <c>SaveGlobals</c> returns: one for each mutable number global the module defines, two for a v128.</summary>\n");
        sb.Append($"    public const int GlobalWords = {words};\n\n");
        sb.Append("    /// <summary>\n");
        sb.Append("    /// The values of the mutable number globals the module defines, in index order, as 64-bit words:\n");
        sb.Append("    /// saved with the memory, they are the state an instance made with <see cref=\"InstanceInit.Resume\"/> needs.\n");
        sb.Append("    /// </summary>\n");
        sb.Append("    public ulong[] SaveGlobals()\n    {\n");
        sb.Append($"        var w = new ulong[{words}];\n");
        int k = 0;
        foreach (var (i, t) in saved)
        {
            string g = IsCellGlobal(i) ? $"G{i}.Value" : $"G{i}";
            switch (t)
            {
                case ValType.I32: sb.Append($"        w[{k++}] = (uint){g};\n"); break;
                case ValType.I64: sb.Append($"        w[{k++}] = (ulong){g};\n"); break;
                case ValType.F32: sb.Append($"        w[{k++}] = BitConverter.SingleToUInt32Bits({g});\n"); break;
                case ValType.F64: sb.Append($"        w[{k++}] = BitConverter.DoubleToUInt64Bits({g});\n"); break;
                default:
                    sb.Append($"        w[{k++}] = {g}.AsUInt64().GetElement(0);\n");
                    sb.Append($"        w[{k++}] = {g}.AsUInt64().GetElement(1);\n");
                    break;
            }
        }
        sb.Append("        return w;\n    }\n\n");
        sb.Append("    /// <summary>Sets the globals <c>SaveGlobals</c> saved.</summary>\n");
        sb.Append("    public void RestoreGlobals(ReadOnlySpan<ulong> words)\n    {\n");
        sb.Append($"        if (words.Length != {words}) throw new ArgumentException(\"expected {words} words\", nameof(words));\n");
        k = 0;
        foreach (var (i, t) in saved)
        {
            string g = IsCellGlobal(i) ? $"G{i}.Value" : $"G{i}";
            switch (t)
            {
                case ValType.I32: sb.Append($"        {g} = (int)(uint)words[{k++}];\n"); break;
                case ValType.I64: sb.Append($"        {g} = (long)words[{k++}];\n"); break;
                case ValType.F32: sb.Append($"        {g} = BitConverter.UInt32BitsToSingle((uint)words[{k++}]);\n"); break;
                case ValType.F64: sb.Append($"        {g} = BitConverter.UInt64BitsToDouble(words[{k++}]);\n"); break;
                default:
                    sb.Append($"        {g} = Vector128.Create(words[{k}], words[{k + 1}]).AsByte();\n");
                    k += 2;
                    break;
            }
        }
        sb.Append("    }\n\n");

        // Data segments into a memory the host made: only when every active segment of memory 0
        // has a constant offset (one that reads no global).
        if (m.TotalMemoryCount == 0) return;
        var segs = new List<(int Index, string Offset)>();
        for (int i = 0; i < m.Datas.Count; i++)
        {
            var d = m.Datas[i];
            if (d.Mode != SegmentMode.Active || d.Memory != 0) continue;
            bool is64 = m.MemoryOf(0).Is64;
            string off = ConstExprCs(d.Offset!, is64 ? ValType.I64 : ValType.I32);
            if (System.Text.RegularExpressions.Regex.IsMatch(off, @"\bG\d")) return;
            segs.Add((i, is64 ? $"unchecked((ulong)({off}))" : $"unchecked((uint)({off}))"));
        }
        sb.Append("    /// <summary>\n");
        sb.Append("    /// Writes the module's active data segments into <paramref name=\"memory\"/>, as instantiation\n");
        sb.Append("    /// writes them into memory 0: for a memory the host prepares (for example a pre-sized\n");
        sb.Append("    /// reservation, or an image to snapshot) before it makes instances with <see cref=\"InstanceInit.Resume\"/>.\n");
        sb.Append("    /// </summary>\n");
        sb.Append("    public static void InstallDataSegments(LinearMemory memory)\n    {\n");
        sb.Append("        ArgumentNullException.ThrowIfNull(memory);\n");
        sb.Append($"        if (memory.Is64 != {m.MemoryOf(0).Is64.ToString().ToLowerInvariant()}) throw new ArgumentException(\"the memory's index type does not match memory 0\", nameof(memory));\n");
        if (segs.Count > 0)
        {
            sb.Append("        byte[] data = __Data();\n");
            for (int s = 0; s < segs.Count; s++)
            {
                int i = segs[s].Index;
                // A run of consecutive segments of memory 0 (no passive segment, nor one of
                // another memory, between them).
                if (ActiveRun(i, 0) is int end && segs.Count - s >= end - i && segs[s + end - i - 1].Index == end - 1)
                {
                    sb.Append("        ");
                    AppendActiveRun(sb, "memory", i, end, segOffsets);
                    s += end - i - 1;
                }
                else
                    sb.Append($"        W.InitActive(memory, {segs[s].Offset}, data.AsSpan({segOffsets[i]}, {m.Datas[i].DataLength}));\n");
            }
        }
        sb.Append("    }\n\n");
    }

    /// <summary>Fewest consecutive active segments that are written by one <c>W.InitActiveRun</c> call.</summary>
    internal const int ActiveRunMin = 4;

    /// <summary>
    /// The end (exclusive) of the run of active data segments with constant addresses into
    /// <paramref name="memory"/> that starts at segment <paramref name="start"/>, when it holds at
    /// least <see cref="ActiveRunMin"/> segments. Go's linker writes a segment per symbol: tens of
    /// thousands of statements made one constructor of megabytes of IL that NativeAOT compiled in
    /// half a minute and gigabytes of memory.
    /// </summary>
    private int? ActiveRun(int start, int memory)
    {
        var m = Module;
        int end = start;
        while (end < m.Datas.Count && m.Datas[end] is { Mode: SegmentMode.Active } d && d.Memory == memory
               && ConstOffset(d.Offset!, m.MemoryOf(memory).Is64) != null)
            end++;
        return end - start >= ActiveRunMin ? end : null;
    }

    /// <summary>The address of an active data segment when it is a constant (<c>i32.const</c> or <c>i64.const</c> alone).</summary>
    private static ulong? ConstOffset(ConstExpr e, bool is64)
    {
        var r = new WasmReader(e.Code);
        ulong v;
        switch (r.ReadByte())
        {
            case 0x41 when !is64: v = (uint)r.ReadS32(); break;
            case 0x42 when is64: v = (ulong)r.ReadS64(); break;
            default: return null;
        }
        return r.Position < e.Code.Length && r.ReadByte() == 0x0B && r.Position == e.Code.Length ? v : null;
    }

    /// <summary>
    /// <c>W.InitActiveRun(memory, bytes, [address, length, ...]);</c> for segments
    /// [<paramref name="start"/>, <paramref name="end"/>): their bytes follow one another in the blob.
    /// </summary>
    private void AppendActiveRun(StringBuilder sb, string memory, int start, int end, int[] segOffsets)
    {
        var m = Module;
        bool is64 = m.MemoryOf(m.Datas[start].Memory).Is64;
        int last = end - 1;
        int total = segOffsets[last] + m.Datas[last].DataLength - segOffsets[start];
        sb.Append(is64 ? "W.InitActiveRun64(" : "W.InitActiveRun(").Append(memory)
          .Append($", data.AsSpan({segOffsets[start]}, {total}), [");
        for (int i = start; i < end; i++)
        {
            sb.Append(i == start ? "\n            " : (i - start) % 8 == 0 ? ",\n            " : ", ");
            ulong off = ConstOffset(m.Datas[i].Offset!, is64)!.Value;
            sb.Append(off.ToString(CultureInfo.InvariantCulture)).Append(", ")
              .Append(m.Datas[i].DataLength.ToString(CultureInfo.InvariantCulture));
        }
        sb.Append("]);\n");
    }

    private string ElemItems(ElemSegment e)
    {
        if (e.FuncIndices != null)
        {
            if (e.FuncIndices.Length == 0) return "Array.Empty<object?>()";
            return "Refs(" + FuncIndexList(e.FuncIndices) + ")";
        }
        return "new object?[] { " + string.Join(", ", e.Exprs!.Select(x => ConstExprCs(x, e.ElemType))) + " }";
    }

    /// <summary>A collection expression of function indices: constant data, a span over the assembly's image.</summary>
    private static string FuncIndexList(int[] indices)
    {
        var sb = new StringBuilder("[");
        for (int i = 0; i < indices.Length; i++)
        {
            if (i > 0) sb.Append(i % 16 == 0 ? ",\n            " : ", ");
            sb.Append(indices[i].ToString(CultureInfo.InvariantCulture));
        }
        return sb.Append(']').ToString();
    }

    private readonly HashSet<string> _props = new(StringComparer.Ordinal);

    /// <summary>The <c>Imports</c> property with the reservation of the memories the module defines.</summary>
    private string? _reserveProp;

    private string UniqueProp(string name)
    {
        string s = name;
        while (!_props.Add(s)) s += "_";
        return s;
    }

    private static string Escape(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in s)
        {
            if (c == '"' || c == '\\') sb.Append('\\').Append(c);
            else if (c < 0x20 || c > 0x7E) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
            else sb.Append(c);
        }
        return sb.ToString();
    }
}

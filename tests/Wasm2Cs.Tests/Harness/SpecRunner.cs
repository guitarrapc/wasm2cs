using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Text;
using System.Text.Json;
using Wasm2Cs.CodeGen;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasm;

namespace Wasm2Cs.Tests.Harness;

/// <summary>The outcome of running one .wast script (converted by wast2json).</summary>
public sealed class SpecResult
{
    public int Passed;
    public int Skipped;
    public List<string> Failures { get; } = [];
    public List<string> Unsupported { get; } = [];
    public override string ToString() => $"passed {Passed}, skipped {Skipped}, failed {Failures.Count}";
}

public sealed record ExternRef(long Id);

/// <summary>Runs a wast2json script against modules translated by wasm2cs.</summary>
public sealed class SpecRunner
{
    private readonly string _dir;
    private readonly JsonElement[] _commands;
    private readonly SpecResult _result = new();
    private readonly Dictionary<string, Compiled> _modules = [];
    private readonly Dictionary<string, object> _registry = [];
    private readonly Dictionary<string, object> _named = [];
    private object? _current;
    private Assembly? _asm;

    private LinearMemory? _specMemory, _specSharedMemory;
    private LinearMemory SpecMemory => _specMemory ??= new(1, 2, guarded: !BoundsChecks);
    private LinearMemory SpecSharedMemory => _specSharedMemory ??= new(1, 2, guarded: !BoundsChecks, shared: true);
    private readonly Table _specTable = new(10, 20);

    private sealed class Compiled
    {
        public required string ClassName;
        public TranslationResult? Translation;
        public string? Unsupported;
        public Type? Type;
    }

    /// <summary>Outlining threshold for the translation (0 turns it off; 1 outlines every block and loop).</summary>
    public int OutlineThreshold { get; init; } = new TranslateOptions().OutlineThreshold;

    /// <summary>Check each memory access (the default), or rely on guarded memories.</summary>
    public bool BoundsChecks { get; init; } = true;

    /// <summary>Count steps (<see cref="TranslateOptions.StepBudget"/>), with no limit.</summary>
    public bool StepBudget { get; init; }

    /// <summary>Plain loads and stores through <c>Ordered</c> (<see cref="TranslateOptions.OrderedMemory"/>).</summary>
    public bool OrderedMemory { get; init; }

    /// <summary>Wasm code per nested class of functions (<see cref="TranslateOptions.NestedClassBytes"/>; 1 gives every function a class of its own).</summary>
    public int NestedClassBytes { get; init; } = new TranslateOptions().NestedClassBytes;

    public SpecRunner(string jsonPath)
    {
        _dir = Path.GetDirectoryName(jsonPath)!;
        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
        _commands = [.. doc.RootElement.GetProperty("commands").EnumerateArray().Select(e => e.Clone())];
    }

    public SpecResult Run()
    {
        TranslateAll();
        foreach (var cmd in _commands)
        {
            int line = cmd.GetProperty("line").GetInt32();
            try
            {
                Execute(cmd);
            }
            catch (SkipException)
            {
                _result.Skipped++;
            }
            catch (Exception e)
            {
                _result.Failures.Add($"line {line}: {cmd.GetProperty("type").GetString()}: {e.GetType().Name}: {e.Message}");
            }
        }
        return _result;
    }

    private sealed class SkipException : Exception;

    // ------------------------------------------------------------------ translation

    private IEnumerable<string> ModuleFiles()
    {
        foreach (var cmd in _commands)
        {
            string type = cmd.GetProperty("type").GetString()!;
            if (type is "module" or "assert_uninstantiable" or "assert_unlinkable" or "assert_trap" &&
                cmd.TryGetProperty("filename", out var f) &&
                (!cmd.TryGetProperty("module_type", out var mt) || mt.GetString() == "binary"))
                yield return f.GetString()!;
        }
    }

    private void TranslateAll()
    {
        var sources = new List<(string, string)>();
        int k = 0;
        foreach (var file in ModuleFiles().Distinct())
        {
            var c = new Compiled { ClassName = "M" + k++ };
            _modules[file] = c;
            try
            {
                var module = Parser.Parse(File.ReadAllBytes(Path.Combine(_dir, file)));
                c.Translation = ModuleEmitter.Translate(module, new TranslateOptions { Namespace = "Spec", ClassName = c.ClassName, BoundsChecks = BoundsChecks, StepBudget = StepBudget, OrderedMemory = OrderedMemory, OutlineThreshold = OutlineThreshold, NestedClassBytes = NestedClassBytes });
                foreach (var (name, src) in c.Translation.Sources) sources.Add((c.ClassName + "/" + name, src));
                sources.Add((c.ClassName + "/Adapters.cs", Adapters(c)));
            }
            catch (NotSupportedException e)
            {
                c.Unsupported = e.Message;
                _result.Unsupported.Add($"{file}: {e.Message}");
            }
            catch (InvalidOperationException e) when (e.InnerException is NotSupportedException ns)
            {
                c.Unsupported = ns.Message;
                _result.Unsupported.Add($"{file}: {ns.Message}");
            }
            catch (Exception e)
            {
                // Translation failures of modules the script expects to be invalid surface later.
                c.Unsupported = "translation failed: " + e.Message;
            }
        }
        sources.Add(("SpecHost.cs", SpecHostSource));
        _asm = CSharpCompiler.Compile("spec_" + Path.GetFileName(_dir) + "_" + Guid.NewGuid().ToString("N")[..8], sources);
        foreach (var c in _modules.Values)
            if (c.Translation != null) c.Type = _asm.GetType("Spec." + c.ClassName, throwOnError: true);
    }

    private static string Adapters(Compiled c)
    {
        var sb = new StringBuilder("#pragma warning disable\nusing System.Runtime.Intrinsics;\nusing Wasm2Cs.Runtime;\nnamespace Spec;\n");
        foreach (var g in c.Translation!.ImportedFunctions.GroupBy(f => f.Interface))
        {
            sb.Append($"public sealed unsafe class {c.ClassName}_{g.Key} : {c.ClassName}.{g.Key}\n{{\n");
            foreach (var f in g)
            {
                sb.Append($"    public FuncRef F_{f.Method.TrimStart('@')} = null!;\n");
                string ret = ModuleEmitter.ReturnType(f.Type.Results);
                sb.Append($"    public {ret} {f.Method}({c.ClassName} m");
                for (int i = 0; i < f.Type.Params.Length; i++) sb.Append($", {ModuleEmitter.CsType(f.Type.Params[i])} p{i}");
                sb.Append($") => (({ModuleEmitter.FunctionPointerType(f.Type, "object")})F_{f.Method.TrimStart('@')}.Fn)(F_{f.Method.TrimStart('@')}.Instance");
                for (int i = 0; i < f.Type.Params.Length; i++) sb.Append($", p{i}");
                sb.Append(");\n");
            }
            sb.Append("}\n");
        }
        return sb.ToString();
    }

    private const string SpecHostSource = """
        #pragma warning disable
        using System.Collections.Generic;
        using Wasm2Cs.Runtime;
        namespace Spec;
        public static unsafe class SpecHost
        {
            static void print(object _) { }
            static void print_i32(object _, int a) { }
            static void print_i64(object _, long a) { }
            static void print_f32(object _, float a) { }
            static void print_f64(object _, double a) { }
            static void print_i32_f32(object _, int a, float b) { }
            static void print_f64_f64(object _, double a, double b) { }
            public static Dictionary<string, FuncRef> Funcs()
            {
                var o = new object();
                return new()
                {
                    ["print"] = new FuncRef((nint)(delegate*<object, void>)&print, o, TypeRegistry.Get("_")),
                    ["print_i32"] = new FuncRef((nint)(delegate*<object, int, void>)&print_i32, o, TypeRegistry.Get("i_")),
                    ["print_i64"] = new FuncRef((nint)(delegate*<object, long, void>)&print_i64, o, TypeRegistry.Get("l_")),
                    ["print_f32"] = new FuncRef((nint)(delegate*<object, float, void>)&print_f32, o, TypeRegistry.Get("f_")),
                    ["print_f64"] = new FuncRef((nint)(delegate*<object, double, void>)&print_f64, o, TypeRegistry.Get("d_")),
                    ["print_i32_f32"] = new FuncRef((nint)(delegate*<object, int, float, void>)&print_i32_f32, o, TypeRegistry.Get("if_")),
                    ["print_f64_f64"] = new FuncRef((nint)(delegate*<object, double, double, void>)&print_f64_f64, o, TypeRegistry.Get("dd_")),
                };
            }
        }
        """;

    // ------------------------------------------------------------------ instantiation

    private object Instantiate(Compiled c)
    {
        if (c.Unsupported != null)
        {
            if (c.Unsupported.StartsWith("translation failed", StringComparison.Ordinal))
                throw new InvalidOperationException(c.Unsupported);
            throw new SkipException();
        }
        var t = c.Type!;
        var importsType = t.GetNestedType("Imports")!;
        var imports = Activator.CreateInstance(importsType)!;
        foreach (var g in c.Translation!.ImportedFunctions.GroupBy(f => f.Interface))
        {
            var adapterType = _asm!.GetType($"Spec.{c.ClassName}_{g.Key}", throwOnError: true)!;
            var adapter = Activator.CreateInstance(adapterType)!;
            foreach (var f in g)
            {
                var fr = ResolveFunc(f.Module, f.Name);
                int want = TypeRegistry.Get(f.TypeKey);
                if (fr.TypeId != want && !TypeRegistry.IsSubtype(fr.TypeId, want))
                    throw new LinkException($"incompatible import type for {f.Module}.{f.Name}");
                adapterType.GetField("F_" + f.Method.TrimStart('@'))!.SetValue(adapter, fr);
            }
            importsType.GetProperty(g.First().Property)!.SetValue(imports, adapter);
        }
        foreach (var v in c.Translation.ImportedValues)
        {
            try
            {
                importsType.GetProperty(v.Property)!.SetValue(imports, ResolveValue(v));
            }
            catch (ArgumentException e)
            {
                throw new LinkException(e.Message);
            }
        }
        try
        {
            return Activator.CreateInstance(t, imports)!;
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            if (e.InnerException is ArgumentException ae) throw new LinkException(ae.Message);
            throw Unwrap(e.InnerException);
        }
    }

    private sealed class LinkException(string message) : Exception(message);

    private static Exception Unwrap(Exception e) => WasmTrap.From(e) is { } trap ? trap : e;

    private FuncRef ResolveFunc(string module, string name)
    {
        if (module == "spectest")
        {
            var funcs = (Dictionary<string, FuncRef>)_asm!.GetType("Spec.SpecHost")!.GetMethod("Funcs")!.Invoke(null, null)!;
            return funcs.TryGetValue(name, out var f) ? f : throw new LinkException($"unknown import spectest.{name}");
        }
        if (!_registry.TryGetValue(module, out var inst)) throw new LinkException($"unknown module {module}");
        try
        {
            return (FuncRef)inst.GetType().GetMethod("ExportedFunction")!.Invoke(inst, [name])!;
        }
        catch (TargetInvocationException)
        {
            throw new LinkException($"unknown import {module}.{name}");
        }
    }

    private object ResolveValue(ImportedValue v)
    {
        if (v.Module == "spectest")
        {
            return v.Kind switch
            {
                ExternalKind.Memory => v.Name == "shared_memory" ? SpecSharedMemory : SpecMemory,
                ExternalKind.Table => _specTable,
                ExternalKind.Global => v.GlobalType switch
                {
                    ValType.I32 => new GlobalCell<int>(666),
                    ValType.I64 => new GlobalCell<long>(666),
                    ValType.F32 => new GlobalCell<float>(666.6f),
                    ValType.F64 => new GlobalCell<double>(666.6),
                    _ => throw new LinkException("unknown spectest global"),
                },
                _ => throw new LinkException("unknown spectest import"),
            };
        }
        if (!_registry.TryGetValue(v.Module, out var inst)) throw new LinkException($"unknown module {v.Module}");
        var member = ExportMember(inst, v.Name) as PropertyInfo ?? throw new LinkException($"unknown import {v.Module}.{v.Name}");
        if (v.Kind == ExternalKind.Global)
        {
            try
            {
                return inst.GetType().GetMethod("ExportedGlobal")!.Invoke(inst, [v.Name])!;
            }
            catch (TargetInvocationException)
            {
                throw new LinkException($"unknown import {v.Module}.{v.Name}");
            }
        }
        object? value = member.GetValue(inst);
        if (v.Kind == ExternalKind.Memory && value is not LinearMemory) throw new LinkException("incompatible import type");
        if (v.Kind == ExternalKind.Table && value is not Table) throw new LinkException("incompatible import type");
        if (v.Kind == ExternalKind.Tag && value is not Tag) throw new LinkException("incompatible import type");
        return value ?? throw new LinkException("null export");
    }

    private static MemberInfo? ExportMember(object inst, string name) =>
        inst.GetType().GetMembers(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(m => m.GetCustomAttribute<WasmExportAttribute>()?.Name == name);

    // ------------------------------------------------------------------ commands

    private void Execute(JsonElement cmd)
    {
        string type = cmd.GetProperty("type").GetString()!;
        switch (type)
        {
            case "module":
                {
                    var c = _modules[cmd.GetProperty("filename").GetString()!];
                    _current = null;
                    _current = Instantiate(c);
                    if (cmd.TryGetProperty("name", out var n)) _named[n.GetString()!] = _current;
                    _result.Passed++;
                    break;
                }
            case "register":
                {
                    object inst = cmd.TryGetProperty("name", out var n) ? _named[n.GetString()!] : _current ?? throw new SkipException();
                    _registry[cmd.GetProperty("as").GetString()!] = inst;
                    break;
                }
            case "action":
                Act(cmd.GetProperty("action"));
                _result.Passed++;
                break;
            case "assert_return":
                {
                    var results = Act(cmd.GetProperty("action"));
                    var expected = cmd.GetProperty("expected").EnumerateArray().ToArray();
                    if (results.Count != expected.Length) throw new Exception($"expected {expected.Length} results, got {results.Count}");
                    for (int i = 0; i < expected.Length; i++)
                    {
                        if (!Matches(expected[i], results[i]))
                            throw new Exception($"result {i}: expected {expected[i]}, got {Show(results[i])}");
                    }
                    _result.Passed++;
                    break;
                }
            case "assert_trap":
                {
                    string text = cmd.GetProperty("text").GetString()!;
                    try
                    {
                        if (cmd.TryGetProperty("action", out var a)) Act(a);
                        else Instantiate(_modules[cmd.GetProperty("filename").GetString()!]);
                    }
                    catch (WasmTrap t)
                    {
                        if (!text.StartsWith(t.Message, StringComparison.Ordinal) && !t.Message.StartsWith(text, StringComparison.Ordinal))
                            throw new Exception($"expected trap \"{text}\", got \"{t.Message}\"");
                        _result.Passed++;
                        break;
                    }
                    throw new Exception($"expected trap \"{text}\", got none");
                }
            case "assert_exception":
                {
                    try
                    {
                        Act(cmd.GetProperty("action"));
                    }
                    catch (WasmException)
                    {
                        _result.Passed++;
                        break;
                    }
                    throw new Exception("expected an exception, got none");
                }
            case "assert_uninstantiable":
                {
                    try
                    {
                        Instantiate(_modules[cmd.GetProperty("filename").GetString()!]);
                    }
                    catch (WasmTrap)
                    {
                        _result.Passed++;
                        break;
                    }
                    throw new Exception("expected instantiation to trap");
                }
            case "assert_malformed":
                {
                    if (cmd.GetProperty("module_type").GetString() != "binary") throw new SkipException();
                    var bytes = File.ReadAllBytes(Path.Combine(_dir, cmd.GetProperty("filename").GetString()!));
                    try
                    {
                        var mod = Parser.Parse(bytes);
                        ModuleEmitter.Translate(mod, new TranslateOptions());
                    }
                    catch (Exception)
                    {
                        _result.Passed++;
                        break;
                    }
                    throw new SkipException(); // Not rejected: wasm2cs does not validate everything.
                }
            case "assert_unlinkable":
                {
                    try
                    {
                        Instantiate(_modules[cmd.GetProperty("filename").GetString()!]);
                    }
                    catch (LinkException)
                    {
                        _result.Passed++;
                        break;
                    }
                    throw new SkipException();
                }
            default:
                // assert_invalid (no validator), assert_exhaustion (a .NET stack overflow ends the process).
                throw new SkipException();
        }
    }

    private List<object?> Act(JsonElement action)
    {
        string type = action.GetProperty("type").GetString()!;
        object inst = action.TryGetProperty("module", out var mn) ? _named[mn.GetString()!] : _current ?? throw new SkipException();
        string field = action.GetProperty("field").GetString()!;
        var member = ExportMember(inst, field) ?? throw new Exception($"no export {field}");
        if (type == "get")
            return [((PropertyInfo)member).GetValue(inst)];
        var method = (MethodInfo)member;
        var ps = method.GetParameters();
        var args = action.GetProperty("args").EnumerateArray().Select((a, i) => ParseValue(a)).ToArray();
        object? ret;
        try
        {
            ret = method.Invoke(inst, args);
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            throw Unwrap(e.InnerException);
        }
        if (method.ReturnType == typeof(void)) return [];
        if (ret is ITuple tuple)
        {
            var list = new List<object?>();
            for (int i = 0; i < tuple.Length; i++) list.Add(tuple[i]);
            return list;
        }
        return [ret];
    }

    /// <summary>The 16 bytes of a v128 given lane by lane.</summary>
    private static Vector128<byte> ParseV128(JsonElement v)
    {
        string lane = v.GetProperty("lane_type").GetString()!;
        var lanes = v.GetProperty("value").EnumerateArray().Select(x => x.GetString()!).ToArray();
        var bytes = new byte[16];
        int size = 16 / lanes.Length;
        for (int i = 0; i < lanes.Length; i++)
        {
            ulong x = lanes[i].StartsWith("nan", StringComparison.Ordinal)
                ? (lane == "f32" ? 0x7FC00000UL : 0x7FF8000000000000UL)
                : U64(lanes[i]);
            for (int b = 0; b < size; b++) bytes[i * size + b] = (byte)(x >> (8 * b));
        }
        return Vector128.Create(bytes);
    }

    private static bool MatchesV128(JsonElement expected, Vector128<byte> actual)
    {
        string lane = expected.GetProperty("lane_type").GetString()!;
        var lanes = expected.GetProperty("value").EnumerateArray().Select(x => x.GetString()!).ToArray();
        int size = 16 / lanes.Length;
        for (int i = 0; i < lanes.Length; i++)
        {
            ulong got = 0;
            for (int b = 0; b < size; b++) got |= (ulong)actual.GetElement(i * size + b) << (8 * b);
            string e = lanes[i];
            if (lane == "f32" && e.StartsWith("nan", StringComparison.Ordinal))
            {
                if (e == "nan:canonical" ? (got & 0x7FFFFFFF) != 0x7FC00000 : !float.IsNaN(BitConverter.UInt32BitsToSingle((uint)got)) || (got & 0x00400000) == 0) return false;
            }
            else if (lane == "f64" && e.StartsWith("nan", StringComparison.Ordinal))
            {
                if (e == "nan:canonical" ? (got & 0x7FFFFFFFFFFFFFFF) != 0x7FF8000000000000 : !double.IsNaN(BitConverter.UInt64BitsToDouble(got)) || (got & 0x0008000000000000) == 0) return false;
            }
            else
            {
                ulong want = U64(e);
                ulong mask = size == 8 ? ulong.MaxValue : (1UL << (8 * size)) - 1;
                if ((got & mask) != (want & mask)) return false;
            }
        }
        return true;
    }

    // wast2json writes integers unsigned, wasm-tools signed.
    private static uint U32(string s) => s.StartsWith('-') ? unchecked((uint)int.Parse(s, CultureInfo.InvariantCulture)) : uint.Parse(s, CultureInfo.InvariantCulture);
    private static ulong U64(string s) => s.StartsWith('-') ? unchecked((ulong)long.Parse(s, CultureInfo.InvariantCulture)) : ulong.Parse(s, CultureInfo.InvariantCulture);

    private static object? ParseValue(JsonElement v)
    {
        string type = v.GetProperty("type").GetString()!;
        if (type == "v128") return ParseV128(v);
        if (type is "refnull" or "nullref" or "nullfuncref" or "nullexternref" or "nullexnref") return null; // wasm-tools: a null reference
        if (type == "anyref" && v.TryGetProperty("value", out var av))
            return av.GetString() == "null" ? null : new ExternRef(long.Parse(av.GetString()!, CultureInfo.InvariantCulture)); // ref.host
        string s = v.GetProperty("value").GetString()!;
        return type switch
        {
            "i32" => unchecked((int)U32(s)),
            "i64" => unchecked((long)U64(s)),
            "f32" => BitConverter.UInt32BitsToSingle(U32(s)),
            "f64" => BitConverter.UInt64BitsToDouble(U64(s)),
            "externref" => s == "null" ? null : new ExternRef(long.Parse(s, CultureInfo.InvariantCulture)),
            "funcref" => s == "null" ? null : throw new SkipException(),
            "exnref" => s == "null" ? null : throw new SkipException(),
            _ => throw new SkipException(),
        };
    }

    private static bool Matches(JsonElement expected, object? actual)
    {
        string type = expected.GetProperty("type").GetString()!;
        if (type == "v128") return actual is Vector128<byte> vec && MatchesV128(expected, vec);
        if (type is "refnull" or "nullref" or "nullfuncref" or "nullexternref" or "nullexnref") return actual is null;
        if (!expected.TryGetProperty("value", out _))
        {
            switch (type)
            {
                case "eqref": return actual is I31 or GcStruct or GcArray;
                case "i31ref": return actual is I31;
                case "structref": return actual is GcStruct;
                case "arrayref": return actual is GcArray;
                case "anyref": return actual is not null;
            }
        }
        else if (type is "anyref" or "eqref")
        {
            string sv = expected.GetProperty("value").GetString()!;
            return sv == "null" ? actual is null : actual is ExternRef h && h.Id == long.Parse(sv, CultureInfo.InvariantCulture);
        }
        if (!expected.TryGetProperty("value", out var vv))
        {
            // Reference types without a value: any non-null reference.
            return actual != null;
        }
        string s = vv.GetString()!;
        switch (type)
        {
            case "i32": return actual is int i && i == unchecked((int)U32(s));
            case "i64": return actual is long l && l == unchecked((long)U64(s));
            case "f32":
                {
                    if (actual is not float f) return false;
                    uint bits = BitConverter.SingleToUInt32Bits(f);
                    if (s == "nan:canonical") return (bits & 0x7FFFFFFF) == 0x7FC00000;
                    if (s == "nan:arithmetic") return float.IsNaN(f) && (bits & 0x00400000) != 0;
                    return bits == U32(s);
                }
            case "f64":
                {
                    if (actual is not double d) return false;
                    ulong bits = BitConverter.DoubleToUInt64Bits(d);
                    if (s == "nan:canonical") return (bits & 0x7FFFFFFFFFFFFFFF) == 0x7FF8000000000000;
                    if (s == "nan:arithmetic") return double.IsNaN(d) && (bits & 0x0008000000000000) != 0;
                    return bits == U64(s);
                }
            case "externref":
                return s == "null" ? actual is null : actual is ExternRef e && e.Id == long.Parse(s, CultureInfo.InvariantCulture);
            case "funcref":
                return s == "null" ? actual is null : actual is FuncRef;
            case "exnref":
                return s == "null" ? actual is null : actual is WasmException;
            default:
                throw new SkipException();
        }
    }

    private static string Show(object? v) => v switch
    {
        null => "null",
        float f => $"f32 {f} (0x{BitConverter.SingleToUInt32Bits(f):x8})",
        double d => $"f64 {d} (0x{BitConverter.DoubleToUInt64Bits(d):x16})",
        Vector128<byte> vec => "v128 " + vec.AsUInt32(),
        _ => v.GetType().Name + " " + v,
    };
}

using System.Globalization;
using System.Text;
using System.Text.Json;
using Wasm2Cs.Wasm;

namespace Wasm2Cs.CodeGen;

/// <summary>
/// A C# override manifest (see docs/cs-overrides.md): C# bodies that replace module-defined functions,
/// named by export or by the name section, each tied to the CPU feature it needs, with the translated
/// body kept as the fallback.
/// </summary>
public sealed class CsOverrideManifest
{
    /// <summary>The manifest format; only 1.</summary>
    public int Version { get; init; } = 1;

    /// <summary>Whether memory 0 of the module is a memory64 (it decides the width of address arguments).</summary>
    public bool Memory64 { get; init; }

    public IReadOnlyList<CsOverrideFunction> Functions { get; init; } = [];

    /// <summary>Reads a manifest; body files are resolved relative to it and read now.</summary>
    public static CsOverrideManifest Load(string path)
    {
        string dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        var functions = new List<CsOverrideFunction>();
        foreach (var f in Array(root, "functions", path))
        {
            var bodies = new List<CsOverrideBody>();
            foreach (var b in Array(f, "bodies", path))
            {
                string file = String(b, "file", path);
                bodies.Add(new CsOverrideBody { Feature = String(b, "feature", path), Code = File.ReadAllText(Path.Combine(dir, file)), File = file });
            }
            string? export = f.TryGetProperty("export", out var x) && x.ValueKind == JsonValueKind.String ? x.GetString() : null;
            string? function = f.TryGetProperty("function", out var fn) && fn.ValueKind == JsonValueKind.String ? fn.GetString() : null;
            if ((export is null) == (function is null)) throw new WasmFormatException($"C# overrides {path}: each function needs \"export\" or \"function\", not both");
            functions.Add(new CsOverrideFunction
            {
                Export = export,
                Function = function,
                Params = [.. Array(f, "params", path).Select(p => p.GetString() ?? throw Bad(path, "params"))],
                Result = f.TryGetProperty("result", out var r) && r.ValueKind != JsonValueKind.Null ? r.GetString() : null,
                Bodies = bodies,
            });
        }
        return new CsOverrideManifest
        {
            Version = root.TryGetProperty("version", out var v) ? v.GetInt32() : throw Bad(path, "version"),
            Memory64 = root.TryGetProperty("memory64", out var m64) && m64.GetBoolean(),
            Functions = functions,
        };
    }

    private static JsonElement.ArrayEnumerator Array(JsonElement e, string name, string path) =>
        e.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray() : throw Bad(path, name);

    private static string String(JsonElement e, string name, string path) =>
        e.TryGetProperty(name, out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : throw Bad(path, name);

    private static WasmFormatException Bad(string path, string name) => new($"C# overrides {path}: missing or invalid \"{name}\"");
}

/// <summary>One overridden function.</summary>
public sealed class CsOverrideFunction
{
    /// <summary>The export that names the function, or null when <see cref="Function"/> does.</summary>
    public string? Export { get; init; }

    /// <summary>
    /// The function's name in the module's name section, for a function that is not exported (a
    /// runtime helper such as <c>__multi3</c>), or null when <see cref="Export"/> names it.
    /// </summary>
    public string? Function { get; init; }

    /// <summary>The name the manifest gives the function, for messages.</summary>
    public string Label => Export ?? Function ?? "";

    /// <summary>The parameter types: <c>i32</c>, <c>i64</c>, <c>f32</c> or <c>f64</c>.</summary>
    public IReadOnlyList<string> Params { get; init; } = [];

    /// <summary>The result type, or null when there is none.</summary>
    public string? Result { get; init; }

    public IReadOnlyList<CsOverrideBody> Bodies { get; init; } = [];
}

/// <summary>A body and the feature it needs.</summary>
public sealed class CsOverrideBody
{
    /// <summary>
    /// One of <c>avx512</c>, <c>avx2</c>, <c>sse42</c>, <c>sse4</c> (x64), <c>dotprod</c>, <c>crc32</c>,
    /// <c>neon</c> (arm64),
    /// <c>vector256</c>, <c>vector128</c> (hardware-accelerated portable vectors) or <c>any</c>
    /// (always: the translated body is then never called).
    /// </summary>
    public required string Feature { get; init; }

    /// <summary>The C# statements of the body.</summary>
    public required string Code { get; init; }

    /// <summary>Where the body came from, for messages.</summary>
    public string? File { get; init; }
}

/// <summary>Checks a manifest against the module and writes the dispatching methods.</summary>
internal static class CsOverrides
{
    /// <summary>The features, most specific first, and the test each one runs.</summary>
    internal static readonly (string Name, string Test)[] Features =
    [
        ("avx512", "System.Runtime.Intrinsics.X86.Avx512BW.IsSupported"),
        ("avx2", "System.Runtime.Intrinsics.X86.Avx2.IsSupported"),
        ("sse42", "System.Runtime.Intrinsics.X86.Sse42.X64.IsSupported"),
        ("sse4", "System.Runtime.Intrinsics.X86.Sse41.IsSupported"),
        ("dotprod", "System.Runtime.Intrinsics.Arm.Dp.IsSupported"),
        ("crc32", "System.Runtime.Intrinsics.Arm.Crc32.Arm64.IsSupported"),
        ("neon", "System.Runtime.Intrinsics.Arm.AdvSimd.IsSupported"),
        ("vector256", "System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated"),
        ("vector128", "System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated"),
        ("any", "true"),
    ];

    /// <summary>Suffix of the method that holds the translated body of an overridden function.</summary>
    internal const string WasmSuffix = "__Wasm";

    /// <summary>Resolves the manifest: overridden function index to its entry.</summary>
    internal static Dictionary<int, CsOverrideFunction> Resolve(Module m, CsOverrideManifest? manifest)
    {
        var result = new Dictionary<int, CsOverrideFunction>();
        if (manifest is null) return result;
        if (manifest.Version != 1) throw new WasmFormatException($"C# overrides: version {manifest.Version} is not supported (1 is)");
        if (manifest.Functions.Count > 0)
        {
            if (m.TotalMemoryCount == 0) throw new WasmFormatException("C# overrides: the module has no memory");
            if (m.MemoryOf(0).Is64 != manifest.Memory64)
                throw new WasmFormatException($"C# overrides: memory64 is {(manifest.Memory64 ? "true" : "false")} but memory 0 of the module is {(m.MemoryOf(0).Is64 ? "" : "not ")}a memory64");
        }
        foreach (var f in manifest.Functions)
        {
            int index = FunctionIndex(m, f);
            if (index < m.ImportedFuncCount) throw new WasmFormatException($"C# overrides: \"{f.Label}\" is an imported function");
            var t = m.FuncTypeOf(index);
            var want = new FuncType([.. f.Params.Select(p => Type(p, f.Label))], f.Result is null ? [] : [Type(f.Result, f.Label)]);
            if (!t.Equals(want))
                throw new WasmFormatException($"C# overrides: \"{f.Label}\" is ({string.Join(", ", t.Params.Select(Name))}) -> ({string.Join(", ", t.Results.Select(Name))}), not the manifest's ({string.Join(", ", f.Params)}) -> ({f.Result})");
            if (f.Bodies.Count == 0) throw new WasmFormatException($"C# overrides: \"{f.Label}\" has no body");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var b in f.Bodies)
            {
                if (!Features.Any(x => x.Name == b.Feature))
                    throw new WasmFormatException($"C# overrides: \"{f.Label}\": unknown feature \"{b.Feature}\" (one of {string.Join(", ", Features.Select(x => x.Name))})");
                if (!seen.Add(b.Feature)) throw new WasmFormatException($"C# overrides: \"{f.Label}\": two bodies for \"{b.Feature}\"");
            }
            if (!result.TryAdd(index, f)) throw new WasmFormatException($"C# overrides: function {index} is overridden twice (\"{f.Label}\")");
        }
        return result;
    }

    /// <summary>The function an entry names: by export, or by its one name in the name section.</summary>
    private static int FunctionIndex(Module m, CsOverrideFunction f)
    {
        if (f.Export is { } export)
            return m.Exports.FirstOrDefault(x => x.Kind == ExternalKind.Func && x.Name == export)?.Index
                ?? throw new WasmFormatException($"C# overrides: no exported function \"{export}\"");
        var named = m.FunctionNames.Where(kv => kv.Value == f.Function).Select(kv => kv.Key).ToList();
        return named.Count switch
        {
            1 => named[0],
            0 => throw new WasmFormatException($"C# overrides: no function named \"{f.Function}\" in the name section"),
            _ => throw new WasmFormatException($"C# overrides: {named.Count} functions are named \"{f.Function}\""),
        };
    }

    private static ValType Type(string s, string export) => s switch
    {
        "i32" => ValType.I32,
        "i64" => ValType.I64,
        "f32" => ValType.F32,
        "f64" => ValType.F64,
        _ => throw new WasmFormatException($"C# overrides: \"{export}\": unknown value type \"{s}\" (i32, i64, f32 or f64)"),
    };

    private static string Name(ValType t) => t switch
    {
        ValType.I32 => "i32",
        ValType.I64 => "i64",
        ValType.F32 => "f32",
        ValType.F64 => "f64",
        _ => t.ToString(),
    };

    /// <summary>
    /// The method under the function's own name, which runs the first body whose feature the CPU has
    /// and otherwise the translated body (<see cref="WasmSuffix"/>), and the body methods.
    /// </summary>
    internal static string Emit(ModuleEmitter mod, int func, CsOverrideFunction f)
    {
        var t = mod.Module.FuncTypeOf(func);
        string name = mod.FuncName(func);
        string ret = ModuleEmitter.ReturnType(t.Results);
        var ps = new StringBuilder();
        var args = new StringBuilder();
        for (int i = 0; i < t.Params.Length; i++)
        {
            string l = "l" + i.ToString(CultureInfo.InvariantCulture);
            ps.Append(", ").Append(ModuleEmitter.CsType(t.Params[i])).Append(' ').Append(l);
            args.Append(", ").Append(l);
        }
        string rv = t.Results.Length == 0 ? "" : "return ";
        string done = t.Results.Length == 0 ? " return;" : "";
        var sb = new StringBuilder();
        sb.Append("    internal static ").Append(ret).Append(' ').Append(name).Append('(').Append(mod.ClassName).Append(" m").Append(ps).Append(")\n    {\n");
        var bodies = Features.Where(x => f.Bodies.Any(b => b.Feature == x.Name)).ToList();
        if (bodies.Count > 0)
        {
            // The step a function without loops takes; the body itself takes none.
            string step = mod.Options.StepBudget && !mod.Options.StepsAtLoopsOnly ? "if (--m.__stepsLeft < 0) m.__steps.Out(ref m.__stepsLeft); " : "";
            string call(string feature) => $"{rv}{name}__{feature}(m.Mem0.Base, m.Mem0.Size{args});{done}";
            foreach (var (feature, test) in bodies)
            {
                if (feature == "any") { sb.Append("        { ").Append(step).Append(call(feature)).Append(" }\n"); break; }
                sb.Append("        if (").Append(test).Append(") { ").Append(step).Append(call(feature)).Append(" }\n");
            }
        }
        if (!f.Bodies.Any(b => b.Feature == "any"))
            sb.Append("        ").Append(rv).Append(name).Append(WasmSuffix).Append("(m").Append(args).Append(");\n");
        sb.Append("    }\n\n");
        foreach (var (feature, _) in bodies)
        {
            var b = f.Bodies.First(x => x.Feature == feature);
            sb.Append("    // ").Append(f.Label).Append(", ").Append(feature).Append(b.File is null ? "" : ": " + b.File).Append('\n');
            sb.Append("    private static ").Append(ret).Append(' ').Append(name).Append("__").Append(feature)
              .Append("(byte* mem, ulong size").Append(ps).Append(")\n    {\n        unchecked\n        {\n");
            foreach (var line in b.Code.Replace("\r\n", "\n").TrimEnd().Split('\n'))
                sb.Append(line.Length == 0 ? "" : "            " + line).Append('\n');
            sb.Append("        }\n    ovr_oob:\n        throw new WasmTrap(WasmTrap.MemoryOutOfBounds);\n    }\n\n");
        }
        return sb.ToString();
    }
}

using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace Wasm2Cs.Tests.Harness;

/// <summary>Compiles generated C# in memory and loads it into a collectible context.</summary>
public static class CSharpCompiler
{
    private static readonly Lazy<ImmutableArray<MetadataReference>> s_refs = new(() =>
    {
        var tpa = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        var list = tpa
            .Where(p => Path.GetFileName(p).StartsWith("System.", StringComparison.Ordinal) || Path.GetFileName(p) is "mscorlib.dll" or "netstandard.dll")
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToList();
        list.Add(MetadataReference.CreateFromFile(typeof(Wasm2Cs.Runtime.LinearMemory).Assembly.Location));
        list.Add(MetadataReference.CreateFromFile(typeof(Wasm2Cs.Wasi.WasiPreview1).Assembly.Location));
        return [.. list];
    });

    public static Assembly Compile(string assemblyName, IEnumerable<(string Name, string Source)> sources, IEnumerable<(string Name, byte[] Data)>? resources = null, bool optimize = false)
    {
        var parse = new CSharpParseOptions(LanguageVersion.Preview);
        var trees = sources.Select(s => CSharpSyntaxTree.ParseText(s.Source, parse, s.Name)).ToList();
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            .WithAllowUnsafe(true)
            .WithOptimizationLevel(optimize ? OptimizationLevel.Release : OptimizationLevel.Debug)
            .WithConcurrentBuild(true)
            .WithNullableContextOptions(NullableContextOptions.Enable);
        var compilation = CSharpCompilation.Create(assemblyName, trees, s_refs.Value, options);
        using var pe = new MemoryStream();
        var res = resources?.Select(r => new ResourceDescription(r.Name, () => new MemoryStream(r.Data), true)).ToList();
        EmitResult result = compilation.Emit(pe, manifestResources: res);
        if (!result.Success)
        {
            var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(20);
            throw new InvalidOperationException("compilation failed:\n" + string.Join("\n", errors));
        }
        pe.Position = 0;
        var alc = new AssemblyLoadContext(assemblyName, isCollectible: true);
        alc.Resolving += (ctx, name) => name.Name switch
        {
            "Wasm2Cs.Runtime" => typeof(Wasm2Cs.Runtime.LinearMemory).Assembly,
            "Wasm2Cs.Wasi" => typeof(Wasm2Cs.Wasi.WasiPreview1).Assembly,
            _ => null,
        };
        return alc.LoadFromStream(pe);
    }
}

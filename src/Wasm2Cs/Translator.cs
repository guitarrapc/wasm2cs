using Wasm2Cs.CodeGen;
using Wasm2Cs.Wasm;

namespace Wasm2Cs;

/// <summary>Entry point of the library: WebAssembly binary in, C# sources out.</summary>
public static class Translator
{
    public static TranslationResult Translate(byte[] wasm, TranslateOptions options) =>
        ModuleEmitter.Translate(Parser.Parse(wasm), options);

    /// <summary>Translates <paramref name="wasm"/> and writes the files into <paramref name="outDir"/>.</summary>
    public static TranslationResult TranslateToDirectory(byte[] wasm, string outDir, TranslateOptions options)
    {
        var result = Translate(wasm, options);
        Directory.CreateDirectory(outDir);
        foreach (var (name, text) in result.Sources) File.WriteAllText(Path.Combine(outDir, name), text);
        foreach (var (name, bytes) in result.Binaries) File.WriteAllBytes(Path.Combine(outDir, name), bytes);
        return result;
    }
}

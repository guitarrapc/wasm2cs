using Wasm2Cs.Tests.Harness;
using Xunit;
using Xunit.Abstractions;

namespace Wasm2Cs.Tests;

/// <summary>
/// Runs the WebAssembly 2.0 core test suite and the tests of later proposals, converted by wast2json into the directory named by
/// WASM2CS_SPECTEST_DIR (scripts/prepare-spectest.sh makes it). Without it the tests are skipped.
/// </summary>
public sealed class SpecTests(ITestOutputHelper output)
{
    public static string? SpecDir => Environment.GetEnvironmentVariable("WASM2CS_SPECTEST_DIR") is { Length: > 0 } d && Directory.Exists(d) ? d : null;

    public static TheoryData<string> Scripts()
    {
        var data = new TheoryData<string>();
        if (SpecDir is not { } dir)
        {
            data.Add("");
            return data;
        }
        foreach (var d in Directory.GetDirectories(dir).Order(StringComparer.Ordinal))
            data.Add(Path.GetFileName(d));
        return data;
    }

    /// <summary>
    /// Scripts with modules that use features wasm2cs does not translate yet (SIMD). Their other
    /// modules still run; in any other script an untranslatable module fails the test.
    /// </summary>
    private static readonly HashSet<string> s_partlyUnsupported = ["multi-memory.simd_memory-multi"];

    [Theory]
    [MemberData(nameof(Scripts))]
    public void Run(string name) => RunScript(name, outline: false);

    /// <summary>The same scripts with every block and loop outlined into a method of its own.</summary>
    [Theory]
    [MemberData(nameof(Scripts))]
    public void RunOutlined(string name) => RunScript(name, outline: true);

    private void RunScript(string name, bool outline)
    {
        if (name.Length == 0 || SpecDir is not { } dir)
        {
            output.WriteLine("WASM2CS_SPECTEST_DIR is not set: spec tests skipped");
            return;
        }
        var result = new SpecRunner(Path.Combine(dir, name, name + ".json")) { OutlineThreshold = outline ? 1 : 0 }.Run();
        output.WriteLine($"{name}: {result}");
        foreach (var u in result.Unsupported) output.WriteLine("unsupported: " + u);
        foreach (var f in result.Failures) output.WriteLine(f);
        if (!s_partlyUnsupported.Contains(name))
            Assert.True(result.Unsupported.Count == 0, $"{name}: untranslated modules\n" + string.Join("\n", result.Unsupported.Take(10)));
        Assert.True(result.Failures.Count == 0, $"{name}: {result}\n" + string.Join("\n", result.Failures.Take(30)));
    }
}

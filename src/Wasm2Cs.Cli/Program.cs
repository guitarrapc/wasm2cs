using System.Diagnostics;
using Wasm2Cs;
using Wasm2Cs.CodeGen;
using Wasm2Cs.Wasm;

const string Usage = """
    usage: wasm2cs -i <module.wasm> -o <output directory> [options]

    options:
      -n, --namespace <ns>        namespace of the generated code (default: Wasm)
      -c, --class <name>          name of the generated class (default: Module)
          --bounds-checks         check every memory access (for 32-bit hosts); by
                                  default wasm32 memories are guarded reservations,
                                  whose faults are traps on 64-bit Linux, macOS and
                                  Windows
          --data <inline|resource|resource-deflate>
                                  where data segments go (default: inline); resource writes
                                  <class>.data.bin, to embed with that LogicalName;
                                  resource-deflate writes it deflate-compressed as
                                  <class>.data.deflate
          --custom-section <name>=<file>
                                  also write the custom section <name> to <file>
          --internal              make the generated types internal
          --no-names              do not use the name section for method names
          --max-file-size <MiB>   approximate size of each generated file (default: 4)
          --nested-class-size <KiB>
                                  wasm code per nested class of functions, which Roslyn
                                  compiles in parallel (default: 64; 0 keeps all functions in
                                  the module's class)
          --outline <bytes>       outline blocks and loops of functions above this wasm size
                                  (default: 0, off; 16000 suits JIT-only builds)
          --table-calls <f,...>   put these functions in table 0 past its entries, in order,
                                  and make direct calls to them through those entries
          --gate <f>=<condition>  run function f only while the C# condition holds, else trap
                                  (repeatable; false keeps only the trap, and drops what only
                                  f reaches)
          --cs-overrides <file>   replace exported functions with the C# bodies a manifest
                                  lists, chosen by CPU feature (see docs/cs-overrides.md)
          --entry-exports <e,...> expose only these exported functions, and keep only the
                                  functions they, the start function and the tables reach
                                  (NONE for no export; default: every export)
          --keep-dead-funcs       translate every function, also those nothing reaches
          --step-budget           count steps, for SetStepLimit, Steps and Interrupt
          --stack-checks          trap (call stack exhausted) before a recursion overflows the
                                  host's stack
          --inline-hint <bytes>   ask the .NET compilers to inline functions of at most this
                                  many bytes of wasm (default: 0, none)
          --ordered-memory        plain loads and stores as acquire loads and release stores on
                                  arm64 hosts (x86-like ordering for threads sharing a memory)
          --loop-steps-only       with --step-budget, take steps at loop headers only (cheaper)
          --interrupt-checks      check for Interrupt at loop headers, without counting steps
                                  (cheaper; not with --step-budget)
          --outer-loop-steps <f,...>
                                  with --step-budget (or --interrupt-checks), count no step
                                  (or check) in the loops of these
                                  functions that are nested in another loop (for loops that
                                  always end, such as an interpreter's loop over a block)
          --no-opt                skip the generation-time optimizations
          --no-inline             do not inline small leaf functions into their callers
          --no-inline-calls       inline only leaves, not small functions that call out on a
                                  slow path
          --no-resume-split       no second method for the entries into the middle of a dispatch loop
          --wasi                  also generate <class>.WasiImports, which implements the
                                  wasi_snapshot_preview1 imports with Wasm2Cs.Wasi
    """;

string? input = null, output = null;
var options = new TranslateOptions();
var gates = new Dictionary<string, string>(StringComparer.Ordinal);
var customs = new List<(string Name, string File)>();
try
{
    for (int i = 0; i < args.Length; i++)
    {
        string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
        switch (args[i])
        {
            case "-i" or "--input": input = Next(); break;
            case "-o" or "--output": output = Next(); break;
            case "-n" or "--namespace": options.Namespace = Next(); break;
            case "-c" or "--class": options.ClassName = Next(); break;
            case "--bounds-checks": options.BoundsChecks = true; break;
            case "--no-bounds-checks": options.BoundsChecks = false; break; // the default
            case "--data":
                options.DataMode = Next() switch
                {
                    "inline" => DataMode.Inline,
                    "resource" => DataMode.Resource,
                    "resource-deflate" => DataMode.CompressedResource,
                    var v => throw new ArgumentException($"unknown data mode {v}"),
                };
                break;
            case "--custom-section":
                {
                    var v = Next();
                    int eq = v.IndexOf('=');
                    if (eq <= 0) throw new ArgumentException("--custom-section takes <name>=<file>");
                    customs.Add((v[..eq], v[(eq + 1)..]));
                    break;
                }
            case "--internal": options.Public = false; break;
            case "--no-names": options.UseNames = false; break;
            case "--outline": options.OutlineThreshold = int.Parse(Next()); break;
            case "--table-calls": options.TableCalls = Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries); break;
            case "--gate":
                {
                    string g = Next();
                    int eq = g.IndexOf('=');
                    if (eq <= 0 || eq == g.Length - 1) throw new ArgumentException("--gate takes <function>=<condition>");
                    gates[g[..eq]] = g[(eq + 1)..];
                    break;
                }
            case "--cs-overrides": options.CsOverrides = CsOverrideManifest.Load(Next()); break;
            case "--wasi": options.Wasi = true; break;
            case "--step-budget": options.StepBudget = true; break;
            case "--stack-checks": options.StackChecks = true; break;
            case "--inline-hint": options.InlineHintBytes = int.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
            case "--ordered-memory": options.OrderedMemory = true; break;
            case "--interrupt-checks": options.InterruptChecks = true; break;
            case "--loop-steps-only": options.StepsAtLoopsOnly = true; break;
            case "--outer-loop-steps": options.OuterLoopSteps = Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries); break;
            case "--no-opt": options.Optimize = false; break;
            case "--no-inline": options.Inline = false; break;
            case "--no-inline-calls": options.InlineCalls = false; break;
            case "--no-resume-split": options.SplitResumeEntries = false; break;
            case "--entry-exports":
                {
                    var v = Next();
                    options.EntryExports = v == "NONE" ? [] : v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    break;
                }
            case "--keep-dead-funcs": options.KeepDeadFunctions = true; break;
            case "--max-file-size": options.MaxFileChars = int.Parse(Next()) << 20; break;
            case "--nested-class-size": options.NestedClassBytes = int.Parse(Next()) << 10; break;
            case "-h" or "--help": Console.WriteLine(Usage); return 0;
            default: throw new ArgumentException($"unknown argument {args[i]}");
        }
    }
    if (input == null || output == null) throw new ArgumentException("-i and -o are required");
    options.Gates = gates;
}
catch (ArgumentException e)
{
    Console.Error.WriteLine("wasm2cs: " + e.Message);
    Console.Error.WriteLine(Usage);
    return 2;
}

var sw = Stopwatch.StartNew();
var bytes = File.ReadAllBytes(input);
var module = Parser.Parse(bytes);
foreach (var (name, file) in customs)
{
    var section = module.Customs.FirstOrDefault(c => c.Name == name) ?? throw new InvalidOperationException($"no custom section {name}");
    File.WriteAllBytes(file, module.CustomSectionBytes(section).ToArray());
}
var result = ModuleEmitter.Translate(module, options);
Directory.CreateDirectory(output);
foreach (var (name, text) in result.Sources) File.WriteAllText(Path.Combine(output, name), text);
foreach (var (name, data) in result.Binaries) File.WriteAllBytes(Path.Combine(output, name), data);
long chars = result.Sources.Values.Sum(s => (long)s.Length);
Console.Error.WriteLine($"wasm2cs: {module.Functions.Count} functions ({result.DeadFunctions} dead, left out{(options.StackChecks ? $", {result.StackCheckedFunctions} with a stack check" : "")}) -> {result.Sources.Count} files, {chars / 1024} KiB of C# in {sw.Elapsed.TotalSeconds:F1}s");
return 0;

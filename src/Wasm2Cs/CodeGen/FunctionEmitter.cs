using System.Globalization;
using System.Text;
using Wasm2Cs.Wasm;

namespace Wasm2Cs.CodeGen;

/// <summary>
/// Translates one function body into a C# static method.
/// </summary>
/// <remarks>
/// The wasm operand stack is kept at translation time as C# expressions. Expressions without side
/// effects (constants, local reads, arithmetic that cannot trap) are folded into the expressions
/// that consume them; anything with an effect or that can trap is assigned at once to the temp of
/// its stack depth (<c>i3</c>, <c>j3</c>, … by depth and type). Control flow becomes labels and
/// <c>goto</c>; at every block boundary the stack lives in its depth temps, which is where branch
/// values are copied.
///
/// Invariant: an entry at depth <c>e</c> only reads temps of depth ≥ <c>e</c>. Writing the temp of
/// depth <c>d</c> therefore can only affect entries below it, which are materialized first.
/// </remarks>
internal sealed class FunctionEmitter
{
    private const int MaxExprLength = 360;

    private readonly ModuleEmitter _mod;
    private readonly Module _m;
    private readonly int _funcIndex;
    private readonly bool _outerLoopSteps;
    private readonly FuncType _type;
    private readonly ValType[] _localTypes;
    private readonly byte[] _code;
    private readonly int _end;
    private int _pos;

    private StringBuilder _sb = new();
    private readonly List<Val> _stack = [];
    private readonly List<Ctrl> _ctrls = [];
    private readonly SortedSet<string> _temps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ValType> _tempTypes = [];
    private readonly HashSet<int> _memsUsed = [];
    private bool _unreachable;
    private bool _tailCalls;
    private bool _delegateToCaller;

    /// <summary>The functions this body calls directly or takes a reference to (<c>ref.func</c>), in
    /// the code it emits: the edges of the call graph that dead-code elimination walks.</summary>
    internal HashSet<int> Uses { get; } = [];

    /// <summary>Whether the code this body emits calls a function it does not name (through a
    /// table or a reference) or an import: the calls a recursion may pass through unseen by
    /// <see cref="Uses"/>.</summary>
    internal bool CallsOut { get; private set; }

    /// <summary>Stands, in each method of a function, for its stack check (<see cref="TranslateOptions.StackChecks"/>),
    /// which the module emitter writes or drops once it knows the call graph.</summary>
    internal const string StackCheckMarker = "\u0001SC\u0001\n";

    /// <summary>The functions this body takes a reference to (<c>ref.func</c>): each needs a
    /// <c>FuncRef</c> when the body is kept.</summary>
    internal HashSet<int> Refs { get; } = [];

    /// <summary>Stands for the method a tail call to function N runs, known once every function is translated.</summary>
    internal const string TailEntryMarker = "\u0001TE";
    private int _labels;

    // Outlining: blocks and loops (by the offset of their opcode) emitted as methods of their own.
    private HashSet<int> _outline = [];
    private int _noOutlineAt = -1;
    private readonly List<Region> _regions = [];
    private int _regionCount;
    private readonly StringBuilder _extra = new();
    private readonly SortedSet<string> _frameVars = new(StringComparer.Ordinal);
    private const string SyncMarker = "\u0001SYNC\u0001";
    private const string MemsMarker = "\u0001MEMS\u0001";

    /// <summary>A block or loop being emitted as a method of its own.</summary>
    private sealed class Region
    {
        public int Boundary;              // _ctrls below this index are outside the region
        public string Name = "";
        public readonly List<Ctrl> Exits = []; // outside targets, exit code = index + 1
        public bool Returns;              // the region returns from the function (exit code -1)

        public int ExitCode(Ctrl target)
        {
            int i = Exits.IndexOf(target);
            if (i < 0) { Exits.Add(target); i = Exits.Count - 1; }
            return i + 1;
        }
    }

    private readonly struct Val(string expr, ValType type, string[] refs, bool isBool = false, bool isConst = false)
    {
        public readonly string Expr = expr;
        public readonly ValType Type = type;
        public readonly string[] Refs = refs;
        public readonly bool IsBool = isBool;
        public readonly bool IsConst = isConst;
    }

    private enum CtrlKind { Func, Block, Loop, If, Try, TryTable }

    private sealed class Ctrl
    {
        public CtrlKind Kind;
        public int Height;
        public ValType[] Params = [];
        public ValType[] Results = [];
        public string Label = "";
        public string ElseLabel = "";
        public bool Targeted;
        public bool ElseSeen;
        public bool Dead;
        public string[]? SavedParams;
        // Exception handling.
        public bool InCatch;              // a legacy try past its first catch
        public string ExnVar = "";        // the exception the current catch caught (rethrow)
        public bool HasCatch;
        public bool FallsOut;             // a section of a legacy try reaches its end
        public bool DelegateTarget;       // a delegate sends exceptions here
        public List<(byte Kind, int Tag, Ctrl Target)>? Catches; // try_table
        // A loop that starts with a br_table on a local (a dispatch loop): the local, the target of
        // each index and the default.
        public string? DispatchLocal;
        // A loop that takes no step (nested in another, TranslateOptions.OuterLoopSteps).
        public bool NoStep;
        // Loop: the number of lines written before its start (Select).
        public int LineStart;
        public Ctrl[] DispatchTargets = [];
        public Ctrl? DispatchDefault;
        public int TryId => int.Parse(Label.AsSpan(1), CultureInfo.InvariantCulture) + 1;
        public ValType[] BranchTypes => Kind == CtrlKind.Loop ? Params : Results;
    }

    public FunctionEmitter(ModuleEmitter mod, int funcIndex)
    {
        _mod = mod;
        _m = mod.Module;
        _funcIndex = funcIndex;
        _outerLoopSteps = mod.OuterLoopStepFuncs.Contains(funcIndex);
        var f = _m.Functions[funcIndex - _m.ImportedFuncCount];
        _type = _m.Types[f.TypeIndex];
        _localTypes = [.. _type.Params, .. f.Locals];
        _code = _m.Bytes;
        _pos = f.BodyStart;
        _end = f.BodyEnd;
        if (mod.Passes && Opt.Optimizer.Run(_m, funcIndex, f, mod.Inliner, mod.Options.StepBudget, mod.Options.BoundsChecks && mod.Options.ElideCoveredChecks, mod.Returns) is { } opt)
        {
            _code = opt.Code;
            _pos = 0;
            _end = opt.Code.Length;
            _localTypes = [.. _type.Params, .. opt.Locals];
        }
    }

    public string Emit()
    {
        _ctrls.Add(new Ctrl { Kind = CtrlKind.Func, Height = 0, Results = _type.Results });
        if (_mod.Options.OutlineThreshold > 0 && _end - _pos > _mod.Options.OutlineThreshold && _mod.Gates.GetValueOrDefault(_funcIndex) != "false")
            _outline = SelectRegions(_mod.Options.OutlineThreshold);
        var r = new WasmReader(_code.AsSpan(0, _end), _pos);
        while (_ctrls.Count > 0) Step(ref r);
        if (r.Position != _end) throw new WasmFormatException($"function {_funcIndex}: code after the final end");

        var outSb = new StringBuilder(_sb.Length + 1024);
        string name = _mod.FuncName(_funcIndex);
        if (_mod.Gates.TryGetValue(_funcIndex, out string? gate))
        {
            string trap = "throw W.Unreachable();";
            if (gate == "false")
            {
                // The trap alone: what only the body called or referred to is left out.
                _sb.Clear().Append("            ").Append(trap).Append('\n');
                Uses.Clear();
                Refs.Clear();
                Method(outSb, name, null);
            }
            else Method(outSb, name, "            if (!(" + gate + ")) " + trap + "\n");
            return Finish(outSb);
        }
        // A function a dispatch loop starts: the method calls reach takes the entries from the top
        // and hands the others to a copy with every entry (see TranslateOptions.SplitResumeEntries).
        if (_mod.Options.Optimize && _mod.Options.SplitResumeEntries && _regionCount == 0 && !_tailCalls && !_delegateToCaller
            && !_mod.Overrides.ContainsKey(_funcIndex) && _type.Params.Length > 0 && _type.Params[0] == ValType.I32
            && ResumeSplit(_sb.ToString()) is { } split)
        {
            string all = name + ResumeSuffix;
            var sbAll = _sb;
            _sb = new StringBuilder(split.Body);
            string call = all + "(m" + ArgList() + ")";
            Method(outSb, name, "            if (!(" + split.Test + ")) " + (_type.Results.Length == 0 ? "{ " + call + "; return; }" : "return " + call + ";") + "\n");
            _sb = sbAll;
            Method(outSb, all, "");
            return Finish(outSb);
        }
        Method(outSb, name, null);
        return Finish(outSb);
    }

    /// <summary>The suffix of the method with every entry of a function split by <see cref="ResumeSplit"/>.</summary>
    internal const string ResumeSuffix = "__resume";

    private string ArgList()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < _type.Params.Length; i++) sb.Append(", l").Append(i.ToString(CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    private string Finish(StringBuilder outSb)
    {
        string reloads = SizeReloads();
        outSb.Replace(ReloadMarker + "\n", reloads.Length > 0 ? "           " + reloads + "\n" : "");
        return outSb.ToString();
    }

    /// <summary>
    /// The body without the entries into the middle of the function, and the test of the first
    /// parameter that keeps the rest, for a body that starts with a dispatch loop on it (only
    /// assignments without calls before) whose label no jump targets, when one of the entries it
    /// leaves out is inside a loop (a backward jump spans it); otherwise null.
    /// </summary>
    internal static (string Body, string Test)? ResumeSplit(string body)
    {
        var lines = body.Split('\n');
        int sw = -1;
        for (int i = 0; i < lines.Length; i++)
        {
            string t = lines[i].Trim();
            if (t == "switch (l0)") { sw = i; break; }
            if (t.Length == 0) continue;
            // Before it: the label of the loop (and the step it takes), and assignments that call nothing.
            if (t.EndsWith(":;", StringComparison.Ordinal) || t == StepLine) continue;
            if (t.Contains('(') || !t.EndsWith(';') || !t.Contains(" = ", StringComparison.Ordinal) || t.Contains("goto", StringComparison.Ordinal)) return null;
        }
        int lbl = sw - 1;
        if (lbl >= 0 && lines[lbl].Trim() == StepLine) lbl--;
        if (sw < 1 || lbl < 0 || !lines[lbl].Trim().EndsWith(":;", StringComparison.Ordinal)) return null;
        string loopLabel = lines[lbl].Trim()[..^2];
        if (body.Contains("goto " + loopLabel + ";", StringComparison.Ordinal)) return null;
        string indent = lines[sw][..(lines[sw].Length - lines[sw].TrimStart().Length)];
        if (sw + 1 >= lines.Length || lines[sw + 1] != indent + "{") return null;
        // The cases: "case a: case b:", "{", "goto L;", "}"; then "default:" the same way; then "}".
        var groups = new List<(int[]? Values, string Target, int Start)>();
        int k = sw + 2;
        while (k + 3 < lines.Length && lines[k] != indent + "}")
        {
            string head = lines[k].Trim();
            if (lines[k + 1] != indent + "{" || lines[k + 3] != indent + "}") return null;
            string g = lines[k + 2].Trim();
            if (!g.StartsWith("goto ", StringComparison.Ordinal) || !g.EndsWith(';')) return null;
            string target = g[5..^1];
            if (head == "default:")
            {
                groups.Add((null, target, k));
            }
            else
            {
                var vals = new List<int>();
                foreach (var part in head.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!part.StartsWith("case ", StringComparison.Ordinal) || !int.TryParse(part.AsSpan(5), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int v)) return null;
                    vals.Add(v);
                }
                groups.Add(([.. vals], target, k));
            }
            k += 4;
        }
        if (k >= lines.Length || lines[k] != indent + "}") return null;
        int end = k;
        var entry = groups.FirstOrDefault(x => x.Values != null && x.Values.Contains(0));
        if (entry.Values == null) return null;
        // Labels and backward jumps after the switch.
        var at = new Dictionary<string, int>();
        for (int i = end + 1; i < lines.Length; i++)
        {
            string t = lines[i].Trim();
            if (t.EndsWith(":;", StringComparison.Ordinal) && t.Length > 2 && IsIdentifier(t[..^2])) at[t[..^2]] = i;
        }
        var spans = new List<(int From, int To)>();
        for (int i = end + 1; i < lines.Length; i++)
        {
            int g = lines[i].IndexOf("goto ", StringComparison.Ordinal);
            while (g >= 0)
            {
                int semi = lines[i].IndexOf(';', g);
                if (semi < 0) break;
                if (at.TryGetValue(lines[i][(g + 5)..semi], out int to) && to <= i) spans.Add((to, i));
                g = lines[i].IndexOf("goto ", semi, StringComparison.Ordinal);
            }
        }
        var kept = new List<int>();
        bool inLoop = false;
        var sb = new StringBuilder();
        for (int i = 0; i < sw + 2; i++) sb.Append(lines[i]).Append('\n');
        foreach (var (values, target, start) in groups)
        {
            bool keep = values == null || target == entry.Target;
            if (!keep && at.TryGetValue(target, out int line) && spans.Any(s => s.From <= line && line <= s.To)) inLoop = true;
            if (!keep) continue;
            if (values != null) kept.AddRange(values);
            for (int i = start; i < start + 4; i++) sb.Append(lines[i]).Append('\n');
        }
        if (!inLoop) return null;
        for (int i = end; i < lines.Length; i++)
        {
            sb.Append(lines[i]);
            if (i < lines.Length - 1) sb.Append('\n');
        }
        string test = string.Join(" || ", kept.Select(v => "l0 == " + v.ToString(CultureInfo.InvariantCulture)));
        return (sb.ToString(), test);
    }

    /// <summary>Writes the method <paramref name="name"/>: its signature, locals, prologue and body (<see cref="_sb"/>).</summary>
    private void Method(StringBuilder outSb, string name, string? guard)
    {
        if (_mod.Overrides.ContainsKey(_funcIndex))
        {
            if (_tailCalls) throw new WasmFormatException($"C# overrides: \"{_mod.Overrides[_funcIndex].Label}\" makes tail calls");
            name += CsOverrides.WasmSuffix;
        }
        if (_tailCalls)
        {
            _mod.TailFuncs.TryAdd(_funcIndex, true);
            EmitTailWrapper(outSb, name);
            name += ModuleEmitter.TailBodySuffix;
        }
        // Small functions that call others are left to the .NET compilers to inline (the
        // translator's own inlining takes leaves): on their own they pass over most of them.
        if (!_tailCalls && _regionCount == 0 && guard == null && _end - _pos <= _mod.Options.InlineHintBytes)
            outSb.Append("    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]\n");
        outSb.Append("    internal static ").Append(ModuleEmitter.ReturnType(_type.Results)).Append(' ').Append(name).Append('(');
        outSb.Append(_mod.ClassName).Append(" m");
        for (int i = 0; i < _type.Params.Length; i++)
            outSb.Append(", ").Append(ModuleEmitter.CsType(_type.Params[i])).Append(" l").Append(i);
        outSb.Append(")\n    {\n        unchecked\n        {\n");
        // Before anything else (a step included): the entries the method leaves to its copy.
        if (guard != null) outSb.Append(guard);
        // Locals.
        for (int i = _type.Params.Length; i < _localTypes.Length; i++)
        {
            var t = _localTypes[i];
            outSb.Append("            ").Append(ModuleEmitter.CsType(t)).Append(" l").Append(i).Append(" = ").Append(ModuleEmitter.Zero(t)).Append(";\n");
        }
        foreach (var group in _temps.GroupBy(t => _tempTypes[t]))
        {
            outSb.Append("            ").Append(ModuleEmitter.CsType(group.Key)).Append(' ');
            outSb.Append(string.Join(", ", group.Select(t => t + " = " + ModuleEmitter.Zero(group.Key))));
            outSb.Append(";\n");
        }
        string mems = MemoryDeclarations();
        outSb.Append(mems);
        if (_mod.Options.StackChecks) outSb.Append(StackCheckMarker);
        if (_mod.Options.StepBudget && _mod.Options.StepsAtLoopsOnly)
        {
            // No step at the entry: the loop headers take them, in the instance or in a local.
            if (LocalSteps && _sb.ToString().Contains(StepLine, StringComparison.Ordinal)) outSb.Append("            long __sl = m.__stepsLeft;\n");
            else if (LocalSteps) DropStepSync();
        }
        else if (_mod.Options.StepBudget)
        {
            if (_sb.ToString().Contains(StepLine, StringComparison.Ordinal))
            {
                outSb.Append("            long __sl = m.__stepsLeft;\n            ").Append(StepLine).Append('\n');
            }
            else
            {
                // No loop: the one step at the entry, taken in the instance, and nothing to keep.
                outSb.Append("            ").Append(InstanceStepLine).Append('\n');
                DropStepSync();
            }
        }
        if (_regionCount > 0) outSb.Append("            ").Append(FrameName).Append(" f = default;\n");
        if (_delegateToCaller)
        {
            // A delegate to the caller: the exception leaves the function as if thrown by the call.
            outSb.Append("            try\n            {\n").Append(_sb);
            outSb.Append("            }\n            catch (WasmException exf) when (exf.Delegate == -1) { exf.Delegate = 0; throw; }\n");
        }
        else
        {
            outSb.Append(_sb);
        }
        outSb.Append("        }\n    }\n");
        if (_regionCount > 0)
        {
            outSb.Append(_extra.Replace(MemsMarker, mems));
            outSb.Append("    internal struct ").Append(FrameName).Append("\n    {\n");
            foreach (var v in _frameVars)
                outSb.Append("        public ").Append(ModuleEmitter.CsType(VarType(v))).Append(' ').Append(v).Append(";\n");
            for (int i = 0; i < _type.Results.Length; i++)
                outSb.Append("        public ").Append(ModuleEmitter.CsType(_type.Results[i])).Append(" ret").Append(i).Append(";\n");
            outSb.Append("    }\n");
        }
    }

    /// <summary>
    /// Takes a step (<see cref="TranslateOptions.StepBudget"/>). A function keeps the steps left in
    /// a local, which .NET can keep in a register through a loop: it reads them from the instance
    /// at its entry and after each call, and writes them back before each call, return and throw
    /// (<see cref="StepSync"/>), so that a callee, a host function and the caller see them.
    /// </summary>
    private const string StepLine = "if (--__sl < 0) __sl = m.__steps.Next(__sl, ref m.__stepsLeft);";

    private const string StepStore = "m.__stepsLeft = __sl;", StepLoad = "__sl = m.__stepsLeft;";

    /// <summary>
    /// The test of a loop header with interrupt checks (<see cref="TranslateOptions.InterruptChecks"/>):
    /// a read of a flag, and a trap when the host has interrupted the code.
    /// </summary>
    private const string InterruptLine = "if (m.__steps.InterruptPending) m.__steps.TakeInterrupt();";

    /// <summary>What a loop header runs: a step, an interrupt check, or nothing.</summary>
    private string? LoopCheck => _mod.Options.StepBudget ? (LocalSteps ? StepLine : InstanceStepLine) : _mod.Options.InterruptChecks ? InterruptLine : null;

    /// <summary>
    /// The function keeps the steps left in a local (synced around calls): always with a step budget,
    /// unless steps are taken at loop headers only (<see cref="TranslateOptions.StepsAtLoopsOnly"/>),
    /// where only the functions of <see cref="TranslateOptions.OuterLoopSteps"/> keep one.
    /// </summary>
    private bool LocalSteps => _mod.Options.StepBudget && (!_mod.Options.StepsAtLoopsOnly || _outerLoopSteps);

    /// <summary>The step of a function without loops, which keeps no local.</summary>
    private const string InstanceStepLine = "if (--m.__stepsLeft < 0) m.__steps.Out(ref m.__stepsLeft);";

    /// <summary>Takes the writes and rereads of the local out of the body of a function without loops.</summary>
    private void DropStepSync()
    {
        var lines = _sb.ToString().Split('\n');
        var sb = new StringBuilder(_sb.Length);
        foreach (var line in lines)
        {
            string t = line.Trim();
            if (t == StepStore || t == StepLoad) continue;
            sb.Append(line.Replace(" " + StepStore, "").Replace(StepLoad + " ", "")).Append('\n');
        }
        sb.Length--; // the split's last piece had no newline
        _sb.Clear().Append(sb);
    }

    /// <summary>
    /// Has a statement of the function's body write the steps left back to the instance before it
    /// where it may call or leave the function, and read them again after it where it may call.
    /// Returns the statement, rewritten where the store or the reread has to go inside it.
    /// </summary>
    private string StepSync(string s, out bool reload)
    {
        reload = false;
        string t = s.TrimStart();
        if (t.StartsWith(StepLine, StringComparison.Ordinal) || t == StepStore || t == StepLoad) return s;
        bool calls = MayCall(t);
        bool leaves = HasWord(t, "return") || HasWord(t, "throw");
        if (!calls && !leaves) return s;
        if (t.StartsWith("case ", StringComparison.Ordinal) || t.StartsWith("default:", StringComparison.Ordinal))
        {
            // A `case n:` or `default:` label: the store goes after it.
            int colon = s.IndexOf(':');
            s = s[..(colon + 1)] + " " + StepStore + s[(colon + 1)..];
        }
        else if (!EndsWithLine(StepStore))
        {
            _sb.Append("            ").Append(StepStore).Append('\n');
        }
        // Calls are statements of their own (PushEffect): a condition or a switch has none.
        if (calls && (t.EndsWith(';') || t.EndsWith('}')) && !t.StartsWith("return", StringComparison.Ordinal) && !t.StartsWith("throw", StringComparison.Ordinal))
        {
            reload = true;
            // A conditional jump with a call in its condition rereads them on the jump too.
            if (t.StartsWith("if (", StringComparison.Ordinal) && t.EndsWith(';') && s.LastIndexOf(") goto ", StringComparison.Ordinal) is int g and > 0)
                s = s[..(g + 1)] + " { " + StepLoad + " " + s[(g + 2)..] + " }";
        }
        return s;
    }

    /// <summary>Whether the last line emitted is <paramref name="line"/>.</summary>
    private bool EndsWithLine(string line)
    {
        int n = line.Length + 1;
        if (_sb.Length < n || _sb[^1] != '\n') return false;
        for (int i = 0; i < line.Length; i++)
            if (_sb[_sb.Length - n + i] != line[i]) return false;
        return true;
    }

    private static bool HasWord(string s, string word)
    {
        for (int i = s.IndexOf(word, StringComparison.Ordinal); i >= 0; i = s.IndexOf(word, i + 1, StringComparison.Ordinal))
        {
            bool before = i == 0 || !(char.IsAsciiLetterOrDigit(s[i - 1]) || s[i - 1] == '_' || s[i - 1] == '.');
            int e = i + word.Length;
            bool after = e == s.Length || !(char.IsAsciiLetterOrDigit(s[e]) || s[e] == '_');
            if (before && after) return true;
        }
        return false;
    }

    /// <summary>
    /// Whether a bounds-checked memory keeps its size in a local (<c>S</c>): one that is not shared,
    /// so only a call of this thread grows it.
    /// </summary>
    private bool SizeInLocal(int mem) => _mod.Options.Optimize && !_m.MemoryOf(mem).Shared;

    /// <summary>Rereads the sizes kept in locals: replaced at the end with the memories used.</summary>
    private const string ReloadMarker = "\u0001RELOAD\u0001";

    private string SizeReloads()
    {
        var sb = new StringBuilder();
        foreach (int mem in _memsUsed.Order())
        {
            if (!_mod.Options.BoundsChecks || !SizeInLocal(mem)) continue;
            string n = mem == 0 ? "" : mem.ToString(CultureInfo.InvariantCulture);
            sb.Append(" S").Append(n).Append(" = m.Mem").Append(mem).Append(".Size;");
        }
        return sb.ToString();
    }

    private string MemoryDeclarations()
    {
        var sb = new StringBuilder();
        foreach (int mem in _memsUsed.Order())
        {
            string n = mem == 0 ? "" : mem.ToString(CultureInfo.InvariantCulture);
            if (!_mod.Options.BoundsChecks && _m.MemoryOf(mem).Is64)
            {
                // A guarded memory64: its base, and the limit its addresses are compared with.
                sb.Append("            byte* M").Append(n).Append(" = m.Mem").Append(mem).Append(".Base;\n");
                sb.Append("            ulong L").Append(n).Append(" = m.Mem").Append(mem).Append(".Limit;\n");
                continue;
            }
            if (_mod.Options.BoundsChecks && SizeInLocal(mem))
            {
                // A memory no other thread grows: its base, and its size, reread after every call.
                sb.Append("            byte* M").Append(n).Append(" = m.Mem").Append(mem).Append(".Base;\n");
                sb.Append("            ulong S").Append(n).Append(" = m.Mem").Append(mem).Append(".Size;\n");
            }
            else if (_mod.Options.BoundsChecks)
                sb.Append("            var M").Append(mem == 0 ? "" : mem).Append(" = m.Mem").Append(mem).Append(";\n");
            else
                sb.Append("            byte* M").Append(mem == 0 ? "" : mem).Append(" = m.Mem").Append(mem).Append(".Base;\n");
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------ outlining

    private string FrameName => _mod.FuncName(_funcIndex) + "_Frame";
    private const string RegionExit = "Lexit";

    private void Step(ref WasmReader r)
    {
        if (r.AtEnd) throw new WasmFormatException($"function {_funcIndex}: unexpected end of body");
        if (!_unreachable && _outline.Count > 0 && r.Position != _noOutlineAt && _outline.Contains(r.Position))
            EmitRegion(ref r);
        else
            Instr(ref r);
    }

    private ValType VarType(string v) =>
        _tempTypes.TryGetValue(v, out var t) ? t : _localTypes[int.Parse(v.AsSpan(1), CultureInfo.InvariantCulture)];

    /// <summary>The depth of a stack temp (i3, j12, ...), or null for a local or a saved parameter.</summary>
    private int? TempDepth(string v) =>
        v.Length >= 2 && v[0] is 'i' or 'j' or 'f' or 'd' or 'r' && _tempTypes.ContainsKey(v)
            && int.TryParse(v.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int d) ? d : null;

    /// <summary>The variables a piece of emitted code assigns (<c>x = ...</c>).</summary>
    private static HashSet<string> WrittenIn(string code, List<string> vars)
    {
        var set = vars.ToHashSet();
        var written = new HashSet<string>(StringComparer.Ordinal);
        int i = 0;
        while ((i = code.IndexOf(" = ", i, StringComparison.Ordinal)) >= 0)
        {
            int e = i, s = e;
            while (s > 0 && (char.IsAsciiLetterOrDigit(code[s - 1]) || code[s - 1] == '_')) s--;
            if (s < e && (s == 0 || code[s - 1] != '.'))
            {
                string id = code[s..e];
                if (set.Contains(id)) written.Add(id);
            }
            i += 3;
        }
        return written;
    }

    /// <summary>The locals and temps a piece of emitted code names, in order.</summary>
    private List<string> VarsIn(string code)
    {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        int i = 0;
        while (i < code.Length)
        {
            char ch = code[i];
            if (char.IsAsciiLetter(ch) || ch == '_')
            {
                int s = i;
                while (i < code.Length && (char.IsAsciiLetterOrDigit(code[i]) || code[i] == '_')) i++;
                if (s > 0 && code[s - 1] == '.') continue; // a member, as in f.l3 or m.Mem0
                var id = code.AsSpan(s, i - s);
                if (id.Length >= 2 && id[0] == 'l' && int.TryParse(id[1..], NumberStyles.None, CultureInfo.InvariantCulture, out int x) && x < _localTypes.Length)
                    found.Add(id.ToString());
                else if (_temps.Contains(id.ToString()))
                    found.Add(id.ToString());
            }
            else if (char.IsAsciiDigit(ch))
            {
                while (i < code.Length && (char.IsAsciiLetterOrDigit(code[i]) || code[i] == '_' || code[i] == '.')) i++;
            }
            else if (ch == '"')
            {
                i++;
                while (i < code.Length && code[i] != '"') i += code[i] == '\\' ? 2 : 1;
                i++;
            }
            else i++;
        }
        return [.. found];
    }

    /// <summary>
    /// Emits the block or loop that starts at the reader as a method of its own, and a call to it
    /// here. The function's locals and temps reach it through a frame struct passed by reference:
    /// the caller stores those the region names before the call and loads them after. A branch out
    /// of the region returns its target's exit code, which the caller turns into the branch.
    /// </summary>
    private void EmitRegion(ref WasmReader r)
    {
        MaterializeAll();
        var reg = new Region { Boundary = _ctrls.Count, Name = _mod.FuncName(_funcIndex) + "_o" + (_regionCount++).ToString(CultureInfo.InvariantCulture) };
        var outer = _sb;
        var sb = new StringBuilder();
        _sb = sb;
        ForgetAll();
        _lastLine = null;
        _regions.Add(reg);
        _noOutlineAt = r.Position;
        Instr(ref r);
        _noOutlineAt = -1;
        // Stack temps are named by depth: the region reads none below its parameters' depth but
        // those of its parameters, and leaves for its caller only its results and the values of
        // branches out of it, all below its results' depth.
        var head = _ctrls[reg.Boundary];
        int inLimit = head.Height + head.Params.Length, outLimit = head.Height + head.Results.Length;
        while (_ctrls.Count > reg.Boundary) Step(ref r);
        bool falls = !_unreachable;
        if (falls) Line("rc = 0;");
        else Line("throw W.Unreachable();");
        Line(RegionExit + ":;");
        Line(SyncMarker + "return rc;");
        _regions.RemoveAt(_regions.Count - 1);
        _sb = outer;
        ForgetAll();
        _lastLine = null;

        string body = sb.ToString();
        var vars = VarsIn(body);
        var written = WrittenIn(body, vars);
        foreach (var exit in reg.Exits) outLimit = Math.Max(outLimit, exit.Height + exit.BranchTypes.Length);
        var copyIn = vars.Where(v => TempDepth(v) is not int d || d < inLimit).ToList();
        var copyOut = vars.Where(v => written.Contains(v) && (TempDepth(v) is not int d || d < outLimit)).ToList();
        _frameVars.UnionWith(copyIn);
        _frameVars.UnionWith(copyOut);
        string store = string.Concat(copyIn.Select(v => "f." + v + " = " + v + "; "));
        string load = string.Concat(copyOut.Select(v => v + " = f." + v + "; "));
        body = body.Replace(SyncMarker, string.Concat(copyOut.Select(v => "f." + v + " = " + v + "; ")));
        var copyInSet = copyIn.ToHashSet();

        _extra.Append("    internal static int ").Append(reg.Name).Append('(').Append(_mod.ClassName).Append(" m, ref ").Append(FrameName).Append(" f)\n    {\n        unchecked\n        {\n");
        foreach (var v in vars)
        {
            var t = VarType(v);
            _extra.Append("            ").Append(ModuleEmitter.CsType(t)).Append(' ').Append(v).Append(" = ")
                .Append(copyInSet.Contains(v) ? "f." + v : ModuleEmitter.Zero(t)).Append(";\n");
        }
        _extra.Append("            int rc;\n");
        if (LocalSteps) _extra.Append("            long __sl = m.__stepsLeft;\n");
        _extra.Append(MemsMarker).Append(body).Append("        }\n    }\n");

        string code = "rc" + reg.Name[(reg.Name.LastIndexOf('_') + 2)..];
        if (store.Length > 0) Line(store.TrimEnd());
        Line("int " + code + " = " + reg.Name + "(m, ref f);");
        if (load.Length > 0) Line(load.TrimEnd());
        if (reg.Exits.Count > 0 || reg.Returns)
        {
            Line("switch (" + code + ")");
            Line("{");
            for (int i = 0; i < reg.Exits.Count; i++)
                Line("case " + (i + 1).ToString(CultureInfo.InvariantCulture) + ": " + JumpTo(reg.Exits[i]));
            if (reg.Returns) Line("case -1: " + JumpTo(_ctrls[0]));
            Line("}");
        }
    }

    /// <summary>
    /// The jump to a target after a region returned its exit code: the region has already put
    /// the branch values (or the function's results) in place.
    /// </summary>
    private string JumpTo(Ctrl target)
    {
        if (_regions.Count > 0 && _ctrls.IndexOf(target) < _regions[^1].Boundary)
        {
            var reg = _regions[^1];
            // Every exit shares the region's one epilogue, which stores the frame: braced, since a
            // br_if puts this on one line.
            string code = target.Kind == CtrlKind.Func ? "-1" : reg.ExitCode(target).ToString(CultureInfo.InvariantCulture);
            if (target.Kind == CtrlKind.Func) reg.Returns = true;
            return "{ rc = " + code + "; goto " + RegionExit + "; }";
        }
        if (target.Kind == CtrlKind.Func)
        {
            int n = _type.Results.Length;
            if (n == 0) return "return;";
            if (n == 1) return "return f.ret0;";
            return "return (" + string.Join(", ", Enumerable.Range(0, n).Select(i => "f.ret" + i.ToString(CultureInfo.InvariantCulture))) + ");";
        }
        target.Targeted = true;
        return "goto " + target.Label + ";";
    }

    private sealed class Node(int start, byte op)
    {
        public readonly int Start = start;
        public readonly byte Op = op;
        public int End;
        public readonly List<Node> Children = [];
        public int Size => End - Start;
    }

    /// <summary>Picks the blocks and loops to outline.</summary>
    private HashSet<int> SelectRegions(int threshold)
    {
        var chosen = new HashSet<int>();
        var root = new Node(_pos, 0);
        var open = new List<Node> { root };
        var r = new WasmReader(_code.AsSpan(0, _end), _pos);
        try
        {
            while (!r.AtEnd && open.Count > 0)
            {
                int at = r.Position;
                byte op = r.ReadByte();
                switch (op)
                {
                    case 0x02: case 0x03: case 0x04:
                        {
                            r.SkipBlockType();
                            open.Add(new Node(at, op));
                            break;
                        }
                    case 0x05: break;
                    case 0x06: case 0x07: case 0x08: case 0x09: case 0x0A: case 0x18: case 0x19: case 0x1F:
                        // Exception handling: catch blocks and rethrow need the try they belong to
                        // in the same method, so such functions are not outlined.
                        return [];
                    case 0x0B:
                        {
                            var n = open[^1];
                            open.RemoveAt(open.Count - 1);
                            n.End = r.Position;
                            if (open.Count > 0) open[^1].Children.Add(n);
                            break;
                        }
                    default: SkipImmediates(op, ref r); break;
                }
            }
        }
        catch (NotSupportedException)
        {
            return [];
        }
        if (threshold <= 1)
        {
            // Every block and loop: the stress mode of the tests.
            Every(root);
            return chosen;
        }
        // Greedy, largest first: whole loops and blocks that fit under the threshold move out in
        // one piece (so a hot loop runs inside one call), until what is left fits too. A chosen
        // node's descendants are not considered: regions do not nest.
        var nodes = new List<Node>();
        Collect(root, nodes);
        nodes.Sort((x, y) => y.Size.CompareTo(x.Size));
        var inside = new HashSet<Node>();
        int left = root.Size;
        foreach (var n in nodes)
        {
            if (left <= threshold) break;
            if (n.Size > threshold || n.Op == 0x04 || inside.Contains(n)) continue;
            if (n.Size < threshold / 16) break;
            chosen.Add(n.Start);
            left -= n.Size - 16;
            Mark(n);
        }
        return chosen;

        void Every(Node n)
        {
            foreach (var c in n.Children) Every(c);
            if (n != root && n.Op != 0x04) chosen.Add(n.Start);
        }

        static void Collect(Node n, List<Node> into)
        {
            foreach (var c in n.Children)
            {
                into.Add(c);
                Collect(c, into);
            }
        }

        void Mark(Node n)
        {
            foreach (var c in n.Children)
            {
                inside.Add(c);
                Mark(c);
            }
        }
    }

    // ------------------------------------------------------------------ emission helpers

    private void Line(string s)
    {
        bool reload = false;
        if (LocalSteps) s = StepSync(s, out reload);
        if (_mod.Options.Optimize) TrackFacts(s);
        _lines++;
        if (_mod.Options.Optimize) TrackData(s);
        _sb.Append("            ").Append(s).Append('\n');
        if (reload) _sb.Append("            ").Append(StepLoad).Append('\n');
        // At the start of a catch, the steps a callee took before it threw.
        if (LocalSteps && s == "{" && _lastLine is { } last && last.StartsWith("catch ", StringComparison.Ordinal) && !last.EndsWith('}'))
            _sb.Append("            ").Append(StepLoad).Append('\n');
        // After a call (which may grow a memory) and at the start of a catch, the sizes kept in
        // locals are reread. Calls are statements of their own (PushEffect): a line that is not a
        // statement (an `if (...)` or `switch (...)` header, whose `{` follows) has none, and a
        // reread after it would take the place of its body.
        if (_mod.Options.BoundsChecks && _mod.Options.Optimize &&
            ((MayCall(s) && (s.EndsWith(';') || s.EndsWith('}')) && !Leaves(s) && s != InterruptLine) || (s == "{" && _lastLine is { } prev && prev.StartsWith("catch ", StringComparison.Ordinal) && !prev.EndsWith('}'))))
            _sb.Append(ReloadMarker).Append('\n');
        _lastLine = s;
    }

    /// <summary>A `return` or `throw` statement: nothing after it runs.</summary>
    private static bool Leaves(string s) =>
        s.StartsWith("return", StringComparison.Ordinal) || s.StartsWith("throw ", StringComparison.Ordinal);

    /// <summary>Whether a statement may call a function of the module (or grow a memory).</summary>
    private static bool MayCall(string s)
    {
        if (s.Length > 0 && s[0] == '\u0001') return false;
        if (!s.Contains('(')) return false;
        string t = s.Replace("W.EaS(", "(").Replace("W.Ea64S(", "(").Replace("W.Ea(", "(").Replace("W.Ea64(", "(")
            .Replace("W.Ea64G(", "(").Replace("unchecked(", "(").Replace("Ordered.Load(", "(").Replace("Ordered.Store(", "(");
        return HasCall(t);
    }

    private string NewLabel() => "L" + (_labels++).ToString(CultureInfo.InvariantCulture);

    private static string Slot(int depth, ValType t) => TempPrefix(t) + depth.ToString(CultureInfo.InvariantCulture);

    private static string TempPrefix(ValType t) => t switch
    {
        ValType.I32 => "i",
        ValType.I64 => "j",
        ValType.F32 => "f",
        ValType.F64 => "d",
        ValType.FuncRef or ValType.ExternRef or ValType.ExnRef or ValType.AnyRef => "r",
        ValType.V128 => "v",
        _ => throw new NotSupportedException($"value type {t} is not supported"),
    };

    private string UseTemp(int depth, ValType t)
    {
        string s = Slot(depth, t);
        if (_temps.Add(s)) _tempTypes[s] = t;
        return s;
    }

    private static string AsValue(in Val v) => v.IsBool ? "(" + v.Expr + " ? 1 : 0)" : v.Expr;

    private static string AsCond(in Val v) => v.IsBool ? v.Expr : "(" + v.Expr + " != 0)";

    private Val Pop()
    {
        if (_stack.Count <= _ctrls[^1].Height) throw new WasmFormatException($"function {_funcIndex}: type mismatch (stack underflow)");
        var v = _stack[^1];
        _stack.RemoveAt(_stack.Count - 1);
        return v;
    }

    private Val Peek() => _stack[^1];

    private static string[] Union(string[] a, string[] b)
    {
        if (a.Length == 0) return b;
        if (b.Length == 0) return a;
        if (a.Length == 1 && b.Length == 1) return a[0] == b[0] ? a : [a[0], b[0]];
        var set = new List<string>(a);
        foreach (var x in b) if (!set.Contains(x)) set.Add(x);
        return [.. set];
    }

    private static string[] Union(string[] a, string[] b, string[] c) => Union(Union(a, b), c);

    /// <summary>Pushes a pure expression.</summary>
    private void PushPure(string expr, ValType type, string[] refs, bool isBool = false, bool isConst = false)
    {
        _stack.Add(new Val(expr, type, refs, isBool, isConst));
        if (expr.Length > MaxExprLength) Materialize(_stack.Count - 1);
    }

    /// <summary>Evaluates an expression with an effect now, into the temp of the next depth.</summary>
    private void PushEffect(string expr, ValType type)
    {
        int depth = _stack.Count;
        string slot = UseTemp(depth, type);
        BeforeWrite(slot, depth);
        Line(slot + " = " + expr + ";");
        _stack.Add(new Val(slot, type, [slot]));
    }

    /// <summary>Materializes every entry below <paramref name="limit"/> that reads <paramref name="var"/>.</summary>
    private void BeforeWrite(string var, int limit)
    {
        for (int j = Math.Min(limit, _stack.Count) - 1; j >= 0; j--)
        {
            var e = _stack[j];
            if (Array.IndexOf(e.Refs, var) >= 0 && !(e.Expr == Slot(j, e.Type) && !e.IsBool))
                Materialize(j);
        }
    }

    /// <summary>Puts the entry at depth <paramref name="k"/> into its own temp.</summary>
    private void Materialize(int k)
    {
        var v = _stack[k];
        string slot = UseTemp(k, v.Type);
        if (!v.IsBool && v.Expr == slot) return;
        BeforeWrite(slot, k);
        Line(slot + " = " + AsValue(v) + ";");
        _stack[k] = new Val(slot, v.Type, [slot]);
    }

    private void MaterializeAll()
    {
        for (int i = 0; i < _stack.Count; i++) Materialize(i);
    }

    private void WriteLocal(int x, string expr)
    {
        string name = "l" + x.ToString(CultureInfo.InvariantCulture);
        BeforeWrite(name, _stack.Count);
        Line(name + " = " + expr + ";");
    }

    // ------------------------------------------------------------------ control flow

    private (ValType[] Params, ValType[] Results) ReadBlockType(ref WasmReader r)
    {
        byte b = r.PeekByte();
        if (b == 0x40) { r.ReadByte(); return ([], []); }
        if (b is 0x63 or 0x64 || (b & 0xC0) == 0x40) return ([], [r.ReadValType()]);
        long idx = r.ReadS33();
        if (idx < 0 || idx >= _m.Types.Count) throw new WasmFormatException("unknown type");
        var t = _m.Types[(int)idx];
        return (t.Params, t.Results);
    }

    private void EnterUnreachable()
    {
        _unreachable = true;
        var c = _ctrls[^1];
        if (_stack.Count > c.Height) _stack.RemoveRange(c.Height, _stack.Count - c.Height);
    }

    /// <summary>Assigns the branch values on top of the stack to the target's slots (and emits nothing else).</summary>
    private void CopyBranchValues(Ctrl target)
    {
        var types = target.BranchTypes;
        int n = types.Length;
        int top = _stack.Count;
        for (int i = 0; i < n; i++)
        {
            var v = _stack[top - n + i];
            string slot = UseTemp(target.Height + i, types[i]);
            if (!v.IsBool && v.Expr == slot) continue;
            Line(slot + " = " + AsValue(v) + ";");
        }
    }

    private string ReturnStatement()
    {
        int n = _type.Results.Length;
        int top = _stack.Count;
        if (n == 0) return "return;";
        if (n == 1) return "return " + AsValue(_stack[top - 1]) + ";";
        var parts = new string[n];
        for (int i = 0; i < n; i++) parts[i] = AsValue(_stack[top - n + i]);
        return "return (" + string.Join(", ", parts) + ");";
    }

    private string BranchCode(Ctrl target)
    {
        if (_mod.Options.Optimize && ThreadedTarget(target) is { } direct)
        {
            // A jump to a dispatch loop with its local just set: straight to where it dispatches.
            var at = _sb.Length;
            if (LoopCheck is { } check && !target.NoStep) Line(check); // the step (or check) of the loop it skips
            Line("goto " + direct.Label + ";");
            string jump = _sb.ToString(at, _sb.Length - at);
            _sb.Length = at;
            return jump;
        }
        // Emits copies into a buffer so br_if can wrap them.
        var saved = _sb.Length;
        if (_regions.Count > 0 && _ctrls.IndexOf(target) < _regions[^1].Boundary)
        {
            // A branch out of the region being outlined: values in place, then its exit code.
            if (target.Kind == CtrlKind.Func)
            {
                int n = _type.Results.Length, top = _stack.Count;
                for (int i = 0; i < n; i++) Line("f.ret" + i.ToString(CultureInfo.InvariantCulture) + " = " + AsValue(_stack[top - n + i]) + ";");
            }
            else
            {
                CopyBranchValues(target);
            }
            Line(JumpTo(target));
        }
        else if (target.Kind == CtrlKind.Func)
        {
            Line(ReturnStatement());
        }
        else
        {
            CopyBranchValues(target);
            Line("goto " + target.Label + ";");
            target.Targeted = true;
        }
        string code = _sb.ToString(saved, _sb.Length - saved);
        _sb.Length = saved;
        return code;
    }

    private string? _lastLine;

    /// <summary>
    /// Records a loop whose body starts with a br_table on a local, past nothing but blocks: a
    /// dispatch loop (Go's wasm makes one of every function, to resume it at any block). A jump to
    /// it right after its local is set to a constant goes straight to the case's target instead
    /// (<see cref="ThreadedTarget"/>), and skips the indirect jump of the switch.
    /// </summary>
    private void NoteDispatch(in Val index, uint[] depths, Ctrl defTarget)
    {
        if (!index.Expr.StartsWith('l') || !IsIdentifier(index.Expr) || index.Expr.AsSpan(1).IndexOfAnyExceptInRange('0', '9') >= 0) return;
        int k = _ctrls.Count - 1;
        while (k > 0 && _ctrls[k].Kind == CtrlKind.Block && !_ctrls[k].Targeted) k--;
        var loop = _ctrls[k];
        if (loop.Kind != CtrlKind.Loop || loop.Dead || loop.Params.Length != 0) return;
        if (_lastLine != loop.Label + ":;" && !(LoopCheck is { } check && _lastLine == check)) return;
        bool Fits(Ctrl c) => c.Kind == CtrlKind.Block && c.Results.Length == 0 && _ctrls.IndexOf(c) > k;
        var targets = new Ctrl[depths.Length];
        for (int i = 0; i < depths.Length; i++)
        {
            targets[i] = Target(depths[i]);
            if (!Fits(targets[i])) return;
        }
        if (!Fits(defTarget)) return;
        loop.DispatchLocal = index.Expr;
        loop.DispatchTargets = targets;
        loop.DispatchDefault = defTarget;
    }

    /// <summary>Where a jump to a dispatch loop dispatches, when its local was just set to a constant.</summary>
    private Ctrl? ThreadedTarget(Ctrl target)
    {
        if (target.DispatchLocal is not { } local || _lastLine is not { } last) return null;
        // In the method the loop is in: its labels are not those of another.
        if (_regions.Count > 0 && _ctrls.IndexOf(target) < _regions[^1].Boundary) return null;
        if (!last.StartsWith(local, StringComparison.Ordinal) || !last.AsSpan(local.Length).StartsWith(" = ", StringComparison.Ordinal)) return null;
        var value = last.AsSpan(local.Length + 3).TrimEnd(';');
        if (!int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int k))
        {
            if (!(value.StartsWith("(") && value.EndsWith(")") && int.TryParse(value[1..^1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out k))) return null;
        }
        return (uint)k < (uint)target.DispatchTargets.Length ? target.DispatchTargets[k] : target.DispatchDefault;
    }

    private Ctrl Target(uint depth)
    {
        if (depth >= _ctrls.Count) throw new WasmFormatException("unknown label");
        return _ctrls[_ctrls.Count - 1 - (int)depth];
    }

    private void Branch(uint depth)
    {
        var t = Target(depth);
        _sb.Append(BranchCode(t));
        EnterUnreachable();
    }

    private void BranchIf(uint depth)
    {
        var cond = Pop();
        var t = Target(depth);
        string code = BranchCode(t);
        string c = AsCond(cond);
        int lines = 0;
        foreach (char ch in code) if (ch == '\n') lines++;
        if (lines == 1)
            Line("if " + Paren(c) + " " + code.TrimStart().TrimEnd('\n'));
        else
        {
            Line("if " + Paren(c));
            Line("{");
            foreach (var l in code.Split('\n', StringSplitOptions.RemoveEmptyEntries)) Line("    " + l.TrimStart());
            Line("}");
        }
    }

    private static string Paren(string c) => c.StartsWith('(') && Balanced(c) ? c : "(" + c + ")";

    /// <summary>Whether the first '(' of <paramref name="s"/> closes at its last character.</summary>
    private static bool Balanced(string s)
    {
        int depth = 0;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '(') depth++;
            else if (s[i] == ')')
            {
                depth--;
                if (depth == 0 && i != s.Length - 1) return false;
            }
        }
        return depth == 0;
    }

    private void BranchTable(ref WasmReader r)
    {
        uint n = r.ReadU32();
        var depths = new uint[n];
        for (int i = 0; i < n; i++) depths[i] = r.ReadU32();
        uint def = r.ReadU32();
        var index = Pop();
        var defTarget = Target(def);
        int arity = defTarget.BranchTypes.Length;
        if (_mod.Options.Optimize) NoteDispatch(index, depths, defTarget);
        if (arity > 0)
        {
            // Put the values in their temps once rather than repeating their expressions per case.
            for (int i = _stack.Count - arity; i < _stack.Count; i++) Materialize(i);
        }
        // Group the cases by target.
        var groups = new Dictionary<uint, List<int>>();
        var order = new List<uint>();
        for (int i = 0; i < n; i++)
        {
            if (depths[i] == def) continue;
            if (!groups.TryGetValue(depths[i], out var list))
            {
                groups[depths[i]] = list = [];
                order.Add(depths[i]);
            }
            list.Add(i);
        }
        if (order.Count == 0)
        {
            // Every case is the default.
            _sb.Append(BranchCode(defTarget));
            EnterUnreachable();
            return;
        }
        if (n > MaxSwitchCases)
        {
            BranchTableInChunks(index, depths, def, defTarget);
            return;
        }
        Line("switch (" + AsValue(index) + ")");
        Line("{");
        foreach (var d in order)
        {
            var sbCase = new StringBuilder();
            foreach (int i in groups[d]) sbCase.Append("case ").Append(i.ToString(CultureInfo.InvariantCulture)).Append(": ");
            Line(sbCase.ToString().TrimEnd());
            Line("{");
            foreach (var l in BranchCode(Target(d)).Split('\n', StringSplitOptions.RemoveEmptyEntries)) Line("    " + l.TrimStart());
            Line("}");
        }
        Line("default:");
        Line("{");
        foreach (var l in BranchCode(defTarget).Split('\n', StringSplitOptions.RemoveEmptyEntries)) Line("    " + l.TrimStart());
        Line("}");
        Line("}");
        EnterUnreachable();
    }

    /// <summary>The most cases of a <c>br_table</c> that become one C# switch statement.</summary>
    internal const int MaxSwitchCases = 1024;

    /// <summary>The cases of each inner switch of a larger <c>br_table</c>, a power of two.</summary>
    private const int SwitchChunkBits = 8;

    private int _chunkedSwitches;

    /// <summary>
    /// A <c>br_table</c> of more than <see cref="MaxSwitchCases"/> cases, as a switch on the high
    /// bits of the index whose sections each hold a switch of at most 256 cases: the C# compiler
    /// builds a decision graph for a switch statement in time and memory that grow with the square
    /// of its cases (gigabytes for the ten thousand resume points of a Go function). A case that is
    /// in no inner switch, or the default's, leaves both and takes the default branch after them.
    /// </summary>
    private void BranchTableInChunks(Val index, uint[] depths, uint def, Ctrl defTarget)
    {
        string ix = "__bt" + (_chunkedSwitches++).ToString(CultureInfo.InvariantCulture);
        Line("{");
        Line("int " + ix + " = " + AsValue(index) + ";");
        Line("switch ((uint)" + ix + " >> " + SwitchChunkBits.ToString(CultureInfo.InvariantCulture) + ")");
        Line("{");
        int size = 1 << SwitchChunkBits;
        for (int lo = 0; lo < depths.Length; lo += size)
        {
            int hi = Math.Min(depths.Length, lo + size);
            var groups = new Dictionary<uint, List<int>>();
            var order = new List<uint>();
            for (int i = lo; i < hi; i++)
            {
                if (depths[i] == def) continue;
                if (!groups.TryGetValue(depths[i], out var list))
                {
                    groups[depths[i]] = list = [];
                    order.Add(depths[i]);
                }
                list.Add(i);
            }
            if (order.Count == 0) continue;
            Line("case " + (lo >> SwitchChunkBits).ToString(CultureInfo.InvariantCulture) + "u:");
            Line("{");
            Line("switch (" + ix + ")");
            Line("{");
            foreach (var d in order)
            {
                var sbCase = new StringBuilder();
                foreach (int i in groups[d]) sbCase.Append("case ").Append(i.ToString(CultureInfo.InvariantCulture)).Append(": ");
                Line(sbCase.ToString().TrimEnd());
                Line("{");
                foreach (var l in BranchCode(Target(d)).Split('\n', StringSplitOptions.RemoveEmptyEntries)) Line("    " + l.TrimStart());
                Line("}");
            }
            Line("}");
            Line("break;");
            Line("}");
        }
        Line("}");
        Line("}");
        _sb.Append(BranchCode(defTarget));
        EnterUnreachable();
    }

    private void BeginBlock(CtrlKind kind, ValType[] ps, ValType[] rs, ref WasmReader r, List<(byte Kind, int Tag, Ctrl Target)>? catches = null)
    {
        if (_unreachable)
        {
            _ctrls.Add(new Ctrl { Kind = kind, Dead = true, Height = _stack.Count, Params = ps, Results = rs });
            return;
        }
        Val cond = default;
        if (kind == CtrlKind.If) cond = Pop();
        MaterializeAll();
        var c = new Ctrl { Kind = kind, Height = _stack.Count - ps.Length, Params = ps, Results = rs, Label = NewLabel() };
        if (c.Height < _ctrls[^1].Height) throw new WasmFormatException("type mismatch");
        if (kind == CtrlKind.Loop)
        {
            c.LineStart = _lines;
            Line(c.Label + ":;");
            c.NoStep = _outerLoopSteps && _ctrls.Exists(x => x.Kind == CtrlKind.Loop);
            if (LoopCheck is { } check && !c.NoStep) Line(check);
        }
        else if (kind is CtrlKind.Try or CtrlKind.TryTable)
        {
            c.Catches = catches;
            Line("try");
            Line("{");
        }
        else if (kind == CtrlKind.If)
        {
            c.ElseLabel = NewLabel();
            // The else branch starts from the parameters as they were: the then branch may
            // overwrite their temps, so they are saved first (the condition reads no temp below it).
            if (ps.Length > 0)
            {
                c.SavedParams = new string[ps.Length];
                for (int i = 0; i < ps.Length; i++)
                {
                    string p = "p" + c.Label + "_" + i.ToString(CultureInfo.InvariantCulture);
                    _temps.Add(p);
                    _tempTypes[p] = ps[i];
                    c.SavedParams[i] = p;
                    Line(p + " = " + _stack[c.Height + i].Expr + ";");
                }
            }
            Line("if (!" + Paren(AsCond(cond)) + ") goto " + c.ElseLabel + ";");
        }
        _ctrls.Add(c);
    }

    private void Else()
    {
        var c = _ctrls[^1];
        if (c.Kind != CtrlKind.If || c.ElseSeen) throw new WasmFormatException("else without if");
        c.ElseSeen = true;
        if (c.Dead) return;
        if (!_unreachable)
        {
            for (int i = c.Height; i < _stack.Count; i++) Materialize(i);
            CheckHeight(c, c.Results.Length);
            Line("goto " + c.Label + ";");
            c.Targeted = true;
        }
        Line(c.ElseLabel + ":;");
        _unreachable = false;
        _stack.RemoveRange(c.Height, _stack.Count - c.Height);
        for (int i = 0; i < c.Params.Length; i++)
        {
            string slot = UseTemp(c.Height + i, c.Params[i]);
            Line(slot + " = " + c.SavedParams![i] + ";");
            _stack.Add(new Val(slot, c.Params[i], [slot]));
        }
    }

    private void CheckHeight(Ctrl c, int n)
    {
        if (_stack.Count != c.Height + n)
            throw new WasmFormatException($"function {_funcIndex}: type mismatch at end of block ({_stack.Count} values, expected {c.Height + n})");
    }

    private void End()
    {
        var c = _ctrls[^1];
        _ctrls.RemoveAt(_ctrls.Count - 1);
        if (c.Dead)
        {
            // Unreachable before the block started; stays so.
            return;
        }
        if (c.Kind == CtrlKind.Func)
        {
            if (!_unreachable)
            {
                CheckHeight(c, c.Results.Length);
                Line(ReturnStatement());
            }
            else
            {
                Line("throw W.Unreachable();");
            }
            return;
        }
        bool fallthrough = !_unreachable;
        if (fallthrough)
        {
            for (int i = c.Height; i < _stack.Count; i++) Materialize(i);
            CheckHeight(c, c.Results.Length);
        }
        bool reachable = fallthrough;
        if (c.Kind is CtrlKind.Try or CtrlKind.TryTable)
        {
            Line("}");
            if (c.Kind == CtrlKind.TryTable) EmitTryTableCatches(c);
            if (c.DelegateTarget) EmitDelegatePassThrough(c);
            else if (!c.HasCatch) Line("finally { }");
            reachable |= c.FallsOut;
        }
        if (c.Kind == CtrlKind.If && !c.ElseSeen)
        {
            Line(c.ElseLabel + ":;");
            reachable = true;
        }
        if (c.Kind != CtrlKind.Loop && c.Targeted)
        {
            Line(c.Label + ":;");
            reachable = true;
        }
        _stack.RemoveRange(c.Height, _stack.Count - c.Height);
        if (reachable)
        {
            _unreachable = false;
            for (int i = 0; i < c.Results.Length; i++)
            {
                string slot = UseTemp(c.Height + i, c.Results[i]);
                _stack.Add(new Val(slot, c.Results[i], [slot]));
            }
        }
        else
        {
            _unreachable = true;
        }
    }

    // ------------------------------------------------------------------ instructions

    private void Instr(ref WasmReader r)
    {
        byte op = r.ReadByte();
        if (_unreachable)
        {
            SkipUnreachable(op, ref r);
            return;
        }
        switch (op)
        {
            case 0x00: Line("throw W.Unreachable();"); EnterUnreachable(); break;
            case 0x01: break;
            case Opt.Idioms.ByteSwap32:
                // A byte swap the optimizer recognized (not a wasm instruction).
                Unary(ValType.I32, a => $"System.Buffers.Binary.BinaryPrimitives.ReverseEndianness({a})");
                break;
            case Opt.Inliner.StepOp:
                // The step of a call the optimizer inlined (not a wasm instruction).
                if (_mod.Options.StepBudget && !_mod.Options.StepsAtLoopsOnly) Line(StepLine);
                break;
            case 0x02: { var (ps, rs) = ReadBlockType(ref r); BeginBlock(CtrlKind.Block, ps, rs, ref r); break; }
            case 0x03: { var (ps, rs) = ReadBlockType(ref r); BeginBlock(CtrlKind.Loop, ps, rs, ref r); break; }
            case 0x04: { var (ps, rs) = ReadBlockType(ref r); BeginBlock(CtrlKind.If, ps, rs, ref r); break; }
            case 0x05: Else(); break;
            case 0x06: { var (ps, rs) = ReadBlockType(ref r); BeginBlock(CtrlKind.Try, ps, rs, ref r); break; }
            case 0x07: Catch((int)r.ReadU32()); break;
            case 0x08: Throw((int)r.ReadU32()); break;
            case 0x09: Rethrow(r.ReadU32()); break;
            case 0x0A: { var v = Pop(); Line("throw WasmException.ThrowRef(" + AsValue(v) + ");"); EnterUnreachable(); break; }
            case 0x18: Delegate(r.ReadU32()); break;
            case 0x19: Catch(-1); break;
            case 0x1F:
                {
                    var (ps, rs) = ReadBlockType(ref r);
                    var catches = ReadCatches(ref r);
                    BeginBlock(CtrlKind.TryTable, ps, rs, ref r, catches);
                    break;
                }
            case 0x0B: End(); break;
            case 0x0C: Branch(r.ReadU32()); break;
            case 0x0D: BranchIf(r.ReadU32()); break;
            case 0x0E: BranchTable(ref r); break;
            case 0x0F: _sb.Append(BranchCode(_ctrls[0])); EnterUnreachable(); break;
            case 0x10: Call((int)r.ReadU32()); break;
            case 0x11: CallIndirect((int)r.ReadU32(), (int)r.ReadU32()); break;
            case 0x1A: Pop(); break;
            case 0x1B: Select(); break;
            case 0x1C:
                {
                    uint n = r.ReadU32();
                    for (uint i = 0; i < n; i++) r.ReadValType();
                    Select();
                    break;
                }
            case 0x20:
                {
                    int x = (int)r.ReadU32();
                    var t = LocalType(x);
                    string name = "l" + x.ToString(CultureInfo.InvariantCulture);
                    PushPure(name, t, [name]);
                    break;
                }
            case 0x21: { int x = (int)r.ReadU32(); LocalType(x); var v = Pop(); WriteLocal(x, AsValue(v)); break; }
            case 0x22:
                {
                    int x = (int)r.ReadU32();
                    var t = LocalType(x);
                    var v = Pop();
                    WriteLocal(x, AsValue(v));
                    string name = "l" + x.ToString(CultureInfo.InvariantCulture);
                    PushPure(name, t, [name]);
                    break;
                }
            case 0x23:
                {
                    int x = (int)r.ReadU32();
                    var gt = _m.GlobalTypeOf(x);
                    PushEffect(_mod.GlobalRef(x), gt.Type);
                    break;
                }
            case 0x24:
                {
                    int x = (int)r.ReadU32();
                    var v = Pop();
                    Line(_mod.GlobalRef(x) + " = " + AsValue(v) + ";");
                    break;
                }
            case 0x25: { int t = (int)r.ReadU32(); var i = Pop(); PushEffect($"m.Tab{t}.Get({TabIdx(t)}{AsValue(i)})", _m.TableTypeOf(t).ElemType); break; }
            case 0x26: { int t = (int)r.ReadU32(); var v = Pop(); var i = Pop(); Line($"m.Tab{t}.Set({TabIdx(t)}{AsValue(i)}, {AsValue(v)});"); break; }

            // Loads.
            case 0x28: Load(ref r, ValType.I32, "int", 4, null); break;
            case 0x29: Load(ref r, ValType.I64, "long", 8, null); break;
            case 0x2A: Load(ref r, ValType.F32, "float", 4, null); break;
            case 0x2B: Load(ref r, ValType.F64, "double", 8, null); break;
            case 0x2C: Load(ref r, ValType.I32, "sbyte", 1, "(int)"); break;
            case 0x2D: Load(ref r, ValType.I32, "byte", 1, "(int)"); break;
            case 0x2E: Load(ref r, ValType.I32, "short", 2, "(int)"); break;
            case 0x2F: Load(ref r, ValType.I32, "ushort", 2, "(int)"); break;
            case 0x30: Load(ref r, ValType.I64, "sbyte", 1, "(long)"); break;
            case 0x31: Load(ref r, ValType.I64, "byte", 1, "(long)"); break;
            case 0x32: Load(ref r, ValType.I64, "short", 2, "(long)"); break;
            case 0x33: Load(ref r, ValType.I64, "ushort", 2, "(long)"); break;
            case 0x34: Load(ref r, ValType.I64, "int", 4, "(long)"); break;
            case 0x35: Load(ref r, ValType.I64, "uint", 4, "(long)"); break;

            // Stores.
            case 0x36: Store(ref r, "int", 4, null); break;
            case 0x37: Store(ref r, "long", 8, null); break;
            case 0x38: Store(ref r, "float", 4, null); break;
            case 0x39: Store(ref r, "double", 8, null); break;
            case 0x3A: Store(ref r, "byte", 1, "(byte)"); break;
            case 0x3B: Store(ref r, "short", 2, "(short)"); break;
            case 0x3C: Store(ref r, "byte", 1, "(byte)"); break;
            case 0x3D: Store(ref r, "short", 2, "(short)"); break;
            case 0x3E: Store(ref r, "int", 4, "(int)"); break;

            case 0x3F:
                {
                    int mem = (int)r.ReadU32();
                    if (_m.MemoryOf(mem).Is64) PushEffect($"(long)m.Mem{mem}.Pages", ValType.I64);
                    else PushEffect($"(int)m.Mem{mem}.Pages", ValType.I32);
                    break;
                }
            case 0x40:
                {
                    int mem = (int)r.ReadU32();
                    var d = Pop();
                    if (_m.MemoryOf(mem).Is64) PushEffect($"m.Mem{mem}.Grow((ulong){AsValue(d)})", ValType.I64);
                    else PushEffect($"(int)m.Mem{mem}.Grow((uint){AsValue(d)})", ValType.I32);
                    break;
                }

            case 0x41: PushI32(r.ReadS32()); break;
            case 0x42: PushI64(r.ReadS64()); break;
            case 0x43: PushEffect(F32Literal(r.ReadFixedU32()), ValType.F32); break;
            case 0x44: PushEffect(F64Literal(r.ReadFixedU64()), ValType.F64); break;

            // i32 comparisons.
            case 0x45: { var a = Pop(); PushPure(a.IsBool ? "!" + Paren(a.Expr) : "(" + a.Expr + " == 0)", ValType.I32, a.Refs, isBool: true); break; }
            case 0x46: Cmp("==", null); break;
            case 0x47: Cmp("!=", null); break;
            case 0x48: Cmp("<", null); break;
            case 0x49: Cmp("<", "(uint)"); break;
            case 0x4A: Cmp(">", null); break;
            case 0x4B: Cmp(">", "(uint)"); break;
            case 0x4C: Cmp("<=", null); break;
            case 0x4D: Cmp("<=", "(uint)"); break;
            case 0x4E: Cmp(">=", null); break;
            case 0x4F: Cmp(">=", "(uint)"); break;
            // i64 comparisons.
            case 0x50: { var a = Pop(); PushPure("(" + a.Expr + " == 0L)", ValType.I32, a.Refs, isBool: true); break; }
            case 0x51: Cmp("==", null); break;
            case 0x52: Cmp("!=", null); break;
            case 0x53: Cmp("<", null); break;
            case 0x54: Cmp("<", "(ulong)"); break;
            case 0x55: Cmp(">", null); break;
            case 0x56: Cmp(">", "(ulong)"); break;
            case 0x57: Cmp("<=", null); break;
            case 0x58: Cmp("<=", "(ulong)"); break;
            case 0x59: Cmp(">=", null); break;
            case 0x5A: Cmp(">=", "(ulong)"); break;
            // f32/f64 comparisons.
            case 0x5B: case 0x61: Cmp("==", null); break;
            case 0x5C: case 0x62: Cmp("!=", null); break;
            case 0x5D: case 0x63: Cmp("<", null); break;
            case 0x5E: case 0x64: Cmp(">", null); break;
            case 0x5F: case 0x65: Cmp("<=", null); break;
            case 0x60: case 0x66: Cmp(">=", null); break;

            // i32 arithmetic.
            case 0x67: Unary(ValType.I32, a => $"BitOperations.LeadingZeroCount((uint){a})"); break;
            case 0x68: Unary(ValType.I32, a => $"BitOperations.TrailingZeroCount({a})"); break;
            case 0x69: Unary(ValType.I32, a => $"BitOperations.PopCount((uint){a})"); break;
            case 0x6A: Bin(ValType.I32, "+"); break;
            case 0x6B: Bin(ValType.I32, "-"); break;
            case 0x6C: Bin(ValType.I32, "*"); break;
            case 0x6D: DivRem(ValType.I32, signed: true, rem: false); break;
            case 0x6E: DivRem(ValType.I32, signed: false, rem: false); break;
            case 0x6F: DivRem(ValType.I32, signed: true, rem: true); break;
            case 0x70: DivRem(ValType.I32, signed: false, rem: true); break;
            case 0x71: Bin(ValType.I32, "&"); break;
            case 0x72: Bin(ValType.I32, "|"); break;
            case 0x73: Bin(ValType.I32, "^"); break;
            case 0x74: Bin(ValType.I32, "<<"); break;
            case 0x75: Bin(ValType.I32, ">>"); break;
            case 0x76: Bin(ValType.I32, ">>>"); break;
            case 0x77: Rotate32(left: true); break;
            case 0x78: Rotate32(left: false); break;

            // i64 arithmetic.
            case 0x79: Unary(ValType.I64, a => $"(long)BitOperations.LeadingZeroCount((ulong){a})"); break;
            case 0x7A: Unary(ValType.I64, a => $"(long)BitOperations.TrailingZeroCount({a})"); break;
            case 0x7B: Unary(ValType.I64, a => $"(long)BitOperations.PopCount((ulong){a})"); break;
            case 0x7C: Bin(ValType.I64, "+"); break;
            case 0x7D: Bin(ValType.I64, "-"); break;
            case 0x7E: Bin(ValType.I64, "*"); break;
            case 0x7F: DivRem(ValType.I64, signed: true, rem: false); break;
            case 0x80: DivRem(ValType.I64, signed: false, rem: false); break;
            case 0x81: DivRem(ValType.I64, signed: true, rem: true); break;
            case 0x82: DivRem(ValType.I64, signed: false, rem: true); break;
            case 0x83: Bin(ValType.I64, "&"); break;
            case 0x84: Bin(ValType.I64, "|"); break;
            case 0x85: Bin(ValType.I64, "^"); break;
            case 0x86: BinFn(ValType.I64, (a, b) => $"({a} << (int){b})"); break;
            case 0x87: BinFn(ValType.I64, (a, b) => $"({a} >> (int){b})"); break;
            case 0x88: BinFn(ValType.I64, (a, b) => $"({a} >>> (int){b})"); break;
            case 0x89: BinFn(ValType.I64, (a, b) => $"(long)BitOperations.RotateLeft((ulong){a}, (int){b})"); break;
            case 0x8A: BinFn(ValType.I64, (a, b) => $"(long)BitOperations.RotateRight((ulong){a}, (int){b})"); break;

            // f32 arithmetic.
            case 0x8B: Unary(ValType.F32, a => $"Math.Abs({a})"); break;
            case 0x8C: Unary(ValType.F32, a => $"(-{a})"); break;
            case 0x8D: Unary(ValType.F32, a => $"W.Ceil({a})"); break;
            case 0x8E: Unary(ValType.F32, a => $"W.Floor({a})"); break;
            case 0x8F: Unary(ValType.F32, a => $"W.Trunc({a})"); break;
            case 0x90: Unary(ValType.F32, a => $"W.Nearest({a})"); break;
            case 0x91: Unary(ValType.F32, a => $"MathF.Sqrt({a})"); break;
            case 0x92: Bin(ValType.F32, "+"); break;
            case 0x93: Bin(ValType.F32, "-"); break;
            case 0x94: Bin(ValType.F32, "*"); break;
            case 0x95: Bin(ValType.F32, "/"); break;
            case 0x96: BinFn(ValType.F32, (a, b) => $"W.Min({a}, {b})"); break;
            case 0x97: BinFn(ValType.F32, (a, b) => $"W.Max({a}, {b})"); break;
            case 0x98: BinFn(ValType.F32, (a, b) => $"MathF.CopySign({a}, {b})"); break;

            // f64 arithmetic.
            case 0x99: Unary(ValType.F64, a => $"Math.Abs({a})"); break;
            case 0x9A: Unary(ValType.F64, a => $"(-{a})"); break;
            case 0x9B: Unary(ValType.F64, a => $"W.Ceil({a})"); break;
            case 0x9C: Unary(ValType.F64, a => $"W.Floor({a})"); break;
            case 0x9D: Unary(ValType.F64, a => $"W.Trunc({a})"); break;
            case 0x9E: Unary(ValType.F64, a => $"W.Nearest({a})"); break;
            case 0x9F: Unary(ValType.F64, a => $"Math.Sqrt({a})"); break;
            case 0xA0: Bin(ValType.F64, "+"); break;
            case 0xA1: Bin(ValType.F64, "-"); break;
            case 0xA2: Bin(ValType.F64, "*"); break;
            case 0xA3: Bin(ValType.F64, "/"); break;
            case 0xA4: BinFn(ValType.F64, (a, b) => $"W.Min({a}, {b})"); break;
            case 0xA5: BinFn(ValType.F64, (a, b) => $"W.Max({a}, {b})"); break;
            case 0xA6: BinFn(ValType.F64, (a, b) => $"Math.CopySign({a}, {b})"); break;

            // Conversions.
            case 0xA7: Unary(ValType.I32, a => $"(int){a}"); break;
            case 0xA8: Trunc("I32TruncS", ValType.I32); break;
            case 0xA9: Trunc("I32TruncU", ValType.I32); break;
            case 0xAA: Trunc("I32TruncS", ValType.I32); break;
            case 0xAB: Trunc("I32TruncU", ValType.I32); break;
            case 0xAC: Unary(ValType.I64, a => $"(long){a}"); break;
            case 0xAD: Unary(ValType.I64, a => $"(long)(uint){a}"); break;
            case 0xAE: Trunc("I64TruncS", ValType.I64); break;
            case 0xAF: Trunc("I64TruncU", ValType.I64); break;
            case 0xB0: Trunc("I64TruncS", ValType.I64); break;
            case 0xB1: Trunc("I64TruncU", ValType.I64); break;
            case 0xB2: Unary(ValType.F32, a => $"(float){a}"); break;
            case 0xB3: Unary(ValType.F32, a => $"(float)(uint){a}"); break;
            case 0xB4: Unary(ValType.F32, a => $"(float){a}"); break;
            case 0xB5: Unary(ValType.F32, a => $"(float)(ulong){a}"); break;
            case 0xB6: Unary(ValType.F32, a => $"W.Demote({a})"); break;
            case 0xB7: Unary(ValType.F64, a => $"(double){a}"); break;
            case 0xB8: Unary(ValType.F64, a => $"(double)(uint){a}"); break;
            case 0xB9: Unary(ValType.F64, a => $"(double){a}"); break;
            case 0xBA: Unary(ValType.F64, a => $"(double)(ulong){a}"); break;
            case 0xBB: Unary(ValType.F64, a => $"W.Promote({a})"); break;
            case 0xBC: Unary(ValType.I32, a => $"BitConverter.SingleToInt32Bits({a})"); break;
            case 0xBD: Unary(ValType.I64, a => $"BitConverter.DoubleToInt64Bits({a})"); break;
            case 0xBE: Unary(ValType.F32, a => $"BitConverter.Int32BitsToSingle({a})"); break;
            case 0xBF: Unary(ValType.F64, a => $"BitConverter.Int64BitsToDouble({a})"); break;

            // Sign extension.
            case 0xC0: Unary(ValType.I32, a => $"(int)(sbyte){a}"); break;
            case 0xC1: Unary(ValType.I32, a => $"(int)(short){a}"); break;
            case 0xC2: Unary(ValType.I64, a => $"(long)(sbyte){a}"); break;
            case 0xC3: Unary(ValType.I64, a => $"(long)(short){a}"); break;
            case 0xC4: Unary(ValType.I64, a => $"(long)(int){a}"); break;

            // Reference types.
            case 0xD0: { var t = r.ReadHeapType(); PushPure("null", t, [], isConst: true); break; }
            case 0xD1: { var a = Pop(); PushPure("(" + a.Expr + " is null)", ValType.I32, a.Refs, isBool: true); break; }
            case 0xD2:
                {
                    int f = (int)r.ReadU32();
                    Refs.Add(f);
                    Uses.Add(f);
                    PushEffect($"m.Ref({f})", ValType.FuncRef);
                    break;
                }

            case 0xFC: Prefixed(ref r); break;
            case 0xFD: SimdInstr(ref r); break;
            case 0xFB: GcInstr(ref r); break;
            case 0xD3:
                {
                    var b = Pop(); var a = Pop();
                    PushPure($"Gc.Eq({a.Expr}, {b.Expr})", ValType.I32, Union(a.Refs, b.Refs), isBool: true);
                    break;
                }
            case 0xFE: AtomicInstr(ref r); break;
            case 0x12: ReturnCall((int)r.ReadU32()); break;
            case 0x13: ReturnCallIndirect((int)r.ReadU32(), (int)r.ReadU32()); break;

            // Function references.
            case 0x14: CallRef((int)r.ReadU32()); break;
            case 0x15: ReturnCallRef((int)r.ReadU32()); break;
            case 0xD4:
                {
                    var a = Pop();
                    PushEffect("W.NonNull(" + a.Expr + ")", a.Type);
                    break;
                }
            case 0xD5: BranchOnNull(r.ReadU32(), onNull: true); break;
            case 0xD6: BranchOnNull(r.ReadU32(), onNull: false); break;
            default:
                throw new WasmFormatException($"function {_funcIndex}: illegal opcode 0x{op:x2}");
        }
    }

    private ValType LocalType(int x)
    {
        if (x < 0 || x >= _localTypes.Length) throw new WasmFormatException("unknown local");
        return _localTypes[x];
    }

    private void PushI32(int v)
    {
        string s = v switch
        {
            int.MinValue => "int.MinValue",
            < 0 => "(" + v.ToString(CultureInfo.InvariantCulture) + ")",
            _ => v.ToString(CultureInfo.InvariantCulture),
        };
        PushPure(s, ValType.I32, [], isConst: true);
    }

    private void PushI64(long v)
    {
        string s = v switch
        {
            long.MinValue => "long.MinValue",
            < 0 => "(" + v.ToString(CultureInfo.InvariantCulture) + "L)",
            _ => v.ToString(CultureInfo.InvariantCulture) + "L",
        };
        PushPure(s, ValType.I64, [], isConst: true);
    }

    internal static string F32Literal(uint bits)
    {
        float f = BitConverter.UInt32BitsToSingle(bits);
        if (float.IsFinite(f) && !(f == 0 && (bits >> 31) != 0))
        {
            string s = f.ToString("R", CultureInfo.InvariantCulture);
            if (BitConverter.SingleToUInt32Bits(float.Parse(s, CultureInfo.InvariantCulture)) == bits)
                return (s.StartsWith('-') ? "(" + s + "f)" : s + "f");
        }
        return $"BitConverter.Int32BitsToSingle(unchecked((int)0x{bits:X8}))";
    }

    internal static string F64Literal(ulong bits)
    {
        double d = BitConverter.UInt64BitsToDouble(bits);
        if (double.IsFinite(d) && !(d == 0 && (bits >> 63) != 0))
        {
            string s = d.ToString("R", CultureInfo.InvariantCulture);
            if (BitConverter.DoubleToUInt64Bits(double.Parse(s, CultureInfo.InvariantCulture)) == bits)
            {
                if (!s.Contains('.') && !s.Contains('E')) s += ".0";
                return s.StartsWith('-') ? "(" + s + ")" : s;
            }
        }
        return $"BitConverter.Int64BitsToDouble(unchecked((long)0x{bits:X16}UL))";
    }

    private void Unary(ValType result, Func<string, string> f)
    {
        var a = Pop();
        PushPure(f(AsValue(a)), result, a.Refs);
    }

    private void Bin(ValType t, string op)
    {
        var b = Pop();
        var a = Pop();
        PushPure("(" + AsValue(a) + " " + op + " " + AsValue(b) + ")", t, Union(a.Refs, b.Refs));
    }

    /// <summary>
    /// A 32-bit rotate as two shifts, which RyuJIT turns into rol/ror. Not BitOperations: .NET 11's
    /// JIT folds its rotate of constants into an int constant it takes for non-negative, so a
    /// signed division of the result is done unsigned. With constants C# folds the shifts itself.
    /// </summary>
    private void Rotate32(bool left)
    {
        // Each operand is written twice: anything but a name or a literal is put in its temp first.
        if (!Simple(_stack[^1])) Materialize(_stack.Count - 1);
        if (!Simple(_stack[^2])) Materialize(_stack.Count - 2);
        BinFn(ValType.I32, (a, b) => left
            ? $"(int)(((uint){a} << {b}) | ((uint){a} >> (32 - {b})))"
            : $"(int)(((uint){a} >> {b}) | ((uint){a} << (32 - {b})))");
    }

    private static bool Simple(in Val v) => !v.IsBool && (v.IsConst || IsIdentifier(v.Expr));

    private void BinFn(ValType t, Func<string, string, string> f)
    {
        var b = Pop();
        var a = Pop();
        PushPure(f(AsValue(a), AsValue(b)), t, Union(a.Refs, b.Refs));
    }

    private void Cmp(string op, string? cast)
    {
        var b = Pop();
        var a = Pop();
        string l = cast == null ? AsValue(a) : cast + AsValue(a);
        string rr = cast == null ? AsValue(b) : cast + AsValue(b);
        string e = "(" + l + " " + op + " " + rr + ")";
        PushPure(e, ValType.I32, Union(a.Refs, b.Refs), isBool: true);
    }

    /// <summary>
    /// Variables that hold data, with the line that last wrote them: a value loaded from memory or
    /// returned by a call, or computed from one. A select inside a loop on data the loop itself
    /// reads is likely unpredictable (a sorting network's min and max); one on a counter, a bound
    /// or a value read before the loop is not.
    /// </summary>
    private readonly Dictionary<string, int> _data = [];
    private int _lines;

    private void TrackData(string s)
    {
        int eq = s.IndexOf(" = ", StringComparison.Ordinal);
        if (eq <= 0 || !s.EndsWith(';') || !IsIdentifier(s[..eq])) return;
        string name = s[..eq];
        var rhs = s.AsSpan(eq + 3);
        if (rhs.Contains("*(", StringComparison.Ordinal) || HasCall(rhs) || NamesData(rhs, 0)) _data[name] = _lines;
        else _data.Remove(name);
    }

    /// <summary>Whether an expression reads a variable holding data written at or after line <paramref name="since"/>.</summary>
    private bool NamesData(ReadOnlySpan<char> expr, int since)
    {
        if (_data.Count == 0) return false;
        var lookup = _data.GetAlternateLookup<ReadOnlySpan<char>>();
        int i = 0;
        while (i < expr.Length)
        {
            if (char.IsLetter(expr[i]) || expr[i] == '_')
            {
                int j = i;
                while (j < expr.Length && IdentChars.Contains(expr[j])) j++;
                if ((i == 0 || !IdentChars.Contains(expr[i - 1])) && lookup.TryGetValue(expr[i..j], out int line) && line >= since) return true;
                i = j;
            }
            else i++;
        }
        return false;
    }

    private void DivRem(ValType t, bool signed, bool rem)
    {
        // A divisor made of constants alone (a comparison of two constants, say) is a C# constant:
        // dividing by it when it is zero does not compile, so it goes through a temp.
        if (_stack[^1] is { IsConst: false, Refs.Length: 0 }) Materialize(_stack.Count - 1);
        var b = Pop();
        var a = Pop();
        string A = AsValue(a), B = AsValue(b);
        bool is32 = t == ValType.I32;
        if (b.IsConst && (B == "0" || B == "0L"))
        {
            PushEffect(is32 ? "W.DivZero32()" : "W.DivZero64()", t);
            return;
        }
        string expr;
        if (signed)
        {
            if (rem) expr = $"W.RemS({A}, {B})";
            else if (b.IsConst && (B == "(-1)" || B == "(-1L)")) expr = is32 ? $"W.DivS32({A})" : $"W.DivS64({A})";
            else expr = $"({A} / {B})";
        }
        else
        {
            string u = is32 ? "(uint)" : "(ulong)";
            string s = is32 ? "(int)" : "(long)";
            expr = $"{s}({u}{A} {(rem ? "%" : "/")} {u}{B})";
        }
        // Division by a non-zero constant other than -1 cannot trap (a signed one by -1 overflows).
        if (b.IsConst && !(signed && !rem && (B == "(-1)" || B == "(-1L)"))) PushPure(expr, t, Union(a.Refs, b.Refs));
        else PushEffect(expr, t);
    }

    private void Trunc(string helper, ValType result)
    {
        var a = Pop();
        PushEffect("W." + helper + "(" + AsValue(a) + ")", result);
    }

    private void Select()
    {
        var c = Pop();
        var b = Pop();
        var a = Pop();
        // A statement of its own, not part of a larger expression: .NET's JIT spills every value
        // an expression holds across a ?: into a temporary of the frame, and only turns a ?:
        // that a local takes into a conditional move.
        string cond = AsCond(c), va = AsValue(a), vb = AsValue(b);
        // Inside a loop the JIT turns no ?: into a conditional move: it branches. A select on data
        // the loop reads (a sorting network's min and max, a partition's side) mispredicts about
        // half the time, so it is computed instead: b ^ ((a ^ b) & -(c ? 1 : 0)), where c ? 1 : 0
        // is a setcc. Selects on counters, bounds and values read before the loop stay ?:, which
        // the branch predictor gets right.
        if (_mod.Options.Optimize && a.Type is ValType.I32 or ValType.I64 &&
            (IsIdentifier(va) || IsLiteral(va)) && (IsIdentifier(vb) || IsLiteral(vb)) &&
            _ctrls.FindLast(x => x.Kind == CtrlKind.Loop) is { } loop && NamesData(cond, loop.LineStart))
        {
            string neg = a.Type == ValType.I32 ? "-(" : "-(long)(";
            PushEffect("(" + vb + " ^ ((" + va + " ^ " + vb + ") & " + neg + "(" + cond + ") ? 1 : 0)))", a.Type);
            return;
        }
        PushEffect("(" + cond + " ? " + va + " : " + vb + ")", a.Type);
    }

    private bool _preChecked;

    private (int Mem, ulong Offset) MemArg(ref WasmReader r)
    {
        uint align = r.ReadU32();
        // The tree optimizer's mark: an earlier access covers this one's check.
        _preChecked = (align & Opt.Checks.CheckedFlag) != 0;
        int mem = 0;
        if ((align & 0x40) != 0) mem = (int)r.ReadU32();
        bool is64 = _m.MemoryOf(mem).Is64;
        ulong offset = is64 ? r.ReadU64() : r.ReadU32();
        _memsUsed.Add(mem);
        return (mem, offset);
    }

    /// <summary>The cast that turns an address operand of memory <paramref name="mem"/> into an unsigned offset.</summary>
    /// <summary>Whether table <paramref name="t"/> is a table64, indexed with i64.</summary>
    private bool Tab64(int t) => _m.TableTypeOf(t).Limits.Is64;

    /// <summary>The cast of an index of table <paramref name="t"/> for <c>Get</c>, <c>Set</c> and
    /// <c>Callee</c>, which take a <c>ulong</c> index of a table64 as it is.</summary>
    private string TabIdx(int t) => Tab64(t) ? "(ulong)" : "(uint)";

    /// <summary>The conversion of an index or length of table <paramref name="t"/> to the
    /// <c>uint</c> the bulk operations take: a table64's beyond 32 bits becomes uint.MaxValue,
    /// past any table's size, so the operation still traps.</summary>
    private string TabLen(int t) => Tab64(t) ? "Table.Length64" : "(uint)";

    private string AddrCast(int mem) => _m.MemoryOf(mem).Is64 ? "(ulong)" : "(uint)";

    private string Address(int mem, string addr, ulong offset, int size)
    {
        string M = mem == 0 ? "M" : "M" + mem.ToString(CultureInfo.InvariantCulture);
        bool is64 = _m.MemoryOf(mem).Is64;
        bool pre = _preChecked;
        _preChecked = false;
        if ((is64 || _mod.Options.BoundsChecks) && _mod.Options.Optimize)
        {
            if ((pre && !is64 && _mod.Options.BoundsChecks) || Covered(mem, addr, offset, size))
            {
                // An earlier check of the same address covers this access.
                string p = (_mod.Options.BoundsChecks && !SizeInLocal(mem) ? M + ".Base" : M) + " + (" + (is64 ? "ulong" : "uint") + ")" + addr;
                if (offset != 0) p += " + " + offset.ToString(CultureInfo.InvariantCulture) + "UL";
                return "(" + p + ")";
            }
            AddCheck(mem, addr, offset, size);
        }
        if (is64)
        {
            // A guard cannot cover a 64-bit address: one compare with the reservation's limit, the
            // guard after it covering the offset and width.
            if (!_mod.Options.BoundsChecks)
                return $"W.Ea64G({M}, L{M[1..]}, (ulong){addr}, {offset.ToString(CultureInfo.InvariantCulture)}UL, {size})";
            if (SizeInLocal(mem))
                return $"W.Ea64S({M}, S{M[1..]}, (ulong){addr}, {offset.ToString(CultureInfo.InvariantCulture)}UL, {size})";
            return $"W.Ea64({M}, (ulong){addr}, {offset.ToString(CultureInfo.InvariantCulture)}UL, {size})";
        }
        if (_mod.Options.BoundsChecks && SizeInLocal(mem))
            return $"W.EaS({M}, S{M[1..]}, (uint){addr}, {offset.ToString(CultureInfo.InvariantCulture)}UL, {size})";
        if (_mod.Options.BoundsChecks)
            return $"W.Ea({M}, (uint){addr}, {offset.ToString(CultureInfo.InvariantCulture)}UL, {size})";
        string a = $"{M} + (uint){addr}";
        if (offset != 0) a += " + " + offset.ToString(CultureInfo.InvariantCulture) + "UL";
        return "(" + a + ")";
    }

    private void Load(ref WasmReader r, ValType result, string ptrType, int size, string? cast)
    {
        var (mem, offset) = MemArg(ref r);
        var a = Pop();
        string baseExpr = AsValue(a);
        string kind = (cast ?? "") + ptrType;
        string? found = _mod.Options.Optimize ? FindFact(mem, baseExpr, offset, size, kind) : null;
        if (found != null && IsTemp(found) && found != Slot(_stack.Count, result))
        {
            // Copying the temp writes this depth's: what reads that temp below is materialized
            // first, which may overwrite the temp found. Look again after.
            BeforeWrite(UseTemp(_stack.Count, result), _stack.Count);
            found = FindFact(mem, baseExpr, offset, size, kind);
        }
        if (found is { } known)
        {
            // The value is at hand: the address was just loaded or stored.
            // A temp is copied to this depth's own: an entry may name the temp of its depth or of
            // those above it, never of one below (Materialize and BeforeWrite rely on it).
            if (IsTemp(known) && known != Slot(_stack.Count, result)) PushEffect(known, result);
            else if (IsIdentifier(known)) PushPure(known, result, [known]);
            else PushPure(known, result, [], isConst: true);
            return;
        }
        string expr = _mod.Options.OrderedMemory
            ? "Ordered.Load((" + ptrType + "*)" + Address(mem, baseExpr, offset, size) + ")"
            : "*(" + ptrType + "*)" + Address(mem, baseExpr, offset, size);
        if (cast != null) expr = cast + expr;
        _accessExpr = _mod.Options.Optimize && IsPureCode(baseExpr) ? " = " + expr + ";" : null;
        PushEffect(expr, result);
        _accessExpr = null;
        // Not when the load overwrote a variable its address reads.
        if (_mod.Options.Optimize && !Names(baseExpr, Peek().Expr)) AddFact(new MemFact(mem, baseExpr, offset, size, kind, Peek().Expr));
    }

    private void Store(ref WasmReader r, string ptrType, int size, string? cast)
    {
        var (mem, offset) = MemArg(ref r);
        var v = Pop();
        var a = Pop();
        string val = AsValue(v);
        if (cast != null) val = cast + val;
        string baseExpr = AsValue(a);
        string line = _mod.Options.OrderedMemory
            ? "Ordered.Store((" + ptrType + "*)" + Address(mem, baseExpr, offset, size) + ", " + val + ");"
            : "*(" + ptrType + "*)" + Address(mem, baseExpr, offset, size) + " = " + val + ";";
        if (_mod.Options.Optimize) _store = (mem, baseExpr, offset, size);
        Line(line);
        // A full-width store of a value at hand: a load of the same width finds the value.
        if (_mod.Options.Optimize && cast == null && (IsIdentifier(val) || IsLiteral(val)))
            AddFact(new MemFact(mem, baseExpr, offset, size, ptrType, val));
    }

    // ------------------------------------------------------------------ memory facts

    /// <summary>
    /// What straight-line code knows to be in memory: the bytes [<see cref="Offset"/>,
    /// <see cref="Offset"/> + <see cref="Size"/>) past <see cref="Base"/> in memory
    /// <see cref="Mem"/> hold <see cref="Value"/>, read as <see cref="Kind"/> (cast and pointer type
    /// of the load). Every label, call and memory operation other than a plain load or store forgets
    /// them all (<see cref="TrackFacts"/>); a store forgets those it may overlap; a write of a
    /// variable forgets those that name it.
    /// </summary>
    private sealed record MemFact(int Mem, string Base, ulong Offset, int Size, string Kind, string Value);

    private readonly List<MemFact> _facts = [];

    /// <summary>
    /// The bounds checks straight-line code has made: an access at <see cref="Base"/> +
    /// <see cref="Offset"/> of <see cref="Size"/> bytes in memory <see cref="Mem"/> was checked.
    /// Stores keep them (memory never shrinks); everything that forgets memory facts but stores
    /// forgets them too. wasm2go's memGuardCoverage, within straight-line code.
    /// </summary>
    private readonly List<(int Mem, string Base, ulong Offset, int Size)> _checks = [];

    /// <summary>Whether an earlier check of the same address implies the check of this access.</summary>
    private bool Covered(int mem, string baseExpr, ulong offset, int size)
    {
        bool guarded64 = !_mod.Options.BoundsChecks;
        bool is64 = _m.MemoryOf(mem).Is64;
        bool constant = TryConstAddress(baseExpr, is64, out ulong addr);
        foreach (var c in _checks)
        {
            if (c.Mem != mem) continue;
            if (c.Base != baseExpr)
            {
                // Two constant addresses (globals, per-CPU data): the earlier check proved its end in
                // bounds, so an access that ends no later is in bounds too. A guarded memory64's
                // check compares only the address with the limit; an address no higher passes too.
                if (!constant || !TryConstAddress(c.Base, is64, out ulong caddr)) continue;
                UInt128 end = (UInt128)addr + offset + (ulong)size, cend = (UInt128)caddr + c.Offset + (ulong)c.Size;
                if (end <= cend) return true;
                if (guarded64 && addr <= caddr && c.Offset + (ulong)c.Size <= Guard64 && offset + (ulong)size <= Guard64) return true;
                continue;
            }
            // A guarded memory64 checks the address against its limit, and the guard covers any
            // offset and width within it.
            if (guarded64)
            {
                if (c.Offset + (ulong)c.Size <= Guard64 && offset + (ulong)size <= Guard64) return true;
            }
            // Otherwise the bytes up to the end of the earlier access are in bounds, and so is any
            // access of the same address ending no later.
            else if (offset + (ulong)size <= c.Offset + (ulong)c.Size && offset + (ulong)size >= offset) return true;
        }
        return false;
    }

    /// <summary>The address a constant address expression (an integer literal) stands for, as the
    /// access reads it: a wasm32 address is the literal's low 32 bits.</summary>
    private static bool TryConstAddress(string expr, bool is64, out ulong value)
    {
        value = 0;
        if (!IsLiteral(expr)) return false;
        var t = expr.AsSpan();
        if (t.Length > 2 && t[0] == '(' && t[^1] == ')') t = t[1..^1];
        t = t.TrimEnd("uUlL");
        if (!long.TryParse(t, System.Globalization.NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long v)) return false;
        value = is64 ? (ulong)v : (uint)v;
        return true;
    }

    private void AddCheck(int mem, string baseExpr, ulong offset, int size)
    {
        if (baseExpr.Length > 200 || !IsStableExpr(baseExpr)) return;
        _checks.Add((mem, baseExpr, offset, size));
        if (_checks.Count > 64) _checks.RemoveAt(0);
    }

    // A load or store about to be emitted, whose check (W.Ea and the like) has no other effect.
    private string? _accessExpr;

    // LinearMemory.Guard64: the guard after a memory64's limit.
    private const ulong Guard64 = (4UL << 30) + 65536;
    private (int Mem, string Base, ulong Offset, int Size)? _store;

    private void ForgetAll()
    {
        _facts.Clear();
        _checks.Clear();
    }

    private string? FindFact(int mem, string baseExpr, ulong offset, int size, string kind)
    {
        foreach (var f in _facts)
            if (f.Mem == mem && f.Offset == offset && f.Size == size && f.Kind == kind && f.Base == baseExpr) return f.Value;
        return null;
    }

    private void AddFact(MemFact fact)
    {
        // Only what a later load can name again: a base with no effect, and a value that stays put
        // until one of the variables it names is written.
        if (fact.Base.Length > 200 || !IsStableExpr(fact.Base)) return;
        _facts.RemoveAll(f => f.Mem == fact.Mem && f.Base == fact.Base && f.Offset == fact.Offset && f.Size == fact.Size && f.Kind == fact.Kind);
        _facts.Add(fact);
        if (_facts.Count > 64) _facts.RemoveAt(0);
    }

    private static bool IsTemp(string s) =>
        s.Length >= 2 && "ijfdrv".Contains(s[0]) && s.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0;

    private static bool IsIdentifier(string s) =>
        s.Length > 0 && (char.IsLetter(s[0]) || s[0] == '_') && s.AsSpan().IndexOfAnyExcept(IdentChars) < 0;

    private static readonly System.Buffers.SearchValues<char> IdentChars =
        System.Buffers.SearchValues.Create("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_");

    /// <summary>
    /// A number literal, as the emitter writes constants: <c>5</c>, <c>(-2L)</c>, <c>0x10UL</c>.
    /// Not an expression that starts with one, such as <c>(4096 - l2)</c>: that reads variables.
    /// </summary>
    private static bool IsLiteral(string s)
    {
        var t = s.AsSpan();
        if (t.Length > 2 && t[0] == '(' && t[^1] == ')') t = t[1..^1];
        if (t.Length > 0 && t[0] == '-') t = t[1..];
        return t.Length > 0 && t.Length < 40 && char.IsAsciiDigit(t[0]) && t.IndexOfAnyExcept(LiteralChars) < 0;
    }

    private static readonly System.Buffers.SearchValues<char> LiteralChars =
        System.Buffers.SearchValues.Create("0123456789abcdefABCDEFxXuUlLmM.");

    /// <summary>An expression that reads only locals, temps and constants (no memory, no call, no global).</summary>
    private static bool IsStableExpr(string s)
    {
        if (s.Contains('*') && s.Contains("*(")) return false;
        if (s.Contains("m.") || s.Contains('[') || s.Contains("W.") || s.Contains("Unsafe")) return false;
        return true;
    }

    /// <summary>Updates the memory facts for a statement about to be emitted.</summary>
    private void TrackFacts(string s)
    {
        if (_store is { } st)
        {
            _store = null;
            // A store forgets what it may overlap: everything at another base (whose address is
            // unknown), and at the same base the overlapping bytes.
            _facts.RemoveAll(f => f.Mem == st.Mem && (f.Base != st.Base || (f.Offset < st.Offset + (ulong)st.Size && st.Offset < f.Offset + (ulong)f.Size)));
            return;
        }
        if (_facts.Count == 0 && _checks.Count == 0) return;
        if (s == StepLine) return; // the step budget touches no memory of the module
        // `if (cond) goto L;` and `goto L;`: the code that follows is reached only from here.
        if (s.StartsWith("goto ", StringComparison.Ordinal) ||
            (s.StartsWith("if (", StringComparison.Ordinal) && s.EndsWith(';') && s.Contains(") goto L", StringComparison.Ordinal) && IsPureCode(s)))
            return;
        int eq = s.IndexOf(" = ", StringComparison.Ordinal);
        bool access = _accessExpr != null && s.EndsWith(_accessExpr, StringComparison.Ordinal);
        if (eq > 0 && s.EndsWith(';') && IsIdentifier(s[..eq]) && (access || IsPureCode(s.AsSpan(eq + 3))))
        {
            string name = s[..eq];
            if (name.StartsWith('M') && name.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0) { ForgetAll(); return; }
            _facts.RemoveAll(f => Names(f.Base, name) || Names(f.Value, name));
            _checks.RemoveAll(c => Names(c.Base, name));
            return;
        }
        // A label, a call, a memory operation of another kind, a block of code: forget everything.
        ForgetAll();
    }

    /// <summary>Whether code (an expression or condition) has no effect on memory: no call, no store.</summary>
    private static bool IsPureCode(ReadOnlySpan<char> s) =>
        !HasCall(s) && !s.Contains("m.", StringComparison.Ordinal) &&
        !s.Contains("W.", StringComparison.Ordinal) && !s.Contains("Atomics", StringComparison.Ordinal) &&
        !s.Contains("Unsafe", StringComparison.Ordinal) && !s.Contains(" = ", StringComparison.Ordinal) &&
        !s.Contains("++", StringComparison.Ordinal) && !s.Contains("--", StringComparison.Ordinal) &&
        !s.Contains("Invoke", StringComparison.Ordinal) && !s.Contains('{');

    /// <summary>Whether code calls something: a name right before a parenthesis (casts have none).</summary>
    private static bool HasCall(ReadOnlySpan<char> s)
    {
        for (int i = s.IndexOf('('); i >= 0; )
        {
            if (i > 0 && IdentChars.Contains(s[i - 1]) && !s[..i].EndsWith("unchecked", StringComparison.Ordinal)) return true;
            int next = s[(i + 1)..].IndexOf('(');
            i = next < 0 ? -1 : i + 1 + next;
        }
        return false;
    }

    private static bool Names(string expr, string name)
    {
        int i = 0;
        while ((i = expr.IndexOf(name, i, StringComparison.Ordinal)) >= 0)
        {
            bool before = i == 0 || !IdentChars.Contains(expr[i - 1]);
            bool after = i + name.Length == expr.Length || !IdentChars.Contains(expr[i + name.Length]);
            if (before && after) return true;
            i += name.Length;
        }
        return false;
    }

    // ------------------------------------------------------------------ atomics (threads)

    /// <summary>Width in bytes and whether the value is i64, of the seven variants of each atomic group.</summary>
    private static readonly (int Size, bool I64)[] s_atomicVariants =
        [(4, false), (8, true), (1, false), (2, false), (1, true), (2, true), (4, true)];

    private static string UnsignedType(int size) => size switch { 1 => "byte", 2 => "ushort", 4 => "uint", _ => "ulong" };

    private string AtomicAddress(int mem, Val addr, ulong offset, int size) =>
        "Atomics.Aligned(" + Address(mem, AsValue(addr), offset, size) + ", " + size.ToString(CultureInfo.InvariantCulture) + ")";

    private void AtomicInstr(ref WasmReader r)
    {
        uint sub = r.ReadU32();
        switch (sub)
        {
            case 0x00:
                {
                    var (mem, offset) = MemArg(ref r);
                    var count = Pop();
                    var a = Pop();
                    PushEffect($"Atomics.Notify(m.Mem{mem}, {AtomicAddress(mem, a, offset, 4)}, (uint){AsValue(count)})", ValType.I32);
                    return;
                }
            case 0x01 or 0x02:
                {
                    var (mem, offset) = MemArg(ref r);
                    var timeout = Pop();
                    var expected = Pop();
                    var a = Pop();
                    int size = sub == 0x01 ? 4 : 8;
                    // With a step budget a wait is also where an interrupt is noticed (and it ends the wait).
                    string budget = _mod.Options.StepBudget || _mod.Options.InterruptChecks ? ", m.__steps" : "";
                    PushEffect($"Atomics.Wait{size * 8}(m.Mem{mem}, {AtomicAddress(mem, a, offset, size)}, {AsValue(expected)}, {AsValue(timeout)}{budget})", ValType.I32);
                    return;
                }
            case 0x03:
                if (r.ReadByte() != 0) throw new WasmFormatException("malformed atomic.fence");
                Line("Atomics.Fence();");
                return;
            case >= 0x10 and <= 0x16:
                {
                    var (size, i64) = s_atomicVariants[sub - 0x10];
                    var (mem, offset) = MemArg(ref r);
                    var a = Pop();
                    PushEffect($"({(i64 ? "long" : "int")})Atomics.Load{size * 8}({AtomicAddress(mem, a, offset, size)})", i64 ? ValType.I64 : ValType.I32);
                    return;
                }
            case >= 0x17 and <= 0x1D:
                {
                    var (size, _) = s_atomicVariants[sub - 0x17];
                    var (mem, offset) = MemArg(ref r);
                    var v = Pop();
                    var a = Pop();
                    Line($"Atomics.Store{size * 8}({AtomicAddress(mem, a, offset, size)}, ({UnsignedType(size)}){AsValue(v)});");
                    return;
                }
            case >= 0x1E and <= 0x4E:
                {
                    int group = (int)(sub - 0x1E) / 7;
                    var (size, i64) = s_atomicVariants[(sub - 0x1E) % 7];
                    string op = group switch { 0 => "Add", 1 => "Sub", 2 => "And", 3 => "Or", 4 => "Xor", 5 => "Xchg", _ => "Cmpxchg" };
                    var (mem, offset) = MemArg(ref r);
                    string ut = UnsignedType(size);
                    string args;
                    Val a;
                    if (group == 6)
                    {
                        var replacement = Pop();
                        var expected = Pop();
                        a = Pop();
                        args = $"({ut}){AsValue(expected)}, ({ut}){AsValue(replacement)}";
                    }
                    else
                    {
                        var v = Pop();
                        a = Pop();
                        args = $"({ut}){AsValue(v)}";
                    }
                    PushEffect($"({(i64 ? "long" : "int")})Atomics.{op}{size * 8}({AtomicAddress(mem, a, offset, size)}, {args})", i64 ? ValType.I64 : ValType.I32);
                    return;
                }
        }
        throw new WasmFormatException($"function {_funcIndex}: unknown atomic instruction 0xfe {sub}");
    }

    internal static void SkipAtomicImmediates(ref WasmReader r)
    {
        uint sub = r.ReadU32();
        if (sub == 0x03) r.ReadByte();
        else SkipMemArg(ref r);
    }

    // ------------------------------------------------------------------ SIMD (v128)

    /// <summary>The v128 operations without immediates: helper of <c>Simd</c> and operand shape
    /// (u: v128 → v128, b: v128 v128 → v128, t: three v128, i: v128 → i32, s: v128 i32 → v128,
    /// sp:T: T → v128).</summary>
    private static readonly Dictionary<uint, (string Name, string Kind)> s_simdOps = new()
    {
        [14] = ("Swizzle", "b"),
        [15] = ("SplatI8", "sp:I32"),
        [16] = ("SplatI16", "sp:I32"),
        [17] = ("SplatI32", "sp:I32"),
        [18] = ("SplatI64", "sp:I64"),
        [19] = ("SplatF32", "sp:F32"),
        [20] = ("SplatF64", "sp:F64"),
        [35] = ("I8Eq", "b"),
        [36] = ("I8Ne", "b"),
        [37] = ("I8LtS", "b"),
        [38] = ("I8LtU", "b"),
        [39] = ("I8GtS", "b"),
        [40] = ("I8GtU", "b"),
        [41] = ("I8LeS", "b"),
        [42] = ("I8LeU", "b"),
        [43] = ("I8GeS", "b"),
        [44] = ("I8GeU", "b"),
        [45] = ("I16Eq", "b"),
        [46] = ("I16Ne", "b"),
        [47] = ("I16LtS", "b"),
        [48] = ("I16LtU", "b"),
        [49] = ("I16GtS", "b"),
        [50] = ("I16GtU", "b"),
        [51] = ("I16LeS", "b"),
        [52] = ("I16LeU", "b"),
        [53] = ("I16GeS", "b"),
        [54] = ("I16GeU", "b"),
        [55] = ("I32Eq", "b"),
        [56] = ("I32Ne", "b"),
        [57] = ("I32LtS", "b"),
        [58] = ("I32LtU", "b"),
        [59] = ("I32GtS", "b"),
        [60] = ("I32GtU", "b"),
        [61] = ("I32LeS", "b"),
        [62] = ("I32LeU", "b"),
        [63] = ("I32GeS", "b"),
        [64] = ("I32GeU", "b"),
        [65] = ("F32Eq", "b"),
        [66] = ("F32Ne", "b"),
        [67] = ("F32Lt", "b"),
        [68] = ("F32Gt", "b"),
        [69] = ("F32Le", "b"),
        [70] = ("F32Ge", "b"),
        [71] = ("F64Eq", "b"),
        [72] = ("F64Ne", "b"),
        [73] = ("F64Lt", "b"),
        [74] = ("F64Gt", "b"),
        [75] = ("F64Le", "b"),
        [76] = ("F64Ge", "b"),
        [77] = ("Not", "u"),
        [78] = ("And", "b"),
        [79] = ("AndNot", "b"),
        [80] = ("Or", "b"),
        [81] = ("Xor", "b"),
        [82] = ("BitSelect", "t"),
        [83] = ("AnyTrue", "i"),
        [94] = ("F32DemoteF64Zero", "u"),
        [95] = ("F64PromoteLowF32", "u"),
        [96] = ("I8Abs", "u"),
        [97] = ("I8Neg", "u"),
        [98] = ("I8Popcnt", "u"),
        [99] = ("I8AllTrue", "i"),
        [100] = ("I8Bitmask", "i"),
        [101] = ("I8NarrowI16S", "b"),
        [102] = ("I8NarrowI16U", "b"),
        [103] = ("F32Ceil", "u"),
        [104] = ("F32Floor", "u"),
        [105] = ("F32Trunc", "u"),
        [106] = ("F32Nearest", "u"),
        [107] = ("I8Shl", "s"),
        [108] = ("I8ShrS", "s"),
        [109] = ("I8ShrU", "s"),
        [110] = ("I8Add", "b"),
        [111] = ("I8AddSatS", "b"),
        [112] = ("I8AddSatU", "b"),
        [113] = ("I8Sub", "b"),
        [114] = ("I8SubSatS", "b"),
        [115] = ("I8SubSatU", "b"),
        [116] = ("F64Ceil", "u"),
        [117] = ("F64Floor", "u"),
        [118] = ("I8MinS", "b"),
        [119] = ("I8MinU", "b"),
        [120] = ("I8MaxS", "b"),
        [121] = ("I8MaxU", "b"),
        [122] = ("F64Trunc", "u"),
        [123] = ("I8AvgrU", "b"),
        [124] = ("I16ExtaddPairwiseI8S", "u"),
        [125] = ("I16ExtaddPairwiseI8U", "u"),
        [126] = ("I32ExtaddPairwiseI16S", "u"),
        [127] = ("I32ExtaddPairwiseI16U", "u"),
        [128] = ("I16Abs", "u"),
        [129] = ("I16Neg", "u"),
        [130] = ("I16Q15MulrSatS", "b"),
        [131] = ("I16AllTrue", "i"),
        [132] = ("I16Bitmask", "i"),
        [133] = ("I16NarrowI32S", "b"),
        [134] = ("I16NarrowI32U", "b"),
        [135] = ("I16ExtendLowI8S", "u"),
        [136] = ("I16ExtendHighI8S", "u"),
        [137] = ("I16ExtendLowI8U", "u"),
        [138] = ("I16ExtendHighI8U", "u"),
        [139] = ("I16Shl", "s"),
        [140] = ("I16ShrS", "s"),
        [141] = ("I16ShrU", "s"),
        [142] = ("I16Add", "b"),
        [143] = ("I16AddSatS", "b"),
        [144] = ("I16AddSatU", "b"),
        [145] = ("I16Sub", "b"),
        [146] = ("I16SubSatS", "b"),
        [147] = ("I16SubSatU", "b"),
        [148] = ("F64Nearest", "u"),
        [149] = ("I16Mul", "b"),
        [150] = ("I16MinS", "b"),
        [151] = ("I16MinU", "b"),
        [152] = ("I16MaxS", "b"),
        [153] = ("I16MaxU", "b"),
        [155] = ("I16AvgrU", "b"),
        [156] = ("I16ExtmulLowI8S", "b"),
        [157] = ("I16ExtmulHighI8S", "b"),
        [158] = ("I16ExtmulLowI8U", "b"),
        [159] = ("I16ExtmulHighI8U", "b"),
        [160] = ("I32Abs", "u"),
        [161] = ("I32Neg", "u"),
        [163] = ("I32AllTrue", "i"),
        [164] = ("I32Bitmask", "i"),
        [167] = ("I32ExtendLowI16S", "u"),
        [168] = ("I32ExtendHighI16S", "u"),
        [169] = ("I32ExtendLowI16U", "u"),
        [170] = ("I32ExtendHighI16U", "u"),
        [171] = ("I32Shl", "s"),
        [172] = ("I32ShrS", "s"),
        [173] = ("I32ShrU", "s"),
        [174] = ("I32Add", "b"),
        [177] = ("I32Sub", "b"),
        [181] = ("I32Mul", "b"),
        [182] = ("I32MinS", "b"),
        [183] = ("I32MinU", "b"),
        [184] = ("I32MaxS", "b"),
        [185] = ("I32MaxU", "b"),
        [186] = ("I32DotI16S", "b"),
        [188] = ("I32ExtmulLowI16S", "b"),
        [189] = ("I32ExtmulHighI16S", "b"),
        [190] = ("I32ExtmulLowI16U", "b"),
        [191] = ("I32ExtmulHighI16U", "b"),
        [192] = ("I64Abs", "u"),
        [193] = ("I64Neg", "u"),
        [195] = ("I64AllTrue", "i"),
        [196] = ("I64Bitmask", "i"),
        [199] = ("I64ExtendLowI32S", "u"),
        [200] = ("I64ExtendHighI32S", "u"),
        [201] = ("I64ExtendLowI32U", "u"),
        [202] = ("I64ExtendHighI32U", "u"),
        [203] = ("I64Shl", "s"),
        [204] = ("I64ShrS", "s"),
        [205] = ("I64ShrU", "s"),
        [206] = ("I64Add", "b"),
        [209] = ("I64Sub", "b"),
        [213] = ("I64Mul", "b"),
        [214] = ("I64Eq", "b"),
        [215] = ("I64Ne", "b"),
        [216] = ("I64LtS", "b"),
        [217] = ("I64GtS", "b"),
        [218] = ("I64LeS", "b"),
        [219] = ("I64GeS", "b"),
        [220] = ("I64ExtmulLowI32S", "b"),
        [221] = ("I64ExtmulHighI32S", "b"),
        [222] = ("I64ExtmulLowI32U", "b"),
        [223] = ("I64ExtmulHighI32U", "b"),
        [224] = ("F32Abs", "u"),
        [225] = ("F32Neg", "u"),
        [227] = ("F32Sqrt", "u"),
        [228] = ("F32Add", "b"),
        [229] = ("F32Sub", "b"),
        [230] = ("F32Mul", "b"),
        [231] = ("F32Div", "b"),
        [232] = ("F32Min", "b"),
        [233] = ("F32Max", "b"),
        [234] = ("F32Pmin", "b"),
        [235] = ("F32Pmax", "b"),
        [236] = ("F64Abs", "u"),
        [237] = ("F64Neg", "u"),
        [239] = ("F64Sqrt", "u"),
        [240] = ("F64Add", "b"),
        [241] = ("F64Sub", "b"),
        [242] = ("F64Mul", "b"),
        [243] = ("F64Div", "b"),
        [244] = ("F64Min", "b"),
        [245] = ("F64Max", "b"),
        [246] = ("F64Pmin", "b"),
        [247] = ("F64Pmax", "b"),
        [248] = ("I32TruncSatF32S", "u"),
        [249] = ("I32TruncSatF32U", "u"),
        [250] = ("F32ConvertI32S", "u"),
        [251] = ("F32ConvertI32U", "u"),
        [252] = ("I32TruncSatF64SZero", "u"),
        [253] = ("I32TruncSatF64UZero", "u"),
        [254] = ("F64ConvertLowI32S", "u"),
        [255] = ("F64ConvertLowI32U", "u"),
    };

    private static readonly Dictionary<uint, (string Name, int Size)> s_simdLoads = new()
    {
        [0] = ("Load", 16), [1] = ("Load8x8S", 8), [2] = ("Load8x8U", 8), [3] = ("Load16x4S", 8), [4] = ("Load16x4U", 8),
        [5] = ("Load32x2S", 8), [6] = ("Load32x2U", 8), [7] = ("Load8Splat", 1), [8] = ("Load16Splat", 2),
        [9] = ("Load32Splat", 4), [10] = ("Load64Splat", 8), [92] = ("Load32Zero", 4), [93] = ("Load64Zero", 8),
    };

    private static string SimdConst(ReadOnlySpan<byte> b) =>
        "Simd.Const(0x" + BitConverter.ToUInt64(b[..8]).ToString("X16", CultureInfo.InvariantCulture) + "UL, 0x"
        + BitConverter.ToUInt64(b[8..]).ToString("X16", CultureInfo.InvariantCulture) + "UL)";

    private void SimdInstr(ref WasmReader r)
    {
        uint sub = r.ReadU32();
        if (s_simdLoads.TryGetValue(sub, out var ld))
        {
            var (mem, offset) = MemArg(ref r);
            var a = Pop();
            PushEffect("Simd." + ld.Name + "(" + Address(mem, AsValue(a), offset, ld.Size) + ")", ValType.V128);
            return;
        }
        if (s_simdOps.TryGetValue(sub, out var op))
        {
            switch (op.Kind)
            {
                case "u": { var a = Pop(); PushPure("Simd." + op.Name + "(" + a.Expr + ")", ValType.V128, a.Refs); break; }
                case "b": { var b = Pop(); var a = Pop(); PushPure("Simd." + op.Name + "(" + a.Expr + ", " + b.Expr + ")", ValType.V128, Union(a.Refs, b.Refs)); break; }
                case "t": { var c = Pop(); var b = Pop(); var a = Pop(); PushPure("Simd." + op.Name + "(" + a.Expr + ", " + b.Expr + ", " + c.Expr + ")", ValType.V128, Union(a.Refs, b.Refs, c.Refs)); break; }
                case "i": { var a = Pop(); PushPure("Simd." + op.Name + "(" + a.Expr + ")", ValType.I32, a.Refs); break; }
                case "s": { var n = Pop(); var a = Pop(); PushPure("Simd." + op.Name + "(" + a.Expr + ", " + AsValue(n) + ")", ValType.V128, Union(a.Refs, n.Refs)); break; }
                default: { var a = Pop(); PushPure("Simd." + op.Name + "(" + AsValue(a) + ")", ValType.V128, a.Refs); break; }
            }
            return;
        }
        switch (sub)
        {
            case 11:
                {
                    var (mem, offset) = MemArg(ref r);
                    var v = Pop();
                    var a = Pop();
                    Line("Simd.Store(" + Address(mem, AsValue(a), offset, 16) + ", " + v.Expr + ");");
                    return;
                }
            case 12:
                PushPure(SimdConst(r.ReadBytes(16)), ValType.V128, [], isConst: true);
                return;
            case 13:
                {
                    byte[] lanes = r.ReadBytes(16).ToArray();
                    foreach (var l in lanes) if (l >= 32) throw new WasmFormatException("invalid lane index");
                    var b = Pop();
                    var a = Pop();
                    static string Hex(ReadOnlySpan<byte> l) => "0x" + BitConverter.ToUInt64(l).ToString("X16", CultureInfo.InvariantCulture) + "UL";
                    // Values on the stack have no effect, so an operand no lane picks can go: a shuffle
                    // of one vector is one table lookup.
                    if (lanes.All(l => l < 16))
                        PushPure("Simd.Shuffle(" + a.Expr + ", " + Hex(lanes[..8]) + ", " + Hex(lanes[8..]) + ")", ValType.V128, a.Refs);
                    else if (lanes.All(l => l >= 16))
                    {
                        var own = lanes.Select(l => (byte)(l - 16)).ToArray();
                        PushPure("Simd.Shuffle(" + b.Expr + ", " + Hex(own[..8]) + ", " + Hex(own[8..]) + ")", ValType.V128, b.Refs);
                    }
                    else
                        PushPure("Simd.Shuffle(" + a.Expr + ", " + b.Expr + ", " + Hex(lanes[..8]) + ", " + Hex(lanes[8..]) + ")", ValType.V128, Union(a.Refs, b.Refs));
                    return;
                }
            case >= 21 and <= 34:
                {
                    int lane = r.ReadByte();
                    var (name, lanes, type, replace) = sub switch
                    {
                        21 => ("ExtractI8S", 16, ValType.I32, false),
                        22 => ("ExtractI8U", 16, ValType.I32, false),
                        23 => ("ReplaceI8", 16, ValType.I32, true),
                        24 => ("ExtractI16S", 8, ValType.I32, false),
                        25 => ("ExtractI16U", 8, ValType.I32, false),
                        26 => ("ReplaceI16", 8, ValType.I32, true),
                        27 => ("ExtractI32", 4, ValType.I32, false),
                        28 => ("ReplaceI32", 4, ValType.I32, true),
                        29 => ("ExtractI64", 2, ValType.I64, false),
                        30 => ("ReplaceI64", 2, ValType.I64, true),
                        31 => ("ExtractF32", 4, ValType.F32, false),
                        32 => ("ReplaceF32", 4, ValType.F32, true),
                        33 => ("ExtractF64", 2, ValType.F64, false),
                        _ => ("ReplaceF64", 2, ValType.F64, true),
                    };
                    if (lane >= lanes) throw new WasmFormatException("invalid lane index");
                    string l = lane.ToString(CultureInfo.InvariantCulture);
                    if (replace)
                    {
                        var x = Pop();
                        var v = Pop();
                        PushPure("Simd." + name + "(" + v.Expr + ", " + l + ", " + AsValue(x) + ")", ValType.V128, Union(v.Refs, x.Refs));
                    }
                    else
                    {
                        var v = Pop();
                        PushPure("Simd." + name + "(" + v.Expr + ", " + l + ")", type, v.Refs);
                    }
                    return;
                }
            case >= 84 and <= 91:
                {
                    var (mem, offset) = MemArg(ref r);
                    int lane = r.ReadByte();
                    int size = 1 << (int)((sub - 84) & 3);
                    if (lane >= 16 / size) throw new WasmFormatException("invalid lane index");
                    string l = lane.ToString(CultureInfo.InvariantCulture);
                    string bits = (size * 8).ToString(CultureInfo.InvariantCulture);
                    var v = Pop();
                    var a = Pop();
                    if (sub <= 87)
                        PushEffect("Simd.Load" + bits + "Lane(" + Address(mem, AsValue(a), offset, size) + ", " + v.Expr + ", " + l + ")", ValType.V128);
                    else
                        Line("Simd.Store" + bits + "Lane(" + Address(mem, AsValue(a), offset, size) + ", " + v.Expr + ", " + l + ");");
                    return;
                }
        }
        throw new NotSupportedException($"function {_funcIndex}: SIMD instruction 0xfd {sub} is not supported");
    }

    /// <summary>Skips the immediates of a SIMD instruction.</summary>
    internal static void SkipSimdImmediates(ref WasmReader r)
    {
        uint sub = r.ReadU32();
        switch (sub)
        {
            case <= 11 or 92 or 93:
                SkipMemArg(ref r);
                break;
            case 12 or 13:
                r.ReadBytes(16);
                break;
            case >= 21 and <= 34:
                r.ReadByte();
                break;
            case >= 84 and <= 91:
                SkipMemArg(ref r);
                r.ReadByte();
                break;
        }
    }

    private static void SkipMemArg(ref WasmReader r)
    {
        uint align = r.ReadU32();
        if ((align & 0x40) != 0) r.ReadU32();
        r.ReadU64();
    }

    // ------------------------------------------------------------------ exception handling

    private List<(byte Kind, int Tag, Ctrl Target)> ReadCatches(ref WasmReader r)
    {
        uint n = r.ReadU32();
        var list = new List<(byte, int, Ctrl)>((int)Math.Min(n, 64));
        for (uint i = 0; i < n; i++)
        {
            byte kind = r.ReadByte();
            if (kind > 3) throw new WasmFormatException("malformed catch clause");
            int tag = kind <= 1 ? (int)r.ReadU32() : -1;
            if (tag >= 0) _m.TagTypeOf(tag);
            // Labels count from outside the try_table.
            list.Add((kind, tag, Target(r.ReadU32())));
        }
        return list;
    }

    private string TagField(int tag) => "m.Tag" + tag.ToString(CultureInfo.InvariantCulture);

    /// <summary>The filter that lets through exceptions not on their way to a delegate target past this try.</summary>
    private static string PassFilter(Ctrl c, string ex) =>
        "(" + ex + ".Delegate == 0 || " + ex + ".Delegate == " + c.TryId.ToString(CultureInfo.InvariantCulture) + ")";

    private string CatchFilter(Ctrl c, string ex, int tag) =>
        tag < 0 ? PassFilter(c, ex) : PassFilter(c, ex) + " && " + ex + ".Tag == " + TagField(tag);

    /// <summary>Pushes the values of the exception in <paramref name="ex"/> thrown with <paramref name="tag"/>.</summary>
    private void PushExceptionValues(string ex, int tag)
    {
        var t = _m.TagTypeOf(tag);
        for (int i = 0; i < t.Params.Length; i++)
        {
            string v = ex + ".Values[" + i.ToString(CultureInfo.InvariantCulture) + "]";
            var pt = t.Params[i];
            PushPure(pt is ValType.I32 or ValType.I64 or ValType.F32 or ValType.F64 or ValType.V128 ? "((" + ModuleEmitter.CsType(pt) + ")" + v + "!)" : v, pt, []);
        }
    }

    private void Throw(int tag)
    {
        var t = _m.TagTypeOf(tag);
        if (t.Results.Length != 0) throw new WasmFormatException("non-empty tag result type");
        var vals = new string[t.Params.Length];
        for (int i = vals.Length - 1; i >= 0; i--) vals[i] = AsValue(Pop());
        Line("throw new WasmException(" + TagField(tag) + ", new object?[] { " + string.Join(", ", vals) + " });");
        EnterUnreachable();
    }

    /// <summary>A catch handler of a try_table: the exception's values (and the exnref) go to the target label.</summary>
    private void EmitTryTableCatches(Ctrl c)
    {
        int k = 0;
        foreach (var (kind, tag, target) in c.Catches!)
        {
            string ex = "ex" + c.Label + "_" + (k++).ToString(CultureInfo.InvariantCulture);
            Line("catch (WasmException " + ex + ") when (" + CatchFilter(c, ex, tag) + ")");
            Line("{");
            Line("    " + ex + ".Delegate = 0;");
            var saved = _stack.GetRange(c.Height, _stack.Count - c.Height);
            _stack.RemoveRange(c.Height, _stack.Count - c.Height);
            if (tag >= 0) PushExceptionValues(ex, tag);
            if (kind is 1 or 3) PushPure(ex, ValType.ExnRef, []);
            if (_stack.Count - c.Height != target.BranchTypes.Length) throw new WasmFormatException("type mismatch in catch clause");
            foreach (var l in BranchCode(target).Split('\n', StringSplitOptions.RemoveEmptyEntries)) Line("    " + l.TrimStart());
            _stack.RemoveRange(c.Height, _stack.Count - c.Height);
            _stack.AddRange(saved);
            Line("}");
            c.HasCatch = true;
        }
    }

    /// <summary>An exception delegated to <paramref name="c"/> that none of its handlers took goes on as usual.</summary>
    private void EmitDelegatePassThrough(Ctrl c)
    {
        string ex = "ex" + c.Label + "_d";
        Line("catch (WasmException " + ex + ") when (" + ex + ".Delegate == " + c.TryId.ToString(CultureInfo.InvariantCulture) + ") { " + ex + ".Delegate = 0; throw; }");
    }

    /// <summary>Ends the try body or the catch before it, and starts a catch of a legacy try.</summary>
    private void Catch(int tag)
    {
        var c = _ctrls[^1];
        if (c.Kind != CtrlKind.Try) throw new WasmFormatException("catch without try");
        if (tag >= 0) _m.TagTypeOf(tag);
        if (!_unreachable)
        {
            for (int i = c.Height; i < _stack.Count; i++) Materialize(i);
            CheckHeight(c, c.Results.Length);
            c.FallsOut = true;
        }
        Line("}");
        string ex = "ex" + c.Label + "_" + (c.HasCatch ? "c" + _labels++.ToString(CultureInfo.InvariantCulture) : "0");
        Line("catch (WasmException " + ex + ") when (" + CatchFilter(c, ex, tag) + ")");
        Line("{");
        Line(ex + ".Delegate = 0;");
        c.InCatch = true;
        c.HasCatch = true;
        c.ExnVar = ex;
        _unreachable = false;
        _stack.RemoveRange(c.Height, _stack.Count - c.Height);
        if (tag >= 0) PushExceptionValues(ex, tag);
    }

    private void Rethrow(uint depth)
    {
        var t = Target(depth);
        if (t.Kind != CtrlKind.Try || !t.InCatch) throw new WasmFormatException("invalid rethrow label");
        Line("throw " + t.ExnVar + ";");
        EnterUnreachable();
    }

    /// <summary>Ends a legacy try whose exceptions go to the handlers of an outer try (or to the caller).</summary>
    private void Delegate(uint depth)
    {
        var c = _ctrls[^1];
        if (c.Kind != CtrlKind.Try || c.InCatch) throw new WasmFormatException("delegate without try");
        // The label counts from outside this try.
        if (depth + 1 >= _ctrls.Count) throw new WasmFormatException("unknown label");
        int id = -1;
        for (int k = _ctrls.Count - 2 - (int)depth; k >= 0; k--)
        {
            var t = _ctrls[k];
            if ((t.Kind == CtrlKind.Try && !t.InCatch) || t.Kind == CtrlKind.TryTable)
            {
                id = t.TryId;
                t.DelegateTarget = true;
                break;
            }
        }
        if (id < 0) _delegateToCaller = true;
        if (!_unreachable)
        {
            for (int i = c.Height; i < _stack.Count; i++) Materialize(i);
            CheckHeight(c, c.Results.Length);
            c.FallsOut = true;
        }
        Line("}");
        string ex = "ex" + c.Label + "_g";
        Line("catch (WasmException " + ex + ") when (" + PassFilter(c, ex) + ") { " + ex + ".Delegate = " + id.ToString(CultureInfo.InvariantCulture) + "; throw; }");
        c.HasCatch = true;
        _unreachable = !c.FallsOut;
        // The rest is the end of the block, without closing the try again.
        // An inner delegate that chose this try needs no pass-through: the handler above takes
        // every exception delegated here and sends it on.
        c.Kind = CtrlKind.Block;
        c.DelegateTarget = false;
        End();
    }

    // ------------------------------------------------------------------ tail calls

    /// <summary>
    /// The method callers see for a function that makes tail calls: it calls the body and then
    /// runs the pending tail calls the body leaves behind (see <c>TailCall</c>).
    /// </summary>
    private void EmitTailWrapper(StringBuilder sb, string name)
    {
        string ret = ModuleEmitter.ReturnType(_type.Results);
        sb.Append("    internal static ").Append(ret).Append(' ').Append(name).Append('(').Append(_mod.ClassName).Append(" m");
        var args = new StringBuilder("m");
        for (int i = 0; i < _type.Params.Length; i++)
        {
            sb.Append(", ").Append(ModuleEmitter.CsType(_type.Params[i])).Append(" l").Append(i);
            args.Append(", l").Append(i);
        }
        sb.Append(")\n    {\n");
        string call = name + ModuleEmitter.TailBodySuffix + "(" + args + ")";
        if (_type.Results.Length == 0)
        {
            sb.Append("        ").Append(call).Append(";\n");
            sb.Append("        while (TailCall.Thunk != 0) { nint t = TailCall.Thunk; TailCall.Thunk = 0; ((delegate*<void>)t)(); }\n");
        }
        else
        {
            sb.Append("        var r = ").Append(call).Append(";\n");
            sb.Append("        while (TailCall.Thunk != 0) { nint t = TailCall.Thunk; TailCall.Thunk = 0; r = ((delegate*<").Append(ret).Append(">)t)(); }\n");
            sb.Append("        return r;\n");
        }
        sb.Append("    }\n\n");
    }

    private void CheckTailResults(FuncType t)
    {
        if (!t.Results.AsSpan().SequenceEqual(_type.Results)) throw new WasmFormatException("type mismatch");
    }

    /// <summary>Pops the arguments of <paramref name="t"/> into <c>TailCall</c>'s argument arrays.</summary>
    private string StoreTailArgs(FuncType t)
    {
        int n = t.Params.Length;
        if (n == 0) return "";
        var vals = new string[n];
        for (int i = n - 1; i >= 0; i--) vals[i] = AsValue(Pop());
        var sb = new StringBuilder();
        bool ints = false, refs = false;
        for (int i = 0; i < n; i++)
        {
            string ix = i.ToString(CultureInfo.InvariantCulture);
            switch (t.Params[i])
            {
                case ValType.I32: sb.Append("ta[").Append(ix).Append("] = (long)(").Append(vals[i]).Append("); "); ints = true; break;
                case ValType.I64: sb.Append("ta[").Append(ix).Append("] = ").Append(vals[i]).Append("; "); ints = true; break;
                case ValType.F32: sb.Append("ta[").Append(ix).Append("] = BitConverter.SingleToInt32Bits(").Append(vals[i]).Append("); "); ints = true; break;
                case ValType.F64: sb.Append("ta[").Append(ix).Append("] = BitConverter.DoubleToInt64Bits(").Append(vals[i]).Append("); "); ints = true; break;
                default: sb.Append("to[").Append(ix).Append("] = ").Append(vals[i]).Append("; "); refs = true; break;
            }
        }
        string nn = n.ToString(CultureInfo.InvariantCulture);
        return (ints ? "var ta = TailCall.Ints(" + nn + "); " : "") + (refs ? "var to = TailCall.Refs(" + nn + "); " : "") + sb;
    }

    private void TailReturn()
    {
        foreach (var t in _type.Results) PushPure(ModuleEmitter.Zero(t), t, []);
        _sb.Append(BranchCode(_ctrls[0]));
        EnterUnreachable();
    }

    private void ReturnCall(int f)
    {
        if (_mod.TableCallSlots.TryGetValue(f, out int slot))
        {
            PushI32(slot);
            ReturnCallIndirect(_m.FuncTypeIndexOf(f), 0);
            return;
        }
        if (f >= _m.TotalFuncCount) throw new WasmFormatException("unknown function");
        Uses.Add(f);
        var t = _m.FuncTypeOf(f);
        CheckTailResults(t);
        if (f < _m.ImportedFuncCount)
        {
            // Imports run as ordinary calls.
            Call(f);
            _sb.Append(BranchCode(_ctrls[0]));
            EnterUnreachable();
            return;
        }
        _tailCalls = true;
        string fp = ModuleEmitter.FunctionPointerType(t, _mod.ClassName);
        string store = StoreTailArgs(t);
        Line("{ " + store + "TailCall.Fn = (nint)(" + fp + ")&" + TailEntryMarker + f.ToString(CultureInfo.InvariantCulture) + "\u0001; TailCall.Instance = m; TailCall.Thunk = (nint)(delegate*<" + ModuleEmitter.ReturnType(t.Results) + ">)&" + _mod.TailThunk(t) + "; }");
        TailReturn();
    }

    /// <summary>What a call of an entry or reference <paramref name="target"/> does first for the stack checks (another instance may hold a limit even if this module's is the thread's).</summary>
    private string Into(string target) =>
        _mod.Options.StackChecks && _mod.ForeignReferences ? $"StackGuard.Into({target}.Instance, m); " : "";

    private void ReturnCallIndirect(int typeIndex, int table)
    {
        CallsOut = true;
        if (typeIndex >= _m.Types.Count) throw new WasmFormatException("unknown type");
        var t = _m.Types[typeIndex];
        CheckTailResults(t);
        _tailCalls = true;
        var idx = Pop();
        string store = StoreTailArgs(t);
        Line($"{{ ref TableEntry ce = ref m.Tab{table}.Callee({TabIdx(table)}{AsValue(idx)}, {_mod.TypeIdFieldOf(typeIndex)}); " + Into("ce") + store
            + "TailCall.Fn = ce.TailFn; TailCall.Instance = ce.Instance; TailCall.Thunk = (nint)(delegate*<" + ModuleEmitter.ReturnType(t.Results) + ">)&" + _mod.TailThunk(t) + "; }");
        TailReturn();
    }

    private string Args(int n)
    {
        if (n == 0) return "";
        var parts = new string[n];
        for (int i = n - 1; i >= 0; i--) parts[i] = AsValue(Pop());
        return ", " + string.Join(", ", parts);
    }

    private void Call(int f)
    {
        if (f >= _m.TotalFuncCount) throw new WasmFormatException("unknown function");
        Uses.Add(f);
        if (f < _m.ImportedFuncCount) CallsOut = true;
        if (_mod.TableCallSlots.TryGetValue(f, out int slot))
        {
            // Through its entry of table 0.
            PushI32(slot);
            CallIndirect(_m.FuncTypeIndexOf(f), 0);
            return;
        }
        var t = _m.FuncTypeOf(f);
        string call = _mod.FuncRef(f) + "(m" + Args(t.Params.Length) + ")";
        EmitCallResult(call, t.Results);
    }

    private void EmitCallResult(string call, ValType[] results)
    {
        if (results.Length == 0)
        {
            Line(call + ";");
        }
        else if (results.Length == 1)
        {
            PushEffect(call, results[0]);
        }
        else
        {
            int depth = _stack.Count;
            var slots = new string[results.Length];
            for (int i = 0; i < results.Length; i++)
            {
                slots[i] = UseTemp(depth + i, results[i]);
                BeforeWrite(slots[i], depth);
            }
            Line("(" + string.Join(", ", slots) + ") = " + call + ";");
            for (int i = 0; i < results.Length; i++) _stack.Add(new Val(slots[i], results[i], [slots[i]]));
        }
    }

    /// <summary>br_on_null (the reference dropped on the branch) and br_on_non_null (the reference the branch's last value).</summary>
    private void BranchOnNull(uint depth, bool onNull) =>
        BranchOnRef(depth, s => onNull ? s + " is null" : s + " is not null", keepOnBranch: !onNull, keepOnFall: onNull);

    /// <summary>
    /// A branch on a test of the reference on top: <paramref name="test"/> makes the condition
    /// from the reference's temp; the reference stays the branch's last value and the value after
    /// it as asked.
    /// </summary>
    private void BranchOnRef(uint depth, Func<string, string> test, bool keepOnBranch, bool keepOnFall)
    {
        bool onNull = !keepOnBranch;
        var a = Pop();
        // Read twice (the test, then the value kept or passed on): into its temp first.
        int at = _stack.Count;
        string slot = UseTemp(at, a.Type);
        if (a.Expr != slot)
        {
            BeforeWrite(slot, at);
            Line(slot + " = " + a.Expr + ";");
        }
        var v = new Val(slot, a.Type, [slot]);
        var t = Target(depth);
        if (!onNull) _stack.Add(v);
        string code = BranchCode(t);
        if (!onNull) _stack.RemoveAt(_stack.Count - 1);
        string cond = test(slot);
        int lines = 0;
        foreach (char ch in code) if (ch == '\n') lines++;
        if (lines == 1)
            Line("if (" + cond + ") " + code.TrimStart().TrimEnd('\n'));
        else
        {
            Line("if (" + cond + ")");
            Line("{");
            foreach (var l in code.Split('\n', StringSplitOptions.RemoveEmptyEntries)) Line("    " + l.TrimStart());
            Line("}");
        }
        if (keepOnFall) _stack.Add(v);
    }

    // ------------------------------------------------------------------ GC

    private TypeDef GcType(int t, CompKind kind)
    {
        if ((uint)t >= (uint)_m.TypeDefs.Count) throw new WasmFormatException("unknown type");
        var d = _m.TypeDefs[t];
        if (d.Kind != kind) throw new WasmFormatException($"type {t} is not a {kind.ToString().ToLowerInvariant()} type");
        return d;
    }

    /// <summary>The C# expression of ref.test's heap type: its kind (Gc.Any...) and canonical type id.</summary>
    private (string Kind, string TypeId) HeapKind(long h)
    {
        if (h >= 0)
        {
            int t = (int)h;
            if (t >= _m.TypeDefs.Count) throw new WasmFormatException("unknown type");
            string kind = _m.TypeDefs[t].Kind switch { CompKind.Struct => "Gc.DefinedStruct", CompKind.Array => "Gc.DefinedArray", _ => "Gc.DefinedFunc" };
            return (kind, _mod.TypeIdFieldOf(t));
        }
        string k = (h & 0x7F) switch
        {
            0x6E => "Gc.Any", 0x6D => "Gc.EqKind", 0x6C => "Gc.I31Kind", 0x6B => "Gc.Struct", 0x6A => "Gc.Array",
            0x71 or 0x73 or 0x72 or 0x74 => "Gc.None",
            0x70 => "Gc.Func", 0x6F => "Gc.Extern", 0x69 => "Gc.Exn",
            var b => throw new WasmFormatException($"malformed heap type 0x{b:x2}"),
        };
        return (k, "0");
    }

    internal static string StorageCs(PType p) => p.Code switch
    {
        0x78 => "byte", 0x77 => "short", 0x7F => "int", 0x7E => "long", 0x7D => "float", 0x7C => "double", 0x7B => "Vector128<byte>",
        _ => "object?",
    };

    /// <summary>A value as an array element of storage <paramref name="p"/>.</summary>
    internal static string ToStorage(PType p, string v) => p.Code switch
    {
        0x78 => $"unchecked((byte)({v}))", 0x77 => $"unchecked((short)({v}))", _ => v,
    };

    /// <summary>An element of storage <paramref name="p"/> as a value (packed: sign- or zero-extended).</summary>
    private static string FromStorage(PType p, string x, bool signed) => p.Code switch
    {
        0x78 => signed ? $"(int)(sbyte){x}" : $"(int){x}",
        0x77 => signed ? $"(int){x}" : $"(int)(ushort){x}",
        _ => x,
    };

    /// <summary>Where each field of a struct type lives: 'n' (N, numbers as bits), 'r' (R) or 'v' (V), and its slot.</summary>
    internal static (char Kind, int Slot)[] Layout(TypeDef d, out int nn, out int nr, out int nv)
    {
        var l = new (char, int)[d.Fields.Length];
        nn = nr = nv = 0;
        for (int i = 0; i < l.Length; i++)
        {
            var p = d.Fields[i].Storage;
            l[i] = p.IsRef ? ('r', nr++) : p.Code == 0x7B ? ('v', nv++) : ('n', nn++);
        }
        return l;
    }

    internal static string ToBits(PType p, string v) => p.Code switch
    {
        0x7E => v,
        0x7D => $"(long)BitConverter.SingleToInt32Bits({v})",
        0x7C => $"BitConverter.DoubleToInt64Bits({v})",
        _ => $"(long)({v})",
    };

    private static string FromBits(PType p, string x, bool signed) => p.Code switch
    {
        0x7E => x,
        0x7D => $"BitConverter.Int32BitsToSingle((int){x})",
        0x7C => $"BitConverter.Int64BitsToDouble({x})",
        0x78 => signed ? $"(int)(sbyte){x}" : $"(int)(byte){x}",
        0x77 => signed ? $"(int)(short){x}" : $"(int)(ushort){x}",
        _ => $"(int){x}",
    };

    private string NewStruct(TypeDef d, int t, string[]? vals) => NewStructCs(_mod, d, t, vals);

    internal static string NewStructCs(ModuleEmitter mod, TypeDef d, int t, string[]? vals)
    {
        var lay = Layout(d, out int nn, out int nr, out int nv);
        string Arr(char kind, string cs, int count)
        {
            if (count == 0) return "null";
            if (vals == null) return $"new {cs}[{count}]";
            var items = new List<string>();
            for (int i = 0; i < lay.Length; i++)
                if (lay[i].Kind == kind) items.Add(kind == 'n' ? ToBits(d.Fields[i].Storage, vals[i]) : vals[i]);
            return $"new {cs}[] {{ {string.Join(", ", items)} }}";
        }
        return $"new GcStruct({mod.TypeIdFieldOf(t)}, {Arr('n', "long", nn)}, {Arr('r', "object?", nr)}, {Arr('v', "Vector128<byte>", nv)})";
    }

    private void GcInstr(ref WasmReader r)
    {
        uint sub = r.ReadU32();
        switch (sub)
        {
            case 0: // struct.new
            case 1: // struct.new_default
                {
                    int t = (int)r.ReadU32();
                    var d = GcType(t, CompKind.Struct);
                    string[]? vals = null;
                    if (sub == 0)
                    {
                        vals = new string[d.Fields.Length];
                        for (int i = vals.Length - 1; i >= 0; i--) vals[i] = AsValue(Pop());
                    }
                    PushEffect(NewStruct(d, t, vals), ValType.AnyRef);
                    break;
                }
            case 2: case 3: case 4: // struct.get, get_s, get_u
                {
                    int t = (int)r.ReadU32();
                    int f = (int)r.ReadU32();
                    var d = GcType(t, CompKind.Struct);
                    if ((uint)f >= (uint)d.Fields.Length) throw new WasmFormatException("unknown field");
                    var lay = Layout(d, out _, out _, out _);
                    var o = Pop();
                    var p = d.Fields[f].Storage;
                    string at = $"Gc.S({o.Expr}).{char.ToUpperInvariant(lay[f].Kind)}![{lay[f].Slot}]";
                    PushEffect(lay[f].Kind == 'n' ? FromBits(p, at, sub != 4) : at, _m.ValTypeOf(p));
                    break;
                }
            case 5: // struct.set
                {
                    int t = (int)r.ReadU32();
                    int f = (int)r.ReadU32();
                    var d = GcType(t, CompKind.Struct);
                    if ((uint)f >= (uint)d.Fields.Length) throw new WasmFormatException("unknown field");
                    var lay = Layout(d, out _, out _, out _);
                    var v = Pop(); var o = Pop();
                    var p = d.Fields[f].Storage;
                    string val = lay[f].Kind == 'n' ? ToBits(p, AsValue(v)) : AsValue(v);
                    Line($"Gc.S({o.Expr}).{char.ToUpperInvariant(lay[f].Kind)}![{lay[f].Slot}] = {val};");
                    break;
                }
            case 6: // array.new
                {
                    int t = (int)r.ReadU32();
                    var p = GcType(t, CompKind.Array).Fields[0].Storage;
                    var n = Pop(); var v = Pop();
                    PushEffect($"Gc.New<{StorageCs(p)}>({_mod.TypeIdFieldOf(t)}, {ToStorage(p, AsValue(v))}, {AsValue(n)})", ValType.AnyRef);
                    break;
                }
            case 7: // array.new_default
                {
                    int t = (int)r.ReadU32();
                    var p = GcType(t, CompKind.Array).Fields[0].Storage;
                    var n = Pop();
                    PushEffect($"Gc.NewDefault<{StorageCs(p)}>({_mod.TypeIdFieldOf(t)}, {AsValue(n)})", ValType.AnyRef);
                    break;
                }
            case 8: // array.new_fixed
                {
                    int t = (int)r.ReadU32();
                    int k = (int)r.ReadU32();
                    var p = GcType(t, CompKind.Array).Fields[0].Storage;
                    var vals = new string[k];
                    for (int i = k - 1; i >= 0; i--) vals[i] = ToStorage(p, AsValue(Pop()));
                    string cs = StorageCs(p);
                    PushEffect($"new GcArray<{cs}>({_mod.TypeIdFieldOf(t)}, new {cs}[] {{ {string.Join(", ", vals)} }})", ValType.AnyRef);
                    break;
                }
            case 9: // array.new_data
                {
                    int t = (int)r.ReadU32();
                    int seg = (int)r.ReadU32();
                    var p = GcType(t, CompKind.Array).Fields[0].Storage;
                    var n = Pop(); var s = Pop();
                    PushEffect($"Gc.NewData<{StorageCs(p)}>({_mod.TypeIdFieldOf(t)}, m.D{seg}, {AsValue(s)}, {AsValue(n)}, {StorageSize(p)})", ValType.AnyRef);
                    break;
                }
            case 10: // array.new_elem
                {
                    int t = (int)r.ReadU32();
                    int seg = (int)r.ReadU32();
                    GcType(t, CompKind.Array);
                    var n = Pop(); var s = Pop();
                    PushEffect($"Gc.NewElem({_mod.TypeIdFieldOf(t)}, m.E{seg}, {AsValue(s)}, {AsValue(n)})", ValType.AnyRef);
                    break;
                }
            case 11: case 12: case 13: // array.get, get_s, get_u
                {
                    int t = (int)r.ReadU32();
                    var p = GcType(t, CompKind.Array).Fields[0].Storage;
                    var i = Pop(); var o = Pop();
                    PushEffect(FromStorage(p, $"Gc.Get<{StorageCs(p)}>({o.Expr}, {AsValue(i)})", sub != 13), _m.ValTypeOf(p));
                    break;
                }
            case 14: // array.set
                {
                    int t = (int)r.ReadU32();
                    var p = GcType(t, CompKind.Array).Fields[0].Storage;
                    var v = Pop(); var i = Pop(); var o = Pop();
                    Line($"Gc.Set<{StorageCs(p)}>({o.Expr}, {AsValue(i)}, {ToStorage(p, AsValue(v))});");
                    break;
                }
            case 15: // array.len
                {
                    var o = Pop();
                    PushEffect($"Gc.Len({o.Expr})", ValType.I32);
                    break;
                }
            case 16: // array.fill
                {
                    int t = (int)r.ReadU32();
                    var p = GcType(t, CompKind.Array).Fields[0].Storage;
                    var n = Pop(); var v = Pop(); var i = Pop(); var o = Pop();
                    Line($"Gc.Fill<{StorageCs(p)}>({o.Expr}, {AsValue(i)}, {ToStorage(p, AsValue(v))}, {AsValue(n)});");
                    break;
                }
            case 17: // array.copy
                {
                    int t1 = (int)r.ReadU32();
                    int t2 = (int)r.ReadU32();
                    var p = GcType(t1, CompKind.Array).Fields[0].Storage;
                    GcType(t2, CompKind.Array);
                    var n = Pop(); var si = Pop(); var src = Pop(); var di = Pop(); var dst = Pop();
                    Line($"Gc.Copy<{StorageCs(p)}>({dst.Expr}, {AsValue(di)}, {src.Expr}, {AsValue(si)}, {AsValue(n)});");
                    break;
                }
            case 18: // array.init_data
                {
                    int t = (int)r.ReadU32();
                    int seg = (int)r.ReadU32();
                    var p = GcType(t, CompKind.Array).Fields[0].Storage;
                    var n = Pop(); var s = Pop(); var d = Pop(); var o = Pop();
                    Line($"Gc.InitData<{StorageCs(p)}>({o.Expr}, {AsValue(d)}, m.D{seg}, {AsValue(s)}, {AsValue(n)}, {StorageSize(p)});");
                    break;
                }
            case 19: // array.init_elem
                {
                    int t = (int)r.ReadU32();
                    int seg = (int)r.ReadU32();
                    GcType(t, CompKind.Array);
                    var n = Pop(); var s = Pop(); var d = Pop(); var o = Pop();
                    Line($"Gc.InitElem({o.Expr}, {AsValue(d)}, m.E{seg}, {AsValue(s)}, {AsValue(n)});");
                    break;
                }
            case 20: case 21: // ref.test (ref ht), (ref null ht)
                {
                    var (kind, id) = HeapKind(r.ReadS33());
                    var o = Pop();
                    PushPure($"Gc.Test({o.Expr}, {kind}, {id}, {(sub == 21 ? "true" : "false")})", ValType.I32, o.Refs, isBool: true);
                    break;
                }
            case 22: case 23: // ref.cast (ref ht), (ref null ht)
                {
                    long h = r.ReadS33();
                    var (kind, id) = HeapKind(h);
                    var o = Pop();
                    PushEffect($"Gc.Cast({o.Expr}, {kind}, {id}, {(sub == 23 ? "true" : "false")})", o.Type);
                    break;
                }
            case 24: case 25: // br_on_cast, br_on_cast_fail
                {
                    byte flags = r.ReadByte();
                    uint label = r.ReadU32();
                    r.ReadS33();
                    var (kind, id) = HeapKind(r.ReadS33());
                    string nullable = (flags & 2) != 0 ? "true" : "false";
                    bool onFail = sub == 25;
                    BranchOnRef(label, s => (onFail ? "!" : "") + $"Gc.Test({s}, {kind}, {id}, {nullable})", keepOnBranch: true, keepOnFall: true);
                    break;
                }
            case 26: // any.convert_extern: the same object
                {
                    var o = Pop();
                    PushPure(o.Expr, ValType.AnyRef, o.Refs);
                    break;
                }
            case 27: // extern.convert_any
                {
                    var o = Pop();
                    PushPure(o.Expr, ValType.ExternRef, o.Refs);
                    break;
                }
            case 28: // ref.i31
                {
                    var v = Pop();
                    PushEffect($"Gc.RefI31({AsValue(v)})", ValType.AnyRef);
                    break;
                }
            case 29: { var o = Pop(); PushEffect($"Gc.I31GetS({o.Expr})", ValType.I32); break; }
            case 30: { var o = Pop(); PushEffect($"Gc.I31GetU({o.Expr})", ValType.I32); break; }
            default:
                throw new WasmFormatException($"function {_funcIndex}: illegal opcode 0xfb {sub}");
        }
    }

    private static int StorageSize(PType p) => p.Code switch
    {
        0x78 => 1, 0x77 => 2, 0x7F or 0x7D => 4, 0x7E or 0x7C => 8, 0x7B => 16,
        _ => throw new WasmFormatException("type mismatch: array.new_data needs a number or vector element type"),
    };

    /// <summary>call_ref: a call through a function reference of type <paramref name="typeIndex"/> (null traps; the type is the validator's).</summary>
    private void CallRef(int typeIndex)
    {
        CallsOut = true;
        if (typeIndex >= _m.Types.Count) throw new WasmFormatException("unknown type");
        var t = _m.Types[typeIndex];
        var fr = Pop();
        string args = Args(t.Params.Length);
        string fp = ModuleEmitter.FunctionPointerType(t, "object");
        string call = $"(({fp})cr.Fn)(cr.Instance{args})";
        string prefix = $"var cr = W.CallRef({fr.Expr}); {Into("cr")}";
        EmitBracedCall(prefix, call, t.Results);
    }

    private void ReturnCallRef(int typeIndex)
    {
        CallsOut = true;
        if (typeIndex >= _m.Types.Count) throw new WasmFormatException("unknown type");
        var t = _m.Types[typeIndex];
        CheckTailResults(t);
        _tailCalls = true;
        var fr = Pop();
        // The reference first: the arguments' stores below may reuse its temp.
        int at = _stack.Count;
        string slot = UseTemp(at, ValType.FuncRef);
        if (fr.Expr != slot)
        {
            BeforeWrite(slot, at);
            Line(slot + " = " + fr.Expr + ";");
        }
        string store = StoreTailArgs(t);
        Line($"{{ var cr = W.CallRef({slot}); " + Into("cr") + store
            + "TailCall.Fn = cr.TailFn; TailCall.Instance = cr.Instance; TailCall.Thunk = (nint)(delegate*<" + ModuleEmitter.ReturnType(t.Results) + ">)&" + _mod.TailThunk(t) + "; }");
        TailReturn();
    }

    /// <summary>A call written as <c>{ prefix call; }</c>, its results into the temps of the next depths.</summary>
    private void EmitBracedCall(string prefix, string call, ValType[] results)
    {
        if (results.Length == 0)
        {
            Line("{ " + prefix + call + "; }");
        }
        else if (results.Length == 1)
        {
            int depth = _stack.Count;
            string slot = UseTemp(depth, results[0]);
            BeforeWrite(slot, depth);
            Line("{ " + prefix + slot + " = " + call + "; }");
            _stack.Add(new Val(slot, results[0], [slot]));
        }
        else
        {
            int depth = _stack.Count;
            var slots = new string[results.Length];
            for (int i = 0; i < slots.Length; i++)
            {
                slots[i] = UseTemp(depth + i, results[i]);
                BeforeWrite(slots[i], depth);
            }
            Line("{ " + prefix + "(" + string.Join(", ", slots) + ") = " + call + "; }");
            for (int i = 0; i < slots.Length; i++) _stack.Add(new Val(slots[i], results[i], [slots[i]]));
        }
    }

    private void CallIndirect(int typeIndex, int table)
    {
        CallsOut = true;
        if (typeIndex >= _m.Types.Count) throw new WasmFormatException("unknown type");
        var t = _m.Types[typeIndex];
        var idx = Pop();
        string args = Args(t.Params.Length);
        string fp = ModuleEmitter.FunctionPointerType(t, "object");
        string typeId = _mod.TypeIdFieldOf(typeIndex);
        string call = $"(({fp})ce.Fn)(ce.Instance{args})";
        string prefix = $"ref TableEntry ce = ref m.Tab{table}.Callee({TabIdx(table)}{AsValue(idx)}, {typeId}); {Into("ce")}";
        if (t.Results.Length == 0)
        {
            Line("{ " + prefix + call + "; }");
        }
        else if (t.Results.Length == 1)
        {
            int depth = _stack.Count;
            string slot = UseTemp(depth, t.Results[0]);
            BeforeWrite(slot, depth);
            Line("{ " + prefix + slot + " = " + call + "; }");
            _stack.Add(new Val(slot, t.Results[0], [slot]));
        }
        else
        {
            int depth = _stack.Count;
            var slots = new string[t.Results.Length];
            for (int i = 0; i < slots.Length; i++)
            {
                slots[i] = UseTemp(depth + i, t.Results[i]);
                BeforeWrite(slots[i], depth);
            }
            Line("{ " + prefix + "(" + string.Join(", ", slots) + ") = " + call + "; }");
            for (int i = 0; i < slots.Length; i++) _stack.Add(new Val(slots[i], t.Results[i], [slots[i]]));
        }
    }

    private void Prefixed(ref WasmReader r)
    {
        uint sub = r.ReadU32();
        switch (sub)
        {
            case 0: Unary(ValType.I32, a => $"(int){a}"); break;
            case 1: Unary(ValType.I32, a => $"(int)(uint){a}"); break;
            case 2: Unary(ValType.I32, a => $"(int){a}"); break;
            case 3: Unary(ValType.I32, a => $"(int)(uint){a}"); break;
            case 4: Unary(ValType.I64, a => $"(long){a}"); break;
            case 5: Unary(ValType.I64, a => $"(long)(ulong){a}"); break;
            case 6: Unary(ValType.I64, a => $"(long){a}"); break;
            case 7: Unary(ValType.I64, a => $"(long)(ulong){a}"); break;
            case 8:
                {
                    int seg = (int)r.ReadU32();
                    int mem = (int)r.ReadU32();
                    _mod.NeedData(seg);
                    _memsUsed.Add(mem);
                    var n = Pop(); var s = Pop(); var d = Pop();
                    Line($"W.Init(m.Mem{mem}, {AddrCast(mem)}{AsValue(d)}, m.D{seg}, (uint){AsValue(s)}, (uint){AsValue(n)});");
                    break;
                }
            case 9: { int seg = (int)r.ReadU32(); _mod.NeedData(seg); Line($"m.D{seg} = default;"); break; }
            case 10:
                {
                    int dm = (int)r.ReadU32();
                    int sm = (int)r.ReadU32();
                    var n = Pop(); var s = Pop(); var d = Pop();
                    string len = _m.MemoryOf(dm).Is64 && _m.MemoryOf(sm).Is64 ? "(ulong)" : "(uint)";
                    Line($"W.Copy(m.Mem{dm}, {AddrCast(dm)}{AsValue(d)}, m.Mem{sm}, {AddrCast(sm)}{AsValue(s)}, {len}{AsValue(n)});");
                    break;
                }
            case 11:
                {
                    int mem = (int)r.ReadU32();
                    var n = Pop(); var v = Pop(); var d = Pop();
                    Line($"W.Fill(m.Mem{mem}, {AddrCast(mem)}{AsValue(d)}, {AsValue(v)}, {AddrCast(mem)}{AsValue(n)});");
                    break;
                }
            case 12:
                {
                    int seg = (int)r.ReadU32();
                    int table = (int)r.ReadU32();
                    var n = Pop(); var s = Pop(); var d = Pop();
                    Line($"m.Tab{table}.Init({TabLen(table)}({AsValue(d)}), m.E{seg} ?? [], (uint){AsValue(s)}, (uint){AsValue(n)});");
                    break;
                }
            case 13: { int seg = (int)r.ReadU32(); Line($"m.E{seg} = null;"); break; }
            case 14:
                {
                    int dt = (int)r.ReadU32();
                    int st = (int)r.ReadU32();
                    var n = Pop(); var s = Pop(); var d = Pop();
                    Line($"Table.Copy(m.Tab{dt}, {TabLen(dt)}({AsValue(d)}), m.Tab{st}, {TabLen(st)}({AsValue(s)}), {(Tab64(dt) && Tab64(st) ? "Table.Length64" : "(uint)")}({AsValue(n)}));");
                    break;
                }
            case 15:
                {
                    int t = (int)r.ReadU32();
                    var n = Pop(); var v = Pop();
                    if (Tab64(t)) PushEffect($"(long)m.Tab{t}.Grow(Table.Length64({AsValue(n)}), {AsValue(v)})", ValType.I64);
                    else PushEffect($"m.Tab{t}.Grow((uint){AsValue(n)}, {AsValue(v)})", ValType.I32);
                    break;
                }
            case 16: { int t = (int)r.ReadU32(); PushEffect(Tab64(t) ? $"(long)m.Tab{t}.Size" : $"(int)m.Tab{t}.Size", Tab64(t) ? ValType.I64 : ValType.I32); break; }
            case 17:
                {
                    int t = (int)r.ReadU32();
                    var n = Pop(); var v = Pop(); var d = Pop();
                    Line($"m.Tab{t}.Fill({TabLen(t)}({AsValue(d)}), {AsValue(v)}, {TabLen(t)}({AsValue(n)}));");
                    break;
                }
            default:
                throw new WasmFormatException($"illegal opcode 0xfc {sub}");
        }
    }

    /// <summary>Skips an instruction in unreachable code, tracking nesting.</summary>
    private void SkipUnreachable(byte op, ref WasmReader r)
    {
        switch (op)
        {
            case 0x02: case 0x03: case 0x04:
                {
                    var (ps, rs) = ReadBlockType(ref r);
                    _ctrls.Add(new Ctrl { Kind = op == 0x02 ? CtrlKind.Block : op == 0x03 ? CtrlKind.Loop : CtrlKind.If, Dead = true, Height = _stack.Count, Params = ps, Results = rs });
                    return;
                }
            case 0x05:
                {
                    var c = _ctrls[^1];
                    if (c.Dead) { c.ElseSeen = true; return; }
                    Else();
                    return;
                }
            case 0x06:
                {
                    var (ps, rs) = ReadBlockType(ref r);
                    _ctrls.Add(new Ctrl { Kind = CtrlKind.Try, Dead = true, Height = _stack.Count, Params = ps, Results = rs });
                    return;
                }
            case 0x1F:
                {
                    var (ps, rs) = ReadBlockType(ref r);
                    ReadCatches(ref r);
                    _ctrls.Add(new Ctrl { Kind = CtrlKind.TryTable, Dead = true, Height = _stack.Count, Params = ps, Results = rs });
                    return;
                }
            case 0x07 or 0x19:
                {
                    int tag = op == 0x07 ? (int)r.ReadU32() : -1;
                    var c = _ctrls[^1];
                    if (c.Kind != CtrlKind.Try) throw new WasmFormatException("catch without try");
                    if (c.Dead) { c.InCatch = true; return; }
                    Catch(tag);
                    return;
                }
            case 0x18:
                {
                    uint l = r.ReadU32();
                    var c = _ctrls[^1];
                    if (c.Kind != CtrlKind.Try || c.InCatch) throw new WasmFormatException("delegate without try");
                    if (c.Dead) { _ctrls.RemoveAt(_ctrls.Count - 1); return; }
                    Delegate(l);
                    return;
                }
            case 0x0B:
                End();
                return;
        }
        SkipImmediates(op, ref r);
    }

    internal static void SkipImmediates(byte op, ref WasmReader r)
    {
        switch (op)
        {
            case 0x07: case 0x08: case 0x09: case 0x18:
            case 0x0C: case 0x0D: case 0x10: case 0x12: case 0x20: case 0x21: case 0x22: case 0x23: case 0x24: case 0x25: case 0x26:
            case 0xD2: case 0x3F: case 0x40: case 0x14: case 0x15: case 0xD5: case 0xD6:
                r.ReadU32(); break;
            case 0x0E:
                {
                    uint n = r.ReadU32();
                    for (uint i = 0; i <= n; i++) r.ReadU32();
                    break;
                }
            case 0x11: case 0x13: r.ReadU32(); r.ReadU32(); break;
            case 0x1C: { uint n = r.ReadU32(); for (uint i = 0; i < n; i++) r.ReadValType(); break; }
            case >= 0x28 and <= 0x3E:
                {
                    uint align = r.ReadU32();
                    if ((align & 0x40) != 0) r.ReadU32();
                    r.ReadU64(); // a memory64 offset; MemArg checked its width already
                    break;
                }
            case 0x41: r.ReadS32(); break;
            case 0x42: r.ReadS64(); break;
            case 0x43: r.ReadBytes(4); break;
            case 0x44: r.ReadBytes(8); break;
            case 0xD0: r.ReadHeapType(); break;
            case 0xFC:
                {
                    uint sub = r.ReadU32();
                    switch (sub)
                    {
                        case 8: case 10: case 12: case 14: r.ReadU32(); r.ReadU32(); break;
                        case 9: case 11: case 13: case 15: case 16: case 17: r.ReadU32(); break;
                    }
                    break;
                }
            case 0xFD:
                SkipSimdImmediates(ref r);
                break;
            case 0xFB:
                {
                    uint sub = r.ReadU32();
                    switch (sub)
                    {
                        case 0: case 1: case 6: case 7: case 11: case 12: case 13: case 14: case 16: r.ReadU32(); break;
                        case 2: case 3: case 4: case 5: case 8: case 9: case 10: case 17: case 18: case 19: r.ReadU32(); r.ReadU32(); break;
                        case 20: case 21: case 22: case 23: r.ReadS33(); break;
                        case 24: case 25: r.ReadByte(); r.ReadU32(); r.ReadS33(); r.ReadS33(); break;
                    }
                    break;
                }
            case 0xFE:
                SkipAtomicImmediates(ref r);
                break;
        }
    }
}

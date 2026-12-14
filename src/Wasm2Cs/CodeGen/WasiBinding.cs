using System.Text;
using Wasm2Cs.Wasm;

namespace Wasm2Cs.CodeGen;

/// <summary>
/// The class <c>WasiImports</c> that <see cref="TranslateOptions.Wasi"/> adds: it implements the
/// module's <c>wasi_snapshot_preview1</c> interface by calling <c>Wasm2Cs.Wasi.WasiPreview1</c>
/// with the module's memory 0.
/// </summary>
internal static class WasiBinding
{
    public const string ModuleName = "wasi_snapshot_preview1";
    public const string ClassName = "WasiImports";

    private const ValType I = ValType.I32, L = ValType.I64;

    /// <summary>The functions of preview1 and their wasm types (each returns an errno, but proc_exit).</summary>
    public static readonly IReadOnlyDictionary<string, FuncType> Functions = new Dictionary<string, FuncType>(StringComparer.Ordinal)
    {
        ["args_get"] = T(I, I),
        ["args_sizes_get"] = T(I, I),
        ["environ_get"] = T(I, I),
        ["environ_sizes_get"] = T(I, I),
        ["clock_res_get"] = T(I, I),
        ["clock_time_get"] = T(I, L, I),
        ["fd_advise"] = T(I, L, L, I),
        ["fd_allocate"] = T(I, L, L),
        ["fd_close"] = T(I),
        ["fd_datasync"] = T(I),
        ["fd_fdstat_get"] = T(I, I),
        ["fd_fdstat_set_flags"] = T(I, I),
        ["fd_fdstat_set_rights"] = T(I, L, L),
        ["fd_filestat_get"] = T(I, I),
        ["fd_filestat_set_size"] = T(I, L),
        ["fd_filestat_set_times"] = T(I, L, L, I),
        ["fd_pread"] = T(I, I, I, L, I),
        ["fd_prestat_get"] = T(I, I),
        ["fd_prestat_dir_name"] = T(I, I, I),
        ["fd_pwrite"] = T(I, I, I, L, I),
        ["fd_read"] = T(I, I, I, I),
        ["fd_readdir"] = T(I, I, I, L, I),
        ["fd_renumber"] = T(I, I),
        ["fd_seek"] = T(I, L, I, I),
        ["fd_sync"] = T(I),
        ["fd_tell"] = T(I, I),
        ["fd_write"] = T(I, I, I, I),
        ["path_create_directory"] = T(I, I, I),
        ["path_filestat_get"] = T(I, I, I, I, I),
        ["path_filestat_set_times"] = T(I, I, I, I, L, L, I),
        ["path_link"] = T(I, I, I, I, I, I, I),
        ["path_open"] = T(I, I, I, I, I, L, L, I, I),
        ["path_readlink"] = T(I, I, I, I, I, I),
        ["path_remove_directory"] = T(I, I, I),
        ["path_rename"] = T(I, I, I, I, I, I),
        ["path_symlink"] = T(I, I, I, I, I),
        ["path_unlink_file"] = T(I, I, I),
        ["poll_oneoff"] = T(I, I, I, I),
        ["proc_exit"] = new FuncType([I], []),
        ["proc_raise"] = T(I),
        ["sched_yield"] = T(),
        ["random_get"] = T(I, I),
        ["sock_accept"] = T(I, I, I),
        ["sock_recv"] = T(I, I, I, I, I, I),
        ["sock_send"] = T(I, I, I, I, I),
        ["sock_shutdown"] = T(I, I),
    };

    private static FuncType T(params ValType[] ps) => new(ps, [I]);

    /// <summary>The type a memory64 guest imports a function with: every parameter i64.</summary>
    private static FuncType Widened(FuncType t) => new([.. t.Params.Select(_ => L)], t.Results);

    public const string ThreadsModule = "wasi";
    public const string ThreadsClassName = "WasiThreadsImports";

    /// <summary>
    /// The source of <c>{Class}.Wasi.cs</c>: <c>WasiImports</c> for the module's
    /// <c>wasi_snapshot_preview1</c> imports, and <c>WasiThreadsImports</c> for wasi-threads'
    /// <c>wasi.thread-spawn</c>. Null when the module imports neither.
    /// </summary>
    public static string? Emit(string header, string className, Module module, Func<int, string> funcName, IEnumerable<ImportedFunction> imports)
    {
        var all = imports.ToList();
        var funcs = all.Where(f => f.Module == ModuleName).ToList();
        var spawn = all.Where(f => f.Module == ThreadsModule).ToList();
        if (funcs.Count == 0 && spawn.Count == 0) return null;
        bool threads = spawn.Count > 0;
        string mem = module.TotalMemoryCount > 0 ? "m.Mem0" : "null!";
        var sb = new StringBuilder(header);
        if (funcs.Count > 0)
        {
            sb.Append("    /// <summary>\n");
            sb.Append("    /// The module's <c>wasi_snapshot_preview1</c> imports, implemented by a <see cref=\"global::Wasm2Cs.Wasi.WasiPreview1\"/>\n");
            sb.Append("    /// on the module's memory. Pass it as <see cref=\"Imports.").Append(funcs[0].Property).Append("\"/>.\n");
            sb.Append("    /// </summary>\n");
            sb.Append("    public sealed class ").Append(ClassName).Append(" : ").Append(funcs[0].Interface).Append("\n    {\n");
            sb.Append("        private readonly global::Wasm2Cs.Wasi.WasiPreview1 _wasi;\n\n");
            sb.Append("        public ").Append(ClassName).Append("(global::Wasm2Cs.Wasi.WasiPreview1 wasi)\n        {\n");
            sb.Append("            ArgumentNullException.ThrowIfNull(wasi);\n            _wasi = wasi;\n        }\n\n");
            sb.Append("        /// <summary>The implementation the imports call.</summary>\n");
            sb.Append("        public global::Wasm2Cs.Wasi.WasiPreview1 Wasi => _wasi;\n\n");
            foreach (var f in funcs)
            {
                var t = f.Type;
                sb.Append("        public ").Append(ModuleEmitter.ReturnType(t.Results)).Append(' ').Append(f.Method).Append('(').Append(className).Append(" m");
                for (int i = 0; i < t.Params.Length; i++) sb.Append(", ").Append(ModuleEmitter.CsType(t.Params[i])).Append(" p").Append(i);
                sb.Append(')');
                // A memory64 guest imports each function with every argument widened to i64.
                bool wide = Functions.TryGetValue(f.Name, out var want) && !want.Equals(t) && Widened(want).Equals(t);
                if (want != null && (want.Equals(t) || wide))
                {
                    var call = new StringBuilder("_wasi.").Append(f.Name).Append(wide ? "64" : "").Append('(').Append(mem);
                    for (int i = 0; i < t.Params.Length; i++) call.Append(", p").Append(i);
                    call.Append(')');
                    // With threads, a call ends a thread once another has ended the guest.
                    if (threads) sb.Append("\n        {\n            _wasi.ThrowIfEnded();\n            ").Append(t.Results.Length == 0 ? "" : "return ").Append(call).Append(";\n        }\n");
                    else sb.Append(" => ").Append(call).Append(";\n");
                }
                else
                {
                    string why = want == null ? "is not a function of preview1" : "has another type than preview1 gives it";
                    sb.Append(" => throw new WasmTrap(\"wasi_snapshot_preview1.").Append(Escape(f.Name)).Append(' ').Append(why).Append("\");\n");
                }
            }
            sb.Append("    }\n\n");
        }
        if (threads)
        {
            var start = module.Exports.FirstOrDefault(x => x.Kind == ExternalKind.Func && x.Name == "wasi_thread_start");
            // A memory64 guest passes the start argument, a pointer, as i64.
            bool start64 = start != null && module.FuncTypeOf(start.Index).Equals(new FuncType([I, L], []));
            bool startOk = start != null && (start64 || module.FuncTypeOf(start.Index).Equals(new FuncType([I, I], [])));
            sb.Append("    /// <summary>\n");
            sb.Append("    /// The module's wasi-threads import <c>thread-spawn</c>: each thread is a new instance of the module, made\n");
            sb.Append("    /// with the imports and the shared memory of the one that spawns it, that runs\n");
            sb.Append("    /// <c>wasi_thread_start</c> on a thread of its own. Pass it as <see cref=\"Imports.").Append(spawn[0].Property).Append("\"/>.\n");
            sb.Append("    /// </summary>\n");
            sb.Append("    public sealed class ").Append(ThreadsClassName).Append(" : ").Append(spawn[0].Interface).Append("\n    {\n");
            sb.Append("        private readonly global::Wasm2Cs.Wasi.WasiThreads _threads;\n\n");
            sb.Append("        public ").Append(ThreadsClassName).Append("(global::Wasm2Cs.Wasi.WasiThreads threads)\n        {\n");
            sb.Append("            ArgumentNullException.ThrowIfNull(threads);\n            _threads = threads;\n        }\n\n");
            foreach (var f in spawn)
            {
                var t = f.Type;
                sb.Append("        public ").Append(ModuleEmitter.ReturnType(t.Results)).Append(' ').Append(f.Method).Append('(').Append(className).Append(" m");
                for (int i = 0; i < t.Params.Length; i++) sb.Append(", ").Append(ModuleEmitter.CsType(t.Params[i])).Append(" p").Append(i);
                sb.Append(") => ");
                if (f.Name == "thread-spawn" && t.Equals(new FuncType([start64 ? L : I], [I])) && startOk)
                {
                    sb.Append("_threads.Spawn(() => new ").Append(className).Append("(m.imports_, m), (inst, tid) => ")
                      .Append(funcName(start!.Index)).Append("(inst, tid, p0));\n");
                }
                else
                {
                    string why = f.Name != "thread-spawn" ? "is not a function of wasi-threads"
                        : !startOk ? "needs the export wasi_thread_start (i32, i32)" : "has another type than wasi-threads gives it";
                    sb.Append("throw new WasmTrap(\"wasi.").Append(Escape(f.Name)).Append(' ').Append(why).Append("\");\n");
                }
            }
            sb.Append("    }\n");
        }
        sb.Append("}\n");
        return sb.ToString();
    }

    private static string Escape(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in s)
        {
            if (c is '"' or '\\') sb.Append('\\').Append(c);
            else if (c < 0x20 || c > 0x7E) sb.Append($"\\u{(int)c:x4}");
            else sb.Append(c);
        }
        return sb.ToString();
    }
}

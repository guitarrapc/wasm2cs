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

    public const string PosixModule = "wasip1_posix_extension";
    public const string PosixClassName = "WasiPosixImports";

    /// <summary>
    /// A function of wasm2go's POSIX extension: its parameters as P (a pointer: i32, or i64 for a
    /// memory64 guest), I (i32) and L (i64), and whether it returns an i32.
    /// </summary>
    private readonly record struct PosixSig(string Kinds, bool Returns)
    {
        public FuncType Type(bool wide) =>
            new([.. Kinds.Select(k => k == 'L' || (k == 'P' && wide) ? L : I)], Returns ? [I] : []);
    }

    /// <summary>The functions of the POSIX extension (module <c>wasip1_posix_extension</c>).</summary>
    private static readonly Dictionary<string, PosixSig> PosixFunctions = new(StringComparer.Ordinal)
    {
        ["clock_zone"] = new("PIILIP", true),
        ["fd_chmod"] = new("II", true),
        ["fd_chown"] = new("III", true),
        ["fd_cloexec"] = new("IIIP", true),
        ["fd_closefrom"] = new("I", true),
        ["fd_dup"] = new("IP", true),
        ["fd_dup2"] = new("II", true),
        ["fd_dupfd"] = new("IIP", true),
        ["fd_filestat_ext"] = new("IP", true),
        ["fd_flock"] = new("III", true),
        ["fd_ioctl"] = new("IIP", true),
        ["fd_lock"] = new("IIP", true),
        ["fd_path"] = new("IPIP", true),
        ["host_number_at"] = new("IIPIPP", true),
        ["host_numbering"] = new("", true),
        ["path_access"] = new("PIII", true),
        ["path_chmod"] = new("PII", true),
        ["path_chown"] = new("PIIII", true),
        ["path_create_directory_mode"] = new("PII", true),
        ["path_filestat_ext"] = new("PIIP", true),
        ["path_mkfifo"] = new("PII", true),
        ["path_open_mode"] = new("IPIILIIP", true),
        ["pipe"] = new("P", true),
        ["proc_exec"] = new("PPPP", true),
        ["proc_getpgid"] = new("IP", true),
        ["proc_group_at"] = new("IPIP", true),
        ["proc_group_by_id"] = new("IPIP", true),
        ["proc_group_by_name"] = new("PIPIP", true),
        ["proc_groups"] = new("PIP", true),
        ["proc_ids"] = new("P", true),
        ["proc_itimer"] = new("ILLP", true),
        ["proc_kill"] = new("II", true),
        ["proc_priority"] = new("IIIIP", true),
        ["proc_setgroups"] = new("PI", true),
        ["proc_setids"] = new("IIII", true),
        ["proc_setpgid"] = new("II", true),
        ["proc_setsid"] = new("P", true),
        ["proc_signal_dispositions"] = new("LLL", true),
        ["proc_signal_ignored"] = new("I", true),
        ["proc_signal_register"] = new("P", true),
        ["proc_signal_take"] = new("P", true),
        ["proc_spawn"] = new("PPPIIIPP", true),
        ["proc_syslog"] = new("IIIPIPI", true),
        ["proc_syslog_close"] = new("", true),
        ["proc_syslog_open"] = new("PIII", true),
        ["proc_terminate"] = new("I", false),
        ["proc_times"] = new("P", true),
        ["proc_umask"] = new("I", true),
        ["proc_uname"] = new("PIP", true),
        ["proc_user_at"] = new("IPIP", true),
        ["proc_user_by_id"] = new("IPIP", true),
        ["proc_user_by_name"] = new("PIPIP", true),
        ["proc_wait"] = new("IIP", true),
        ["proc_wait_any"] = new("IPP", true),
        ["proc_wait_group"] = new("IIPP", true),
        ["sock_bind_addr"] = new("IPPI", true),
        ["sock_connect"] = new("III", true),
        ["sock_connect_addr"] = new("IPPI", true),
        ["sock_getaddrinfo"] = new("PIP", true),
        ["sock_listen"] = new("II", true),
        ["sock_name"] = new("IIP", true),
        ["sock_open"] = new("II", true),
        ["sock_host_by_name"] = new("PIPIP", true),
        ["sock_recvfrom_addr"] = new("IPIIPP", true),
        ["sock_resolve"] = new("PIIPIP", true),
        ["sock_reverse_addr"] = new("PPIP", true),
        ["sock_sendto_addr"] = new("IPIIPPIP", true),
        ["sock_service"] = new("PIIIPIPIP", true),
        ["sock_getopt"] = new("IIP", true),
        ["sock_setopt"] = new("III", true),
        ["sock_socket"] = new("II", true),
        ["sock_socketpair"] = new("IIP", true),
        ["sock_timeout"] = new("IIILP", true),
        ["proc_chdir"] = new("PI", true),
        ["proc_setenv"] = new("PIPII", true),
        ["ipc_ctl"] = new("IIIILPP", true),
        ["ipc_get"] = new("IILIP", true),
        ["ipc_msgrcv"] = new("IPLLIP", true),
        ["ipc_msgsnd"] = new("IPLI", true),
        ["ipc_semop"] = new("IPL", true),
        ["ipc_shmat"] = new("IPLI", true),
        ["ipc_shmdt"] = new("P", true),
        ["sys_syscall"] = new("LPIIP", true),
        ["proc_fork"] = new("P", true),
    };

    /// <summary>The functions of the POSIX extension a guest may import from <c>wasi_snapshot_preview1</c> as well.</summary>
    private static readonly HashSet<string> PosixInPreview1 = new(StringComparer.Ordinal)
    {
        "fd_dup", "fd_dup2", "path_chmod", "pipe", "proc_spawn", "proc_wait", "sock_connect", "sock_getaddrinfo", "sock_socket",
    };

    /// <summary>
    /// The method of <c>WasiPreview1</c> an import calls: its name, with "64" for a memory64
    /// guest's form, or null when the function is none of the module's or has another type.
    /// </summary>
    private static string? Target(string module, string name, FuncType t)
    {
        if (module == ModuleName && Functions.TryGetValue(name, out var want))
        {
            if (want.Equals(t)) return name;
            // A memory64 guest imports each preview1 function with every argument widened to i64.
            return Widened(want).Equals(t) ? name + "64" : null;
        }
        if ((module == PosixModule || PosixInPreview1.Contains(name)) && PosixFunctions.TryGetValue(name, out var sig))
        {
            if (sig.Type(false).Equals(t)) return name;
            // Only the pointers are widened for a memory64 guest.
            return sig.Type(true).Equals(t) ? name + "64" : null;
        }
        return null;
    }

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
        var posix = all.Where(f => f.Module == PosixModule).ToList();
        var spawn = all.Where(f => f.Module == ThreadsModule).ToList();
        if (funcs.Count == 0 && posix.Count == 0 && spawn.Count == 0) return null;
        bool threads = spawn.Count > 0;
        string mem = module.TotalMemoryCount > 0 ? "m.Mem0" : "null!";
        var sb = new StringBuilder(header);
        // fork: the child is a copy of the instance that runs the module's fork-child export.
        var forkChild = module.Exports.FirstOrDefault(x => x.Kind == ExternalKind.Func && x.Name == ModuleEmitter.ForkChildExport);
        string? fork = forkChild != null && module.FuncTypeOf(forkChild.Index).Equals(new FuncType([], [I])) && posix.Any(f => f.Name == "proc_fork")
            ? $"wasi => {{ var child = m.__Fork(wasi); return () => {funcName(forkChild.Index)}(child); }}"
            : null;
        if (funcs.Count > 0)
            EmitClass(sb, className, ClassName, ModuleName, funcs, mem, threads, null,
                "The module's <c>wasi_snapshot_preview1</c> imports, implemented by a <see cref=\"global::Wasm2Cs.Wasi.WasiPreview1\"/>");
        if (posix.Count > 0)
            EmitClass(sb, className, PosixClassName, PosixModule, posix, mem, threads, fork,
                "The module's <c>wasip1_posix_extension</c> imports (wasm2go's POSIX extension), implemented by a\n    /// <see cref=\"global::Wasm2Cs.Wasi.WasiPreview1\"/>");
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

    private static void EmitClass(StringBuilder sb, string className, string name, string module, List<ImportedFunction> funcs, string mem, bool threads, string? fork, string summary)
    {
        sb.Append("    /// <summary>\n");
        sb.Append("    /// ").Append(summary).Append("\n");
        sb.Append("    /// on the module's memory. Pass it as <see cref=\"Imports.").Append(funcs[0].Property).Append("\"/>.\n");
        sb.Append("    /// </summary>\n");
        sb.Append("    public sealed class ").Append(name).Append(" : ").Append(funcs[0].Interface).Append("\n    {\n");
        sb.Append("        private readonly global::Wasm2Cs.Wasi.WasiPreview1 _wasi;\n\n");
        sb.Append("        public ").Append(name).Append("(global::Wasm2Cs.Wasi.WasiPreview1 wasi)\n        {\n");
        sb.Append("            ArgumentNullException.ThrowIfNull(wasi);\n            _wasi = wasi;\n        }\n\n");
        sb.Append("        /// <summary>The implementation the imports call.</summary>\n");
        sb.Append("        public global::Wasm2Cs.Wasi.WasiPreview1 Wasi => _wasi;\n\n");
        foreach (var f in funcs)
        {
            var t = f.Type;
            sb.Append("        public ").Append(ModuleEmitter.ReturnType(t.Results)).Append(' ').Append(f.Method).Append('(').Append(className).Append(" m");
            for (int i = 0; i < t.Params.Length; i++) sb.Append(", ").Append(ModuleEmitter.CsType(t.Params[i])).Append(" p").Append(i);
            sb.Append(')');
            if (Target(module, f.Name, t) is { } target)
            {
                var call = new StringBuilder("_wasi.").Append(target).Append('(').Append(mem);
                for (int i = 0; i < t.Params.Length; i++) call.Append(", p").Append(i);
                call.Append(')');
                if (fork != null && target is "proc_fork" or "proc_fork64")
                    call = new StringBuilder("_wasi.Fork(").Append(mem).Append(target == "proc_fork" ? ", (ulong)(uint)p0, " : ", (ulong)p0, ").Append(fork).Append(')');
                // With threads, a call ends a thread once another has ended the guest.
                if (threads) sb.Append("\n        {\n            _wasi.ThrowIfEnded();\n            ").Append(t.Results.Length == 0 ? "" : "return ").Append(call).Append(";\n        }\n");
                else sb.Append(" => ").Append(call).Append(";\n");
            }
            else
            {
                bool known = (module == ModuleName && (Functions.ContainsKey(f.Name) || PosixInPreview1.Contains(f.Name))) || (module == PosixModule && PosixFunctions.ContainsKey(f.Name));
                string why = known ? "has another type than " + module + " gives it" : "is not a function of " + module;
                sb.Append(" => throw new WasmTrap(\"").Append(Escape(module)).Append('.').Append(Escape(f.Name)).Append(' ').Append(why).Append("\");\n");
            }
        }
        sb.Append("    }\n\n");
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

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

    /// <summary>The source of <c>{Class}.Wasi.cs</c>, or null when the module imports nothing from preview1.</summary>
    public static string? Emit(string header, string className, bool hasMemory, IEnumerable<ImportedFunction> imports)
    {
        var funcs = imports.Where(f => f.Module == ModuleName).ToList();
        if (funcs.Count == 0) return null;
        string iface = funcs[0].Interface;
        string mem = hasMemory ? "m.Mem0" : "null!";
        var sb = new StringBuilder(header);
        sb.Append("    /// <summary>\n");
        sb.Append("    /// The module's <c>wasi_snapshot_preview1</c> imports, implemented by a <see cref=\"global::Wasm2Cs.Wasi.WasiPreview1\"/>\n");
        sb.Append("    /// on the module's memory. Pass it as <see cref=\"Imports.").Append(funcs[0].Property).Append("\"/>.\n");
        sb.Append("    /// </summary>\n");
        sb.Append("    public sealed class ").Append(ClassName).Append(" : ").Append(iface).Append("\n    {\n");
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
            sb.Append(") => ");
            if (Functions.TryGetValue(f.Name, out var want) && want.Equals(t))
            {
                sb.Append("_wasi.").Append(f.Name).Append('(').Append(mem);
                for (int i = 0; i < t.Params.Length; i++) sb.Append(", p").Append(i);
                sb.Append(");\n");
            }
            else
            {
                string why = want == null ? "is not a function of preview1" : "has another type than preview1 gives it";
                sb.Append("throw new WasmTrap(\"wasi_snapshot_preview1.").Append(Escape(f.Name)).Append(' ').Append(why).Append("\");\n");
            }
        }
        sb.Append("    }\n}\n");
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

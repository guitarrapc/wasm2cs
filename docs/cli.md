# Command-line reference

```
wasm2cs -i <module.wasm> -o <output directory> [options]
```

| option | meaning |
| --- | --- |
| `-i <file>` | input `.wasm` (required) |
| `-o <dir>` | output directory (required), one main file plus `{Class}.Functions{N}.cs` parts |
| `-n <ns>` / `-c <class>` | namespace and class name of the generated module (default `Wasm` and `Module`) |
| `--no-bounds-checks` | access memory without bounds checks; requires a guarded `LinearMemory` (reservation plus 4 GiB guard) |
| `--data inline\|resource` | data segments as base64 in source, or as an embedded resource `{Class}.data.bin` |
| `--custom-section name=file` | also write a custom section's bytes to a file |
| `--internal` | make the generated types internal |
| `--no-names` | do not use the name section for method names |
| `--max-file-size <MiB>` | split output files at about this size (default 4) |
| `--outline <bytes>` | split blocks and loops of functions above this wasm size into methods of their own, so that no method reaches the JIT's size limits (default 0, off; 16000 suits JIT-only builds) |
| `--table-calls <f,...>` | put the named functions in table 0, past its entries, and route direct calls to them through those entries, so that a host can replace them (cs-linux puts its basic-block JIT in front of the kernel's `kw_run`) |
| `--wasi` | also write `{Class}.Wasi.cs`: `{Class}.WasiImports`, which implements the module's `wasi_snapshot_preview1` imports with `Wasm2Cs.Wasi`, `{Class}.WasiPosixImports` for wasm2go's POSIX extension, and `{Class}.WasiThreadsImports` for wasi-threads (see [WASI runtime](wasi.md)) |

Generated code references `Wasm2Cs.Runtime` (`src/Wasm2Cs.Runtime`), which provides
the following:

- linear memory
- tables and typed function references
- traps
- numeric helpers with wasm semantics

The library's `TranslateOptions` mirrors these flags; `--custom-section` is the command's own (`Parser.Parse` gives a module's custom sections).

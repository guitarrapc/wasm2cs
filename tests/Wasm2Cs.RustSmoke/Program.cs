using Wasm2Cs.Wasi;

// Runs the translated Rust program with the process's arguments and standard streams.
using var wasi = new WasiPreview1(new WasiConfig
{
    Args = ["rustsmoke", .. args],
    Stdout = Console.OpenStandardOutput(),
    Stderr = Console.OpenStandardError(),
});
var module = new RustSmoke.Module(new RustSmoke.Module.Imports { WasiSnapshotPreview1 = new RustSmoke.Module.WasiImports(wasi) });
return wasi.Run(module._start);

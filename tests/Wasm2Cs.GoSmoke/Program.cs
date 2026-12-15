using Wasm2Cs.Wasi;

// Runs the translated Go program with the process's arguments and standard streams.
using var wasi = new WasiPreview1(new WasiConfig
{
    Args = ["gosmoke", .. args],
    Stdout = Console.OpenStandardOutput(),
    Stderr = Console.OpenStandardError(),
});
var module = new GoSmoke.Module(new GoSmoke.Module.Imports { WasiSnapshotPreview1 = new GoSmoke.Module.WasiImports(wasi) });
return wasi.Run(module._start);

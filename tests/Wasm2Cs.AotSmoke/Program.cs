using Wasm2Cs.Runtime;

int failures = 0;
void Check(string what, bool ok)
{
    Console.WriteLine((ok ? "ok   " : "FAIL ") + what);
    if (!ok) failures++;
}
string Trap(Action a)
{
    try { a(); return "none"; }
    catch (WasmTrap t) { return t.Message; }
    catch (Exception e) { return e.GetType().Name; }
}

Check("guard traps available", GuardTraps.Available);
var m = new Smoke.Module(new Smoke.Module.Imports());
m.store(100, 42);
Check("in bounds", m.load(100) == 42);
Check("load past the memory traps", Trap(() => m.load(65536)) == WasmTrap.MemoryOutOfBounds);
Check("load straddling the end traps", Trap(() => m.load(65534)) == WasmTrap.MemoryOutOfBounds);
Check("the farthest 32-bit access traps", Trap(() => m.loadFar(-1)) == WasmTrap.MemoryOutOfBounds);
Check("store far past the memory traps", Trap(() => m.store(-4, 1)) == WasmTrap.MemoryOutOfBounds);
Check("grown pages are accessible", m.grow(1) == 1 && Trap(() => m.load(65536)) == "none");
Check("past the grown memory traps", Trap(() => m.load(131072)) == WasmTrap.MemoryOutOfBounds);
var m64 = new Smoke64.Module(new Smoke64.Module.Imports());
Check("memory64 in bounds", Trap(() => m64.load(65532)) == "none");
Check("memory64 past the memory traps", Trap(() => m64.load(65533)) == WasmTrap.MemoryOutOfBounds);
Check("memory64 past the limit traps", Trap(() => m64.load(-1)) == WasmTrap.MemoryOutOfBounds);
Check("memory64 offset in the guard traps", Trap(() => m64.loadMid(0)) == WasmTrap.MemoryOutOfBounds);
Check("memory64 offset past the guard traps", Trap(() => m64.loadFar(0x20)) == WasmTrap.MemoryOutOfBounds);
Check("memory64 grown pages are accessible", m64.grow(1) == 1 && Trap(() => m64.load(131068)) == "none");
unsafe
{
    using var parentMem = new LinearMemory(2, 4, guarded: true);
    parentMem.Base[100] = 5;
    using var forkMem = parentMem.Fork();
    forkMem.Base[100] = 6;
    Check("fork copies and then diverges", parentMem.Base[100] == 5 && forkMem.Base[100] == 6);
    Check("an access past a fork traps", Trap(() => forkMem.Base[LinearMemory.PageSize * 2 + 1] = 1) == nameof(NullReferenceException) && GuardTraps.Take());
}
string? s = args.Length > 99 ? "" : null;
Check("a real null dereference stays one", Trap(() => _ = s!.Length) == nameof(NullReferenceException));
Check("still running after traps", m.load(100) == 42);
return failures == 0 ? 0 : 1;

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
string? s = args.Length > 99 ? "" : null;
Check("a real null dereference stays one", Trap(() => _ = s!.Length) == nameof(NullReferenceException));
Check("still running after traps", m.load(100) == 42);
return failures == 0 ? 0 : 1;

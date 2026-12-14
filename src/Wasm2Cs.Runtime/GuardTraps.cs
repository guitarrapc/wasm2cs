using System.Runtime.InteropServices;

namespace Wasm2Cs.Runtime;

/// <summary>
/// Turns faults in guarded linear memories into traps, where the native helper
/// <c>wasm2cs_guard</c> is available (64-bit Linux and macOS).
/// </summary>
/// <remarks>
/// .NET ends the process on an access violation outside the null page. The helper's signal
/// handler, in front of the runtime's, rewrites a fault inside a registered reservation to a
/// fault at address 0 and marks the thread: the runtime then raises a
/// <see cref="NullReferenceException"/> at the faulting instruction, and <see cref="Take"/> tells
/// it apart from a real null dereference.
/// </remarks>
public static unsafe class GuardTraps
{
    private static readonly bool s_available = Install();

    /// <summary>Whether a fault in a guarded memory becomes a trap: on 64-bit Linux, and in a
    /// NativeAOT binary on macOS. False on Windows, on 32-bit hosts, under the JIT on macOS, and
    /// where the helper library was not built.</summary>
    public static bool Available => s_available;

    private static bool Install()
    {
        if (!Environment.Is64BitProcess || !(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())) return false;
        // On macOS the JIT's runtime (CoreCLR) takes hardware faults as Mach exceptions, before
        // any signal handler; NativeAOT takes them as signals, as on Linux.
        if (OperatingSystem.IsMacOS() && System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported) return false;
        try
        {
            return Native.wasm2cs_guard_install() == 0;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    /// <summary>Registers a reservation; returns its slot, or -1.</summary>
    internal static int Register(byte* lo, ulong length) =>
        s_available ? Native.wasm2cs_guard_register((nuint)lo, (nuint)(lo + length)) : -1;

    internal static void Unregister(int slot)
    {
        if (slot >= 0) Native.wasm2cs_guard_unregister(slot);
    }

    /// <summary>
    /// Whether the last fault on this thread was an access to a guarded memory, which an
    /// exception filter on <see cref="NullReferenceException"/> asks; clears it.
    /// </summary>
    public static bool Take() => s_available && Native.wasm2cs_guard_take() != 0;

    private static class Native
    {
        [DllImport("wasm2cs_guard")]
        public static extern int wasm2cs_guard_install();

        [DllImport("wasm2cs_guard")]
        public static extern int wasm2cs_guard_register(nuint lo, nuint hi);

        [DllImport("wasm2cs_guard")]
        public static extern void wasm2cs_guard_unregister(int slot);

        [DllImport("wasm2cs_guard")]
        public static extern int wasm2cs_guard_take();
    }
}

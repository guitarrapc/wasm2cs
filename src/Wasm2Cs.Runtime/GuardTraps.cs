using System.Runtime.CompilerServices;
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
    // On macOS the JIT's runtime (CoreCLR) takes hardware faults as Mach exceptions on a port it
    // sets for each thread, before any signal: the helper puts a port of its own in front of the
    // runtime's, thread by thread (EnterThread). NativeAOT takes faults as signals, as on Linux.
    private static readonly bool s_perThread = OperatingSystem.IsMacOS() && RuntimeFeature.IsDynamicCodeSupported;
    private static readonly bool s_available = Install();

    [ThreadStatic] private static bool t_entered;

    /// <summary>Whether a fault in a guarded memory becomes a trap: on 64-bit Linux and macOS.
    /// False on Windows, on 32-bit hosts, and where the helper library was not built.</summary>
    public static bool Available => s_available;

    private static bool Install()
    {
        if (!Environment.Is64BitProcess || !(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())) return false;
        try
        {
            if (Native.wasm2cs_guard_install() != 0) return false;
            return !s_perThread || Native.wasm2cs_guard_install_mach() == 0;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    /// <summary>
    /// Readies the calling thread for traps, where the runtime needs it per thread (the JIT on
    /// macOS); does nothing elsewhere. Generated exports call it before they run the guest.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void EnterThread()
    {
        if (s_perThread && !t_entered) EnterThreadSlow();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void EnterThreadSlow()
    {
        t_entered = true;
        if (s_available) Native.wasm2cs_guard_attach_thread();
    }

    /// <summary>Registers a reservation; returns its slot, or -1.</summary>
    internal static int Register(byte* lo, ulong length)
    {
        if (!s_available) return -1;
        EnterThread();
        return Native.wasm2cs_guard_register((nuint)lo, (nuint)(lo + length));
    }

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

        [DllImport("wasm2cs_guard")]
        public static extern int wasm2cs_guard_install_mach();

        [DllImport("wasm2cs_guard")]
        public static extern int wasm2cs_guard_attach_thread();
    }
}

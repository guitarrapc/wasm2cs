using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Wasm2Cs.Runtime;

/// <summary>
/// Turns faults in guarded linear memories into traps, where the native helper
/// <c>wasm2cs_guard</c> is available (64-bit Linux and macOS), and on 64-bit Windows.
/// </summary>
/// <remarks>
/// .NET ends the process on an access violation outside the null page. The helper's signal
/// handler, in front of the runtime's, rewrites a fault inside a registered reservation to a
/// fault at address 0 and marks the thread: the runtime then raises a
/// <see cref="NullReferenceException"/> at the faulting instruction, and <see cref="Take"/> tells
/// it apart from a real null dereference. On Windows a vectored exception handler in front of the
/// runtime's does the same (see <see cref="Windows"/>).
/// </remarks>
public static unsafe class GuardTraps
{
    // On macOS the JIT's runtime (CoreCLR) takes hardware faults as Mach exceptions on a port it
    // sets for each thread, before any signal: the helper puts a port of its own in front of the
    // runtime's, thread by thread (EnterThread). NativeAOT takes faults as signals, as on Linux.
    private static readonly bool s_perThread = OperatingSystem.IsMacOS() && RuntimeFeature.IsDynamicCodeSupported;
    private static readonly bool s_windows = OperatingSystem.IsWindows();
    private static readonly bool s_available = Install();

    [ThreadStatic] private static bool t_entered;

    /// <summary>Whether a fault in a guarded memory becomes a trap: on 64-bit Linux, macOS and
    /// Windows (x64 and arm64). False on 32-bit hosts, and where the helper library was not built.</summary>
    public static bool Available => s_available;

    private static bool Install()
    {
        if (!Environment.Is64BitProcess) return false;
        if (s_windows) return Windows.Install();
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())) return false;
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
        if (s_windows) return Windows.Register((ulong)lo, (ulong)(lo + length));
        EnterThread();
        return Native.wasm2cs_guard_register((nuint)lo, (nuint)(lo + length));
    }

    internal static void Unregister(int slot)
    {
        if (slot < 0) return;
        if (s_windows) Windows.Unregister(slot);
        else Native.wasm2cs_guard_unregister(slot);
    }

    /// <summary>
    /// Whether the last fault on this thread was an access to a guarded memory, which an
    /// exception filter on <see cref="NullReferenceException"/> asks; clears it.
    /// </summary>
    public static bool Take() => s_available && (s_windows ? Windows.Take() : Native.wasm2cs_guard_take() != 0);

    /// <summary>
    /// Windows: a vectored exception handler, installed first, so in front of the runtime's (CoreCLR
    /// and NativeAOT both handle faults in a vectored handler). For an access violation inside a
    /// registered reservation it clears the fault address in the exception record, which makes the
    /// runtime raise a <see cref="NullReferenceException"/>, and sets the thread's TLS slot. The
    /// handler runs on the faulting thread in the middle of managed code, where no managed code may
    /// run, and needs no native library: it is the few machine instructions below, for x64 and arm64,
    /// copied into executable memory with the address of the registry and the TLS slot patched in.
    /// The registry is <see cref="Slots"/> pairs of [lo, hi) after a count of the slots ever used;
    /// a slot is claimed with hi still 0, which no address matches.
    /// </summary>
    private static class Windows
    {
        private const int Slots = 4096;
        private const uint StatusAccessViolation = 0xC0000005;
        // The TLS slots of the thread environment block, the same offset on x64 (gs) and arm64 (x18).
        private const int TebTlsSlots = 0x1480, TebTlsSlotCount = 64;

        // ml64 (rcx = EXCEPTION_POINTERS*):
        //     mov rax, [rcx]                     ; the EXCEPTION_RECORD
        //     cmp dword ptr [rax], 0C0000005h    ; ExceptionCode: an access violation
        //     jne done
        //     cmp dword ptr [rax+18h], 2         ; NumberParameters
        //     jb done
        //     mov rdx, [rax+28h]                 ; ExceptionInformation[1]: the address
        //     mov r8, <registry>
        //     mov r9, [r8]                       ; slots used
        //     add r8, 16
        //     test r9, r9
        //     jz done
        // lp: mov r10, [r8]
        //     test r10, r10
        //     jz next
        //     cmp rdx, r10
        //     jb next
        //     cmp rdx, [r8+8]
        //     jb hit
        // next: add r8, 16
        //     dec r9
        //     jnz lp
        // done: xor eax, eax                     ; EXCEPTION_CONTINUE_SEARCH
        //     ret
        // hit: mov qword ptr [rax+28h], 0
        //     mov qword ptr gs:[<TLS slot>], 1
        //     jmp done
        private static ReadOnlySpan<byte> X64 =>
        [
            0x48, 0x8B, 0x01, 0x81, 0x38, 0x05, 0x00, 0x00, 0xC0, 0x75, 0x3C, 0x83, 0x78, 0x18, 0x02, 0x72,
            0x36, 0x48, 0x8B, 0x50, 0x28, 0x49, 0xB8, 0, 0, 0, 0, 0, 0, 0, 0, 0x4D,
            0x8B, 0x08, 0x49, 0x83, 0xC0, 0x10, 0x4D, 0x85, 0xC9, 0x74, 0x1C, 0x4D, 0x8B, 0x10, 0x4D, 0x85,
            0xD2, 0x74, 0x0B, 0x49, 0x3B, 0xD2, 0x72, 0x06, 0x49, 0x3B, 0x50, 0x08, 0x72, 0x0C, 0x49, 0x83,
            0xC0, 0x10, 0x49, 0xFF, 0xC9, 0x75, 0xE4, 0x33, 0xC0, 0xC3, 0x48, 0xC7, 0x40, 0x28, 0x00, 0x00,
            0x00, 0x00, 0x65, 0x48, 0xC7, 0x04, 0x25, 0, 0, 0, 0, 0x01, 0x00, 0x00, 0x00, 0xEB,
            0xE6,
        ];
        private const int X64Registry = 0x17, X64TlsSlot = 0x57;

        // arm64 (x0 = EXCEPTION_POINTERS*, x18 = the TEB):
        //     ldr x1, [x0]
        //     ldr w2, [x1]
        //     mov w3, #5
        //     movk w3, #0xC000, lsl #16
        //     cmp w2, w3
        //     b.ne done
        //     ldr w2, [x1, #0x18]
        //     cmp w2, #2
        //     b.lo done
        //     ldr x2, [x1, #0x28]
        //     ldr x3, registry
        //     ldr x4, [x3], #16
        //     cbz x4, done
        // lp: ldr x5, [x3]
        //     cbz x5, next
        //     cmp x2, x5
        //     b.lo next
        //     ldr x5, [x3, #8]
        //     cmp x2, x5
        //     b.lo hit
        // next: add x3, x3, #16
        //     subs x4, x4, #1
        //     b.ne lp
        // done: mov w0, #0
        //     ret
        // hit: str xzr, [x1, #0x28]
        //     mov x5, #1
        //     str x5, [x18, #<TLS slot>]
        //     b done
        //     nop
        // registry: .quad <registry>
        private static ReadOnlySpan<uint> Arm64 =>
        [
            0xF9400001, 0xB9400022, 0x528000A3, 0x72B80003, 0x6B03005F, 0x54000241, 0xB9401822, 0x7100085F,
            0x540001E3, 0xF9401422, 0x58000283, 0xF8410464, 0xB4000164, 0xF9400065, 0xB40000C5, 0xEB05005F,
            0x54000083, 0xF9400465, 0xEB05005F, 0x540000C3, 0x91004063, 0xF1000484, 0x54FFFEE1, 0x52800000,
            0xD65F03C0, 0xF900143F, 0xD2800025, 0xF9000245, 0x17FFFFFB, 0xD503201F, 0, 0,
        ];
        private const int Arm64StrTls = 27, Arm64Registry = 30;

        private static uint s_tls;
        private static ulong* s_registry;

        public static bool Install()
        {
            var arch = RuntimeInformation.ProcessArchitecture;
            if (arch is not (Architecture.X64 or Architecture.Arm64)) return false;
            uint tls = Native.TlsAlloc();
            // A slot of the TEB's own array, which the handler can reach without a call.
            if (tls >= TebTlsSlotCount)
            {
                if (tls != uint.MaxValue) Native.TlsFree(tls);
                return false;
            }
            ulong* registry = (ulong*)NativeMemory.AllocZeroed((nuint)(2 + 2 * Slots), sizeof(ulong));
            const nuint size = 4096;
            byte* code = (byte*)Native.VirtualAlloc(null, size, Native.MemCommit | Native.MemReserve, Native.PageReadWrite);
            if (code == null)
            {
                NativeMemory.Free(registry);
                Native.TlsFree(tls);
                return false;
            }
            int tlsOffset = TebTlsSlots + (int)tls * sizeof(ulong);
            if (arch == Architecture.X64)
            {
                X64.CopyTo(new Span<byte>(code, X64.Length));
                *(ulong*)(code + X64Registry) = (ulong)registry;
                *(int*)(code + X64TlsSlot) = tlsOffset;
            }
            else
            {
                var words = new Span<uint>(code, Arm64.Length);
                Arm64.CopyTo(words);
                // str x5, [x18, #offset]: the offset in 8-byte units at bit 10.
                words[Arm64StrTls] |= (uint)(tlsOffset / sizeof(ulong)) << 10;
                *(ulong*)(code + Arm64Registry * sizeof(uint)) = (ulong)registry;
            }
            uint old;
            if (!Native.VirtualProtect(code, size, Native.PageExecuteRead, &old) ||
                !Native.FlushInstructionCache(Native.GetCurrentProcess(), code, size) ||
                Native.AddVectoredExceptionHandler(1, code) == null)
            {
                Native.VirtualFree(code, 0, Native.MemRelease);
                NativeMemory.Free(registry);
                Native.TlsFree(tls);
                return false;
            }
            s_tls = tls;
            s_registry = registry;
            return true;
        }

        public static int Register(ulong lo, ulong hi)
        {
            ulong* slots = s_registry + 2;
            for (int i = 0; i < Slots; i++)
            {
                ref ulong slotLo = ref slots[2 * i];
                ref ulong slotHi = ref slots[2 * i + 1];
                if (Volatile.Read(ref slotLo) != 0) continue;
                Volatile.Write(ref slotHi, 0);
                if (Interlocked.CompareExchange(ref slotLo, lo, 0) != 0) continue;
                Volatile.Write(ref slotHi, hi);
                ulong used;
                while ((used = Volatile.Read(ref *s_registry)) < (ulong)(i + 1) &&
                       Interlocked.CompareExchange(ref *s_registry, (ulong)(i + 1), used) != used)
                {
                }
                return i;
            }
            return -1;
        }

        public static void Unregister(int slot)
        {
            if (slot >= Slots) return;
            ulong* slots = s_registry + 2;
            Volatile.Write(ref slots[2 * slot + 1], 0);
            Volatile.Write(ref slots[2 * slot], 0);
        }

        public static bool Take()
        {
            if (Native.TlsGetValue(s_tls) == null) return false;
            Native.TlsSetValue(s_tls, null);
            return true;
        }

        private static class Native
        {
            public const uint MemCommit = 0x1000, MemReserve = 0x2000, MemRelease = 0x8000;
            public const uint PageReadWrite = 0x04, PageExecuteRead = 0x20;

            [DllImport("kernel32")]
            public static extern uint TlsAlloc();

            [DllImport("kernel32")]
            public static extern int TlsFree(uint index);

            [DllImport("kernel32")]
            public static extern void* TlsGetValue(uint index);

            [DllImport("kernel32")]
            public static extern int TlsSetValue(uint index, void* value);

            [DllImport("kernel32")]
            public static extern void* VirtualAlloc(void* address, nuint size, uint type, uint protect);

            [DllImport("kernel32")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool VirtualProtect(void* address, nuint size, uint protect, uint* old);

            [DllImport("kernel32")]
            public static extern int VirtualFree(void* address, nuint size, uint type);

            [DllImport("kernel32")]
            public static extern nint GetCurrentProcess();

            [DllImport("kernel32")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool FlushInstructionCache(nint process, void* address, nuint size);

            [DllImport("kernel32")]
            public static extern void* AddVectoredExceptionHandler(uint first, void* handler);
        }
    }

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

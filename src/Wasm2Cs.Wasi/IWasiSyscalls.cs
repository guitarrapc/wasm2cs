using System.Runtime.InteropServices;

namespace Wasm2Cs.Wasi;

/// <summary>
/// A system call the guest makes with <c>syscall(2)</c>: its number, as in the Linux ABI
/// (asm-generic's, arm64's, on every host), and its arguments as the guest gave them.
/// </summary>
public readonly unsafe struct WasiSyscall
{
    /// <summary>The call's number in the Linux ABI.</summary>
    public long Number { get; init; }
    /// <summary>The six arguments; those past the ones the guest gave are 0.</summary>
    public ReadOnlySpan<ulong> Args => _args;
    private readonly ulong[] _args;
    /// <summary>Bit i is set for an argument that is an address of the guest's memory.</summary>
    public uint Pointers { get; init; }
    /// <summary>The guest's memory, up to its current size.</summary>
    public byte* MemoryBase { get; init; }
    /// <summary>The size of the guest's memory.</summary>
    public ulong MemorySize { get; init; }
    /// <summary>The guest is a copy made by <c>fork</c>, which shares the host process with the guest it was forked from.</summary>
    public bool Forked { get; init; }

    public WasiSyscall(long number, ulong[] args)
    {
        Number = number;
        _args = args.Length == 6 ? args : throw new ArgumentException("six arguments", nameof(args));
    }
}

/// <summary>
/// Makes the guest's <c>syscall(2)</c> (<see cref="WasiConfig.Syscalls"/>). Returns
/// <see cref="WasiErrno.Success"/> with what the call returns, or the errno the guest's call
/// fails with; <see cref="WasiSyscalls.NotMade"/> says the call was not made for a copy made by
/// <c>fork</c>, which the guest tells apart from every errno.
/// </summary>
public interface IWasiSyscalls
{
    WasiErrno Syscall(in WasiSyscall call, out long result);
}

/// <summary>Ready-made <see cref="IWasiSyscalls"/>.</summary>
public static class WasiSyscalls
{
    /// <summary>What <see cref="IWasiSyscalls.Syscall"/> returns for a call it does not make for a forked guest.</summary>
    public const WasiErrno NotMade = (WasiErrno)ushort.MaxValue;

    /// <summary>
    /// The host's kernel, for a guest that is trusted with it. The call is made as the host's call
    /// of the same name: on Linux arm64 every number the ABI assigns, on Linux x64 every one
    /// x86-64 has (by a table, as wasm2go's <c>HostSyscalls</c>); elsewhere none (ENOSYS).
    /// Arguments marked as pointers become the host's addresses of the guest's bytes (EFAULT past
    /// the end of its memory); nothing else is translated or bounded: flags and structures are the
    /// host kernel's, and the call acts on the host process (its descriptors, ids, memory), which
    /// no other setting of <see cref="WasiConfig"/> limits. A forked guest gets only calls that
    /// depend on no state of the process (<c>clock_gettime</c>/<c>clock_getres</c> of a clock
    /// that is not a CPU-time one, <c>sched_yield</c>, <c>uname</c>, <c>getcpu</c>,
    /// <c>gettimeofday</c>, <c>getrandom</c>), with their pointers checked; the others are
    /// <see cref="NotMade"/>.
    /// </summary>
    public static IWasiSyscalls Host { get; } = OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64
        ? new LinuxHostSyscalls()
        : new NoSyscalls();

    private sealed class NoSyscalls : IWasiSyscalls
    {
        public WasiErrno Syscall(in WasiSyscall call, out long result) { result = 0; return WasiErrno.NoSys; }
    }

    private const long ClockGettime = 113, ClockGetres = 114, SchedYield = 124, Uname = 160, Gettimeofday = 169, Getcpu = 168, Getrandom = 278;

    /// <summary>
    /// Whether a forked guest may make the call (<see cref="WasiErrno.Success"/>), and its pointers are
    /// right: <see cref="NotMade"/> for a call it may not make, EINVAL for a pointer where the call
    /// takes a number or a number other than 0 where it takes a pointer, EFAULT for bytes outside
    /// the guest's memory.
    /// </summary>
    internal static WasiErrno ForkedCall(in WasiSyscall call)
    {
        // (argument, size, the argument that is the size or -1)
        (int Arg, ulong Size, int Length)[]? ptrs = call.Number switch
        {
            ClockGettime or ClockGetres => CpuTimeClock((int)call.Args[0]) ? null : [(1, 16, -1)],
            SchedYield => [],
            Uname => [(0, 390, -1)],
            Getcpu => [(0, 4, -1), (1, 4, -1), (2, 0, -1)],
            Gettimeofday => [(0, 16, -1), (1, 8, -1)],
            Getrandom => [(0, 0, 1)],
            _ => null,
        };
        if (ptrs == null) return NotMade;
        uint mask = 0;
        foreach (var (arg, size, length) in ptrs)
        {
            mask |= 1u << arg;
            ulong v = call.Args[arg];
            if ((call.Pointers & (1u << arg)) == 0)
            {
                if (v != 0) return WasiErrno.Inval;
                continue;
            }
            ulong n = length >= 0 ? call.Args[length] : size;
            if (v > call.MemorySize || n > call.MemorySize - v) return WasiErrno.Fault;
        }
        return (call.Pointers & ~mask) != 0 ? WasiErrno.Inval : WasiErrno.Success;
    }

    /// <summary>CLOCK_PROCESS_CPUTIME_ID, CLOCK_THREAD_CPUTIME_ID, or a negative (per-process or per-thread CPU) clock.</summary>
    private static bool CpuTimeClock(int id) => id < 0 || id == 2 || id == 3;
}

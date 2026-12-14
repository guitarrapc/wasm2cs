using System.Buffers.Binary;
using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

// syscall(2): sys_syscall hands the guest's call to WasiConfig.Syscalls (ENOSYS without one).
public partial class WasiPreview1
{
    /// <summary>What sys_syscall returns for a call not made for a forked guest: no errno, as the call was not made.</summary>
    private const int SyscallNotMade = 1;

    private unsafe int Px_sys_syscall(LinearMemory memory, Abi abi, long number, ulong argsPtr, int nargs, int ptrs, ulong resultPtr)
    {
        var sys = Config.Syscalls;
        if (sys == null) return Neg(WasiErrno.NoSys);
        if (nargs is < 0 or > 6) return Neg(WasiErrno.Inval);
        if (!TryBytes(memory, argsPtr, (ulong)nargs * 8, out var raw) || !TryBytes(memory, resultPtr, 8, out _)) return Neg(WasiErrno.Fault);
        var args = new ulong[6];
        for (int i = 0; i < nargs; i++) args[i] = BinaryPrimitives.ReadUInt64LittleEndian(raw[(i * 8)..]);
        var call = new WasiSyscall(number, args)
        {
            Pointers = (uint)ptrs & ((1u << nargs) - 1),
            MemoryBase = memory.Base,
            MemorySize = memory.Size,
            Forked = _forked,
        };
        var err = sys.Syscall(call, out long r);
        if (err == WasiSyscalls.NotMade) return SyscallNotMade;
        if (err != WasiErrno.Success) return Neg(err);
        TryBytes(memory, resultPtr, 8, out var o);
        U64(o, 0, (ulong)r);
        return Success;
    }
}

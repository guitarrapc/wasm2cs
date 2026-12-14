using System.Buffers.Binary;
using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

// System V IPC: the ipc_* functions hand the guest's calls to WasiConfig.Ipc (ENOSYS without one).
// A wasm32 guest's structures are not Linux's 64-bit ones the IPC takes, so as in wasm2go it gets
// only ipc_get, semop and the ipc_ctl commands that pass no structure; msgsnd, msgrcv, shmat,
// shmdt and the rest of ipc_ctl are ENOSYS for it. A memory64 guest gets them all.
public partial class WasiPreview1
{
    private const int IpcRmid = 0, IpcCmdGetPid = 11, IpcCmdGetVal = 12, IpcCmdGetNcnt = 14, IpcCmdGetZcnt = 15, IpcCmdSetVal = 16;
    private const int ShmLock = 11, ShmUnlock = 12;
    /// <summary>Where shmid64_ds has the size of the segment (shm_segsz).</summary>
    private const int ShmSegsz = 48;

    /// <summary>The segments the guest has attached: address and length, by address.</summary>
    private readonly Dictionary<ulong, ulong> _shm = [];

    private static bool IpcPassesNoStructure(int kind, int cmd) => cmd == IpcRmid || kind switch
    {
        (int)WasiIpcKind.SemaphoreSet => cmd is IpcCmdGetPid or IpcCmdGetVal or IpcCmdGetNcnt or IpcCmdGetZcnt or IpcCmdSetVal,
        (int)WasiIpcKind.SharedMemory => cmd is ShmLock or ShmUnlock,
        _ => false,
    };

    private WasiErrno Ipc(int kind, out IWasiIpc ipc)
    {
        ipc = Config.Ipc!;
        if (Config.Ipc == null) return WasiErrno.NoSys;
        if (kind is < 0 or > 2) return WasiErrno.Inval;
        return WasiErrno.Success;
    }

    private int Px_ipc_get(LinearMemory memory, Abi abi, int kind, int key, long arg, int flags, ulong idPtr)
    {
        if (!TryBytes(memory, idPtr, 4, out var o)) return Neg(WasiErrno.Fault);
        var err = Ipc(kind, out var ipc);
        if (err != WasiErrno.Success) return Neg(err);
        err = ipc.Get((WasiIpcKind)kind, key, (ulong)arg, flags, out int id);
        if (err != WasiErrno.Success) return Neg(err);
        U32(o, 0, (uint)id);
        return Success;
    }

    private unsafe int Px_ipc_ctl(LinearMemory memory, Abi abi, int kind, int id, int num, int cmd, long arg, ulong bufPtr, ulong resultPtr)
    {
        var err = Ipc(kind, out var ipc);
        if (abi == Abi.Wasm32 && err == WasiErrno.Success && !IpcPassesNoStructure(kind, cmd)) return Neg(WasiErrno.NoSys);
        if (!TryBytes(memory, resultPtr, 8, out var o)) return Neg(WasiErrno.Fault);
        if (err != WasiErrno.Success) return Neg(err);
        ulong size = memory.Size;
        var buf = bufPtr <= size ? new Span<byte>(memory.Base + bufPtr, (int)Math.Min(size - bufPtr, int.MaxValue)) : default;
        err = ipc.Control((WasiIpcKind)kind, id, num, cmd, (ulong)arg, buf, out long r);
        if (err != WasiErrno.Success) return Neg(err);
        U64(o, 0, (ulong)r);
        return Success;
    }

    private int Px_ipc_semop(LinearMemory memory, Abi abi, int id, ulong opsPtr, long nops)
    {
        var err = Ipc((int)WasiIpcKind.SemaphoreSet, out var ipc);
        if (err != WasiErrno.Success) return Neg(err);
        if ((ulong)nops > ulong.MaxValue / 6) return Neg(WasiErrno.TooBig);
        if (!TryBytes(memory, opsPtr, (ulong)nops * 6, out var ops)) return Neg(WasiErrno.Fault);
        err = ipc.Semop(id, ops);
        return err == WasiErrno.Success ? Success : Neg(err);
    }

    /// <summary>The message at <paramref name="msgPtr"/>: its type (8 bytes), then <paramref name="size"/> bytes.</summary>
    private static bool IpcMessage(LinearMemory memory, ulong msgPtr, long size, out Span<byte> msg)
    {
        msg = default;
        return (ulong)size <= ulong.MaxValue - 8 && TryBytes(memory, msgPtr, 8 + (ulong)size, out msg);
    }

    private int Px_ipc_msgsnd(LinearMemory memory, Abi abi, int id, ulong msgPtr, long size, int flags)
    {
        if (abi == Abi.Wasm32) return Neg(WasiErrno.NoSys);
        var err = Ipc((int)WasiIpcKind.MessageQueue, out var ipc);
        if (err != WasiErrno.Success) return Neg(err);
        if (!IpcMessage(memory, msgPtr, size, out var msg)) return Neg(WasiErrno.Fault);
        err = ipc.Msgsnd(id, msg, flags);
        return err == WasiErrno.Success ? Success : Neg(err);
    }

    private int Px_ipc_msgrcv(LinearMemory memory, Abi abi, int id, ulong msgPtr, long size, long typ, int flags, ulong receivedPtr)
    {
        if (abi == Abi.Wasm32) return Neg(WasiErrno.NoSys);
        var err = Ipc((int)WasiIpcKind.MessageQueue, out var ipc);
        if (err != WasiErrno.Success) return Neg(err);
        if (!IpcMessage(memory, msgPtr, size, out var msg) || !TryBytes(memory, receivedPtr, 8, out _)) return Neg(WasiErrno.Fault);
        err = ipc.Msgrcv(id, msg, typ, flags, out long n);
        if (err != WasiErrno.Success) return Neg(err);
        TryBytes(memory, receivedPtr, 8, out var o);
        U64(o, 0, (ulong)n);
        return Success;
    }

    private unsafe int Px_ipc_shmat(LinearMemory memory, Abi abi, int id, ulong addr, long size, int flags)
    {
        if (abi == Abi.Wasm32) return Neg(WasiErrno.NoSys);
        var err = Ipc((int)WasiIpcKind.SharedMemory, out var ipc);
        if (err != WasiErrno.Success) return Neg(err);
        if (size <= 0 || !memory.TryCheck(addr, (ulong)size)) return Neg(WasiErrno.Inval);
        if (OperatingSystem.IsWindows()) return Neg(WasiErrno.NoMem);
        ulong page = (ulong)Environment.SystemPageSize;
        // The memory starts at a page boundary, so the guest's address is where in a page the host's is.
        if (addr % page != 0) return Neg(WasiErrno.Inval);
        Span<byte> st = stackalloc byte[LinuxHostIpc.StructSize(WasiIpcKind.SharedMemory)];
        err = ipc.Control(WasiIpcKind.SharedMemory, id, 0, 2 /* IPC_STAT */, 0, st, out _);
        if (err != WasiErrno.Success) return Neg(err);
        ulong segsz = BinaryPrimitives.ReadUInt64LittleEndian(st[ShmSegsz..]);
        if (segsz > (ulong)size) return Neg(WasiErrno.Inval);
        ulong pages = segsz + (page - segsz % page) % page;
        if (pages > (ulong)size) return Neg(WasiErrno.Inval);
        lock (_shm)
        {
            foreach (var (other, len) in _shm)
                if (addr < other + len && other < addr + pages) return Neg(WasiErrno.Inval);
            err = ipc.ShmAttach(id, memory.Base + addr, pages, flags);
            if (err != WasiErrno.Success) return Neg(err);
            _shm[addr] = pages;
        }
        return Success;
    }

    private unsafe int Px_ipc_shmdt(LinearMemory memory, Abi abi, ulong addr)
    {
        if (abi == Abi.Wasm32) return Neg(WasiErrno.NoSys);
        var err = Ipc((int)WasiIpcKind.SharedMemory, out var ipc);
        if (err != WasiErrno.Success) return Neg(err);
        lock (_shm)
        {
            if (!_shm.TryGetValue(addr, out ulong len)) return Neg(WasiErrno.Inval);
            err = ipc.ShmDetach(memory.Base + addr, len);
            if (err != WasiErrno.Success) return Neg(err);
            _shm.Remove(addr);
        }
        return Success;
    }
}

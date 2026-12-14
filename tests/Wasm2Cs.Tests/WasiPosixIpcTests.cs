using System.Buffers.Binary;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasi;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>System V IPC of the POSIX extension (<c>ipc_*</c>), with <see cref="WasiIpc.Host"/> where the host has it.</summary>
public sealed unsafe class WasiPosixIpcTests : IDisposable
{
    private const int IpcPrivate = 0, IpcCreat = 0x200, IpcRmid = 0, IpcStat = 2, GetVal = 12, SetVal = 16, IpcNoWait = 0x800;
    private const int Mq = 0, Sem = 1, Shm = 2;

    private readonly LinearMemory _mem = new(4, is64: true, guarded: GuardTraps.Available);

    public void Dispose() => _mem.Dispose();

    private static int Neg(WasiErrno e) => -(int)e;
    private Span<byte> Mem(long addr, int len) => new(_mem.Base + addr, len);
    private uint U32(long addr) => BinaryPrimitives.ReadUInt32LittleEndian(Mem(addr, 4));
    private ulong U64(long addr) => BinaryPrimitives.ReadUInt64LittleEndian(Mem(addr, 8));

    private static bool HostHasIpc => WasiIpc.Host.Get(WasiIpcKind.SemaphoreSet, IpcPrivate, 1, IpcCreat | 0x180, out int id) == WasiErrno.Success
        && WasiIpc.Host.Control(WasiIpcKind.SemaphoreSet, id, 0, IpcRmid, 0, default, out _) == WasiErrno.Success;

    private int Get(WasiPreview1 w, int kind, long arg)
    {
        Assert.Equal(0, w.ipc_get64(_mem, kind, IpcPrivate, arg, IpcCreat | 0x180, 0));
        return (int)U32(0);
    }

    private void Remove(WasiPreview1 w, int kind, int id) => Assert.Equal(0, w.ipc_ctl64(_mem, kind, id, 0, IpcRmid, 0, 0, 8));

    [Fact]
    public void WithoutAnIpcTheCallsAreNotProvided()
    {
        using var w = new WasiPreview1();
        Assert.Equal(Neg(WasiErrno.NoSys), w.ipc_get64(_mem, Mq, IpcPrivate, 0, IpcCreat, 0));
        Assert.Equal(Neg(WasiErrno.NoSys), w.ipc_semop(_mem, 1, 0, 1));
        Assert.Equal(Neg(WasiErrno.NoSys), w.ipc_shmdt64(_mem, 0));
    }

    [Fact]
    public void AWasm32GuestGetsOnlyTheCallsWithoutStructures()
    {
        using var w = new WasiPreview1(new WasiConfig { Ipc = WasiIpc.Host });
        Assert.Equal(Neg(WasiErrno.NoSys), w.ipc_msgsnd(_mem, 1, 0, 0, 0));
        Assert.Equal(Neg(WasiErrno.NoSys), w.ipc_msgrcv(_mem, 1, 0, 0, 0, 0, 0));
        Assert.Equal(Neg(WasiErrno.NoSys), w.ipc_shmat(_mem, 1, 0, 4096, 0));
        Assert.Equal(Neg(WasiErrno.NoSys), w.ipc_shmdt(_mem, 0));
        Assert.Equal(Neg(WasiErrno.NoSys), w.ipc_ctl(_mem, Mq, 1, 0, IpcStat, 0, 0, 8));
        Assert.Equal(Neg(WasiErrno.Inval), w.ipc_get(_mem, 3, IpcPrivate, 0, 0, 0));
    }

    [Fact]
    public void Semaphores()
    {
        if (!OperatingSystem.IsLinux()) return; // WasiIpc.Host is Linux's
        Assert.True(HostHasIpc);
        using var w = new WasiPreview1(new WasiConfig { Ipc = WasiIpc.Host });
        int id = Get(w, Sem, 2);
        try
        {
            Assert.Equal(0, w.ipc_ctl(_mem, Sem, id, 1, SetVal, 3, 0, 8));
            // semop: sem 1 -= 2, without waiting.
            BinaryPrimitives.WriteUInt16LittleEndian(Mem(100, 2), 1);
            BinaryPrimitives.WriteInt16LittleEndian(Mem(102, 2), -2);
            BinaryPrimitives.WriteInt16LittleEndian(Mem(104, 2), IpcNoWait);
            Assert.Equal(0, w.ipc_semop(_mem, id, 100, 1));
            Assert.Equal(0, w.ipc_ctl(_mem, Sem, id, 1, GetVal, 0, 0, 8));
            Assert.Equal(1ul, U64(8));
            Assert.Equal(Neg(WasiErrno.Again), w.ipc_semop(_mem, id, 100, 1));
        }
        finally { Remove(w, Sem, id); }
    }

    [Fact]
    public void MessageQueues()
    {
        if (!OperatingSystem.IsLinux()) return; // WasiIpc.Host is Linux's
        Assert.True(HostHasIpc);
        using var w = new WasiPreview1(new WasiConfig { Ipc = WasiIpc.Host });
        int id = Get(w, Mq, 0);
        try
        {
            BinaryPrimitives.WriteInt64LittleEndian(Mem(100, 8), 7);
            "hello"u8.CopyTo(Mem(108, 5));
            Assert.Equal(0, w.ipc_msgsnd64(_mem, id, 100, 5, 0));
            Assert.Equal(Neg(WasiErrno.NoMsg), w.ipc_msgrcv64(_mem, id, 200, 64, 8, IpcNoWait, 16));
            Assert.Equal(0, w.ipc_msgrcv64(_mem, id, 200, 64, 7, IpcNoWait, 16));
            Assert.Equal(5ul, U64(16));
            Assert.Equal(7ul, U64(200));
            Assert.Equal("hello"u8.ToArray(), Mem(208, 5).ToArray());
            Assert.Equal(0, w.ipc_ctl64(_mem, Mq, id, 0, IpcStat, 0, 300, 8));
        }
        finally { Remove(w, Mq, id); }
    }

    [Fact]
    public void SharedMemoryIsSharedWhereItIsAttached()
    {
        if (!OperatingSystem.IsLinux()) return; // WasiIpc.Host is Linux's
        Assert.True(HostHasIpc);
        using var w = new WasiPreview1(new WasiConfig { Ipc = WasiIpc.Host });
        long page = Environment.SystemPageSize;
        int id = Get(w, Shm, 100);
        try
        {
            long a = 4 * page, b = 8 * page;
            Mem(a, 4).Fill(9);
            Assert.Equal(Neg(WasiErrno.Inval), w.ipc_shmat64(_mem, id, a + 1, page, 0));
            Assert.Equal(0, w.ipc_shmat64(_mem, id, a, page, 0));
            Assert.Equal(0u, U32(a)); // the segment, not the memory that was there
            Assert.Equal(Neg(WasiErrno.Inval), w.ipc_shmat64(_mem, id, a, page, 0)); // taken
            Assert.Equal(0, w.ipc_shmat64(_mem, id, b, 2 * page, 0));
            Mem(a, 4).Fill(5);
            Assert.Equal(0x05050505u, U32(b));
            Assert.Equal(0, w.ipc_shmdt64(_mem, a));
            Assert.Equal(0u, U32(a));
            Mem(a, 4).Fill(1); // ordinary memory again
            Assert.Equal(0x05050505u, U32(b));
            Assert.Equal(0, w.ipc_shmdt64(_mem, b));
            Assert.Equal(Neg(WasiErrno.Inval), w.ipc_shmdt64(_mem, b));
        }
        finally { Remove(w, Shm, id); }
    }
}

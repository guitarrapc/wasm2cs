using System.Runtime.InteropServices;

namespace Wasm2Cs.Wasi;

/// <summary>The kind of a System V IPC object, by the number <c>ipc_get</c> and <c>ipc_ctl</c> pass.</summary>
public enum WasiIpcKind
{
    /// <summary>A message queue (<c>msgget</c>, <c>msgctl</c>).</summary>
    MessageQueue = 0,
    /// <summary>A semaphore set (<c>semget</c>, <c>semctl</c>).</summary>
    SemaphoreSet = 1,
    /// <summary>A shared memory segment (<c>shmget</c>, <c>shmctl</c>).</summary>
    SharedMemory = 2,
}

/// <summary>
/// The System V IPC the guest's <c>msg*</c>, <c>sem*</c> and <c>shm*</c> calls reach
/// (<see cref="WasiConfig.Ipc"/>). Structures, commands and flags are Linux's for a 64-bit
/// process (<c>struct msqid64_ds</c> and the rest), which is what a memory64 guest passes; a
/// wasm32 guest gets only the calls that pass no structure. Each method returns
/// <see cref="WasiErrno.Success"/> or the errno the guest's call fails with.
/// </summary>
public unsafe interface IWasiIpc
{
    /// <summary><c>msgget</c>, <c>semget</c>, <c>shmget</c>: <paramref name="arg"/> is the number of semaphores of a set or the size of a segment.</summary>
    WasiErrno Get(WasiIpcKind kind, int key, ulong arg, int flags, out int id);

    /// <summary>
    /// <c>msgctl</c>, <c>semctl</c>, <c>shmctl</c>: the command <paramref name="cmd"/> on the
    /// object, <paramref name="num"/> the semaphore of a set, <paramref name="arg"/> the value of
    /// <c>SETVAL</c>. <paramref name="buf"/> is the guest's memory from the address it gave
    /// (empty for one past its end): the structure of <c>IPC_STAT</c>/<c>IPC_SET</c>, or the
    /// values of <c>GETALL</c>/<c>SETALL</c>. <paramref name="result"/> is what the call returns.
    /// </summary>
    WasiErrno Control(WasiIpcKind kind, int id, int num, int cmd, ulong arg, Span<byte> buf, out long result);

    /// <summary><c>semop</c>: the operations, a <c>struct sembuf</c> (6 bytes) each.</summary>
    WasiErrno Semop(int id, ReadOnlySpan<byte> ops);

    /// <summary><c>msgsnd</c>: the message's type (8 bytes), then its bytes.</summary>
    WasiErrno Msgsnd(int id, ReadOnlySpan<byte> msg, int flags);

    /// <summary><c>msgrcv</c>: a message of <paramref name="type"/> into <paramref name="msg"/> (its type, then room for its bytes); <paramref name="received"/> is the number of its bytes.</summary>
    WasiErrno Msgrcv(int id, Span<byte> msg, long type, int flags, out long received);

    /// <summary>
    /// <c>shmat</c>: attaches the segment over <paramref name="length"/> bytes of the guest's
    /// memory at <paramref name="at"/>, which starts at a page boundary of the host and covers
    /// the segment's whole pages; the guest then reads and writes the segment there.
    /// </summary>
    WasiErrno ShmAttach(int id, byte* at, ulong length, int flags);

    /// <summary><c>shmdt</c>: detaches what <see cref="ShmAttach"/> attached at <paramref name="at"/>; those bytes are the guest's memory again, all zero.</summary>
    WasiErrno ShmDetach(byte* at, ulong length);
}

/// <summary>Ready-made <see cref="IWasiIpc"/>.</summary>
public static class WasiIpc
{
    /// <summary>
    /// The System V IPC objects of the host, which the host's other processes share. Available
    /// on Linux x64 and arm64, whose structures are the guest's; elsewhere every call returns
    /// <see cref="WasiErrno.NotSup"/>. Segments are attached only over a memory the runtime maps
    /// (not on Windows).
    /// </summary>
    public static IWasiIpc Host { get; } = OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64
        ? new LinuxHostIpc()
        : new UnsupportedIpc();

    private sealed unsafe class UnsupportedIpc : IWasiIpc
    {
        public WasiErrno Get(WasiIpcKind kind, int key, ulong arg, int flags, out int id) { id = 0; return WasiErrno.NotSup; }
        public WasiErrno Control(WasiIpcKind kind, int id, int num, int cmd, ulong arg, Span<byte> buf, out long result) { result = 0; return WasiErrno.NotSup; }
        public WasiErrno Semop(int id, ReadOnlySpan<byte> ops) => WasiErrno.NotSup;
        public WasiErrno Msgsnd(int id, ReadOnlySpan<byte> msg, int flags) => WasiErrno.NotSup;
        public WasiErrno Msgrcv(int id, Span<byte> msg, long type, int flags, out long received) { received = 0; return WasiErrno.NotSup; }
        public WasiErrno ShmAttach(int id, byte* at, ulong length, int flags) => WasiErrno.NotSup;
        public WasiErrno ShmDetach(byte* at, ulong length) => WasiErrno.NotSup;
    }
}

/// <summary><see cref="WasiIpc.Host"/> on Linux x64 and arm64: libc's calls, the guest's structures passed as they are.</summary>
internal sealed unsafe class LinuxHostIpc : IWasiIpc
{
    private const int IPC_SET = 1, IPC_STAT = 2;
    private const int SEM_GETALL = 13, SEM_SETALL = 17;
    private const int SHM_REMAP = 0x4000;
    private const int PROT_READ = 1, PROT_WRITE = 2, MAP_PRIVATE = 0x02, MAP_FIXED = 0x10, MAP_ANONYMOUS = 0x20, MAP_NORESERVE = 0x4000;

    /// <summary>The size of the kernel's structure of the kind (msqid64_ds, semid64_ds, shmid64_ds).</summary>
    internal static int StructSize(WasiIpcKind kind) => kind switch
    {
        WasiIpcKind.MessageQueue => 120,
        WasiIpcKind.SemaphoreSet => 88,
        _ => 112,
    };

    private static WasiErrno Last() => LinuxAtFileSystem.Errno(Marshal.GetLastPInvokeError());

    public WasiErrno Get(WasiIpcKind kind, int key, ulong arg, int flags, out int id)
    {
        id = kind switch
        {
            WasiIpcKind.MessageQueue => msgget(key, flags),
            WasiIpcKind.SemaphoreSet => semget(key, (int)Math.Min(arg, int.MaxValue), flags),
            _ => shmget(key, (nuint)arg, flags),
        };
        return id < 0 ? Last() : WasiErrno.Success;
    }

    public WasiErrno Control(WasiIpcKind kind, int id, int num, int cmd, ulong arg, Span<byte> buf, out long result)
    {
        result = 0;
        bool structure = cmd is IPC_STAT or IPC_SET || kind == WasiIpcKind.SemaphoreSet && cmd is SEM_GETALL or SEM_SETALL;
        if (structure && cmd is IPC_STAT or IPC_SET && buf.Length < StructSize(kind)) return WasiErrno.Fault;
        fixed (byte* p = buf)
        {
            // Other commands that write a structure (IPC_INFO and the like) get the address too;
            // the kernel fails with EFAULT where the guest's memory ends.
            void* b = buf.IsEmpty ? null : p;
            long r = kind switch
            {
                WasiIpcKind.MessageQueue => msgctl(id, cmd, b),
                WasiIpcKind.SemaphoreSet => semctl(id, num, cmd, cmd == 16 ? (nint)arg : (nint)b),
                _ => shmctl(id, cmd, b),
            };
            if (r < 0) return Last();
            result = r;
        }
        return WasiErrno.Success;
    }

    public WasiErrno Semop(int id, ReadOnlySpan<byte> ops)
    {
        fixed (byte* p = ops) return semop(id, p, (nuint)(ops.Length / 6)) < 0 ? Last() : WasiErrno.Success;
    }

    public WasiErrno Msgsnd(int id, ReadOnlySpan<byte> msg, int flags)
    {
        fixed (byte* p = msg) return msgsnd(id, p, (nuint)(msg.Length - 8), flags) < 0 ? Last() : WasiErrno.Success;
    }

    public WasiErrno Msgrcv(int id, Span<byte> msg, long type, int flags, out long received)
    {
        fixed (byte* p = msg) received = msgrcv(id, p, (nuint)(msg.Length - 8), (nint)type, flags);
        if (received < 0) { received = 0; return Last(); }
        return WasiErrno.Success;
    }

    public WasiErrno ShmAttach(int id, byte* at, ulong length, int flags)
    {
        void* r = shmat(id, at, flags | SHM_REMAP);
        return r == (void*)-1 ? Last() : WasiErrno.Success;
    }

    public WasiErrno ShmDetach(byte* at, ulong length)
    {
        if (shmdt(at) < 0) return Last();
        // The guest's memory again: fresh zero pages where the segment was.
        void* r = mmap(at, (nuint)length, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_FIXED | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0);
        return r == (void*)-1 ? Last() : WasiErrno.Success;
    }

    [DllImport("libc", SetLastError = true)] private static extern int msgget(int key, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int semget(int key, int nsems, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int shmget(int key, nuint size, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int msgctl(int id, int cmd, void* buf);
    [DllImport("libc", SetLastError = true)] private static extern int semctl(int id, int num, int cmd, nint arg);
    [DllImport("libc", SetLastError = true)] private static extern int shmctl(int id, int cmd, void* buf);
    [DllImport("libc", SetLastError = true)] private static extern int semop(int id, void* ops, nuint nops);
    [DllImport("libc", SetLastError = true)] private static extern int msgsnd(int id, void* msg, nuint size, int flags);
    [DllImport("libc", SetLastError = true)] private static extern nint msgrcv(int id, void* msg, nuint size, nint type, int flags);
    [DllImport("libc", SetLastError = true)] private static extern void* shmat(int id, void* addr, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int shmdt(void* addr);
    [DllImport("libc", SetLastError = true)] private static extern void* mmap(void* addr, nuint length, int prot, int flags, int fd, nint offset);
}

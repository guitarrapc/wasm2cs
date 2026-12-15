using System.Buffers.Binary;
using System.Text;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasi;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>fcntl's record locks (<c>fd_lock</c>): an instance's locks, and those of the processes of its fork family.</summary>
public sealed unsafe class WasiRecordLockTests : IDisposable
{
    private const int Get = 0, Set = 1, Wait = 2, Read = 0, Write = 1, Unlock = 2;

    private readonly LinearMemory _mem = new(1);
    private readonly LinearMemory _childMem = new(1);

    public void Dispose()
    {
        _mem.Dispose();
        _childMem.Dispose();
    }

    private static int Neg(WasiErrno e) => -(int)e;

    /// <summary>Writes the lock record at 512 of <paramref name="m"/> and calls fd_lock.</summary>
    private static int Lock(WasiPreview1 w, LinearMemory m, int fd, int cmd, int type, long start, long len, int whence = 0)
    {
        var b = new Span<byte>(m.Base + 512, 32);
        b.Clear();
        BinaryPrimitives.WriteInt32LittleEndian(b, type);
        BinaryPrimitives.WriteInt32LittleEndian(b[4..], whence);
        BinaryPrimitives.WriteInt64LittleEndian(b[8..], start);
        BinaryPrimitives.WriteInt64LittleEndian(b[16..], len);
        return w.fd_lock(m, fd, cmd, 512);
    }

    private static (int Type, long Start, long Len, int Pid) Record(LinearMemory m)
    {
        var b = new ReadOnlySpan<byte>(m.Base + 512, 32);
        return (BinaryPrimitives.ReadInt32LittleEndian(b), BinaryPrimitives.ReadInt64LittleEndian(b[8..]), BinaryPrimitives.ReadInt64LittleEndian(b[16..]), BinaryPrimitives.ReadInt32LittleEndian(b[24..]));
    }

    private (WasiPreview1 W, int Fd) Open(bool fork = true)
    {
        var fs = new MemoryFileSystem();
        fs.AddFile("f", new byte[100]);
        var w = new WasiPreview1(new WasiConfig { Preopens = [new("/", fs)], AllowFork = fork, Identity = new WasiIdentity(Pid: 10) });
        "f"u8.CopyTo(new Span<byte>(_mem.Base, 1));
        Assert.Equal(0, w.path_open(_mem, 3, 0, 0, 1, 0, 2 | 64 /* read, write */, 0, 0, 100));
        return (w, (int)BinaryPrimitives.ReadUInt32LittleEndian(new Span<byte>(_mem.Base + 100, 4)));
    }

    /// <summary>Forks <paramref name="w"/>, runs <paramref name="child"/> as the child, and waits for its result.</summary>
    private static T InChild<T>(WasiPreview1 w, LinearMemory parentMem, Func<WasiPreview1, T> child)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Equal(0, w.Fork(parentMem, 0, c => () =>
        {
            try { result.SetResult(child(c)); }
            catch (Exception e) { result.SetException(e); }
            return 0;
        }));
        Assert.True(result.Task.Wait(TimeSpan.FromSeconds(10)));
        return result.Task.Result;
    }

    [Fact]
    public void AnInstanceReplacesAndSplitsItsOwnLocks()
    {
        var (w, fd) = Open(fork: false);
        using var _ = w;
        Assert.Equal(0, Lock(w, _mem, fd, Set, Write, 0, 0)); // the whole file
        Assert.Equal(0, Lock(w, _mem, fd, Set, Read, 10, 10)); // its own: replaced in part
        Assert.Equal(0, Lock(w, _mem, fd, Set, Unlock, 0, 0));
        Assert.Equal(0, Lock(w, _mem, fd, Get, Write, 0, 0));
        Assert.Equal(Unlock, Record(_mem).Type); // its own locks are never in its way
        Assert.Equal(Neg(WasiErrno.Inval), Lock(w, _mem, fd, Get, Unlock, 0, 0));
        Assert.Equal(Neg(WasiErrno.Inval), Lock(w, _mem, fd, Set, Read, -1, 5));
        Assert.Equal(Neg(WasiErrno.Inval), Lock(w, _mem, 0, Set, Read, 0, 0)); // stdin is no file
        Assert.Equal(Neg(WasiErrno.Badf), Lock(w, _mem, 99, Set, Read, 0, 0));
    }

    [Fact]
    public void ProcessesOfAForkFamilyExcludeEachOther()
    {
        var (w, fd) = Open();
        using var _ = w;
        Assert.Equal(0, Lock(w, _mem, fd, Set, Write, 0, 10));
        Assert.Equal(0, Lock(w, _mem, fd, Set, Read, 50, 0)); // 50 to the end
        var (blocked, got, other, readOk, tail) = InChild(w, _mem, c =>
        (
            Lock(c, _childMem, fd, Set, Read, 5, 1),
            Lock(c, _childMem, fd, Get, Write, 5, 100) == 0 ? Record(_childMem) : default,
            Lock(c, _childMem, fd, Set, Write, 10, 10),
            Lock(c, _childMem, fd, Set, Read, 60, 5), // read with read
            Lock(c, _childMem, fd, Set, Write, 60, 5)
        ));
        Assert.Equal(Neg(WasiErrno.Again), blocked);
        Assert.Equal((Write, 0L, 10L, 10), got);
        Assert.Equal(0, other);
        Assert.Equal(0, readOk);
        Assert.Equal(Neg(WasiErrno.Again), tail);
        // The child ended: its locks went with it.
        Assert.Equal(0, Lock(w, _mem, fd, Set, Write, 10, 10));
    }

    [Fact]
    public void AWaitEndsWhenTheLockIsLetGo()
    {
        var (w, fd) = Open();
        using var _ = w;
        Assert.Equal(0, Lock(w, _mem, fd, Set, Write, 0, 0));
        var waiting = new ManualResetEventSlim();
        var child = Task.Run(() => InChild(w, _mem, c =>
        {
            waiting.Set();
            return Lock(c, _childMem, fd, Wait, Write, 0, 1);
        }));
        Assert.True(waiting.Wait(TimeSpan.FromSeconds(10)));
        Thread.Sleep(100);
        Assert.False(child.IsCompleted);
        Assert.Equal(0, w.fd_close(_mem, fd)); // closing a descriptor of the file lets go of its locks
        Assert.True(child.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, child.Result);
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int Fcntl(int fd, int cmd, void* arg);

    /// <summary>An open file description's lock (F_OFD_SETLK, or F_OFD_GETLK with <paramref name="get"/>) of another "process": OFD locks of two descriptions conflict.</summary>
    private static (int Result, short Type, int Pid) Ofd(Microsoft.Win32.SafeHandles.SafeFileHandle h, bool get, short type, long start, long len)
    {
        var b = stackalloc byte[32];
        new Span<byte>(b, 32).Clear();
        *(short*)b = type;
        *(long*)(b + 8) = start;
        *(long*)(b + 16) = len;
        int r = Fcntl((int)h.DangerousGetHandle(), get ? 36 : 37, b);
        return (r, *(short*)b, *(int*)(b + 24));
    }

    [Fact]
    public void LocksOfAHostFileExcludeOtherProcessesOfTheHost()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllBytes(Path.Combine(dir.FullName, "f"), new byte[100]);
            using var w = new WasiPreview1(new WasiConfig { Preopens = [new("/", new HostFileSystem(dir.FullName))], AllowFork = true, Identity = new WasiIdentity(Pid: 10) });
            "f"u8.CopyTo(new Span<byte>(_mem.Base, 1));
            Assert.Equal(0, w.path_open(_mem, 3, 0, 0, 1, 0, 2 | 64, 0, 0, 100));
            int fd = (int)BinaryPrimitives.ReadUInt32LittleEndian(new Span<byte>(_mem.Base + 100, 4));
            using var other = File.OpenHandle(Path.Combine(dir.FullName, "f"), FileMode.Open, FileAccess.ReadWrite);

            Assert.Equal(0, Lock(w, _mem, fd, Set, Write, 0, 10));
            Assert.Equal((short)Write, Ofd(other, get: true, Write, 5, 1).Type);
            Assert.NotEqual(0, Ofd(other, get: false, Read, 5, 1).Result);
            Assert.Equal(0, Ofd(other, get: false, Write, 10, 5).Result); // past the guest's lock

            // The guest is kept out by the other's lock, and F_GETLK tells of it.
            Assert.Equal(Neg(WasiErrno.Again), Lock(w, _mem, fd, Set, Read, 12, 1));
            Assert.Equal(0, Lock(w, _mem, fd, Get, Write, 0, 0));
            Assert.Equal((Write, 10L, 5L, -1), Record(_mem));
            var waiter = Task.Run(() => Lock(w, _mem, fd, Wait, Write, 12, 1));
            Thread.Sleep(100);
            Assert.False(waiter.IsCompleted);
            Assert.Equal(0, Ofd(other, get: false, Unlock, 10, 5).Result);
            Assert.True(waiter.Wait(TimeSpan.FromSeconds(10)));
            Assert.Equal(0, waiter.Result);

            // A downgrade and an unlock reach the host.
            Assert.Equal(0, Lock(w, _mem, fd, Set, Read, 0, 10));
            Assert.Equal(0, Ofd(other, get: false, Read, 0, 10).Result);
            Assert.Equal(0, Ofd(other, get: false, Unlock, 0, 10).Result);
            Assert.Equal(0, Lock(w, _mem, fd, Set, Unlock, 0, 0));
            Assert.Equal(0, Ofd(other, get: false, Write, 0, 0).Result);
            Assert.Equal(0, Ofd(other, get: false, Unlock, 0, 0).Result);

            // The host holds the strongest lock of the family: the parent's read goes, the
            // child's stays until the child ends.
            Assert.Equal(0, Lock(w, _mem, fd, Set, Read, 0, 10));
            var (childRead, hostWrite) = InChild(w, _mem, c =>
            {
                var r = Lock(c, _childMem, fd, Set, Read, 0, 10);
                Assert.Equal(0, Lock(w, _mem, fd, Set, Unlock, 0, 0));
                return (r, Ofd(other, get: false, Write, 0, 10).Result);
            });
            Assert.Equal(0, childRead);
            Assert.NotEqual(0, hostWrite);
            // The child's end (after its result) lets go of its locks.
            var until = DateTime.UtcNow.AddSeconds(10);
            while (Ofd(other, get: false, Write, 0, 10).Result != 0 && DateTime.UtcNow < until) Thread.Sleep(10);
            Assert.Equal(0, Ofd(other, get: false, Write, 0, 10).Result);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }
}

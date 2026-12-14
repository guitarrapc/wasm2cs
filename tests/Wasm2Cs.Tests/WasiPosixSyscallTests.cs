using System.Buffers.Binary;
using System.Text;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasi;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary><c>sys_syscall</c> of the POSIX extension, with <see cref="WasiSyscalls.Host"/> on Linux.</summary>
public sealed unsafe class WasiPosixSyscallTests : IDisposable
{
    // Linux ABI (asm-generic) numbers.
    private const long Close = 57, Uname = 160, Getpid = 172, Getrandom = 278, ClockGettime = 113;

    private readonly LinearMemory _mem = new(1);

    public void Dispose() => _mem.Dispose();

    private static int Neg(WasiErrno e) => -(int)e;
    private Span<byte> Mem(int addr, int len) => new(_mem.Base + addr, len);
    private long I64(int addr) => BinaryPrimitives.ReadInt64LittleEndian(Mem(addr, 8));

    /// <summary>Puts the arguments at 0 and calls; the result goes to 64.</summary>
    private int Call(WasiPreview1 w, long number, int ptrs, params long[] args)
    {
        for (int i = 0; i < args.Length; i++) BinaryPrimitives.WriteInt64LittleEndian(Mem(i * 8, 8), args[i]);
        return w.sys_syscall(_mem, number, 0, args.Length, ptrs, 64);
    }

    private WasiSyscall Forked(long number, uint ptrs, params ulong[] args)
    {
        var a = new ulong[6];
        args.CopyTo(a, 0);
        return new WasiSyscall(number, a) { Pointers = ptrs, MemoryBase = _mem.Base, MemorySize = _mem.Size, Forked = true };
    }

    [Fact]
    public void WithoutSyscallsTheCallIsNotProvided()
    {
        using var w = new WasiPreview1();
        Assert.Equal(Neg(WasiErrno.NoSys), Call(w, Getpid, 0));
    }

    [Fact]
    public void HostCalls()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var w = new WasiPreview1(new WasiConfig { Syscalls = WasiSyscalls.Host });
        Assert.Equal(Neg(WasiErrno.Inval), w.sys_syscall(_mem, Getpid, 0, 7, 0, 64));
        Assert.Equal(0, Call(w, Getpid, 0));
        Assert.Equal(Environment.ProcessId, I64(64));
        Assert.Equal(0, Call(w, Uname, 1, 1024));
        Assert.Equal("Linux", Encoding.ASCII.GetString(Mem(1024, 5)));
        Assert.Equal(0, Call(w, Getrandom, 1, 2048, 32, 0));
        Assert.Equal(32, I64(64));
        Assert.Equal(Neg(WasiErrno.Badf), Call(w, Close, 0, -1));
        Assert.Equal(Neg(WasiErrno.Fault), Call(w, Uname, 1, 1L << 40));
        Assert.Equal(Neg(WasiErrno.NoSys), Call(w, 250, 0)); // an architecture's own number
    }

    [Fact]
    public void AForkedGuestGetsOnlyCallsThatNeedNoProcessState()
    {
        if (!OperatingSystem.IsLinux()) return;
        var host = WasiSyscalls.Host;
        Assert.Equal(WasiSyscalls.NotMade, host.Syscall(Forked(Getpid, 0), out _));
        Assert.Equal(WasiSyscalls.NotMade, host.Syscall(Forked(ClockGettime, 2, 2, 100), out _)); // CPU-time clock
        Assert.Equal(WasiErrno.Success, host.Syscall(Forked(ClockGettime, 2, 1, 100), out _));
        Assert.Equal(WasiErrno.Success, host.Syscall(Forked(Uname, 1, 1024), out _));
        Assert.Equal(WasiErrno.Inval, host.Syscall(Forked(Uname, 0, 1024), out _)); // a pointer not marked as one
        Assert.Equal(WasiErrno.Fault, host.Syscall(Forked(Getrandom, 1, 65530, 64), out _));
    }
}

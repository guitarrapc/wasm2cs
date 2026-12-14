using System.Buffers.Binary;
using System.Text;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasi;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>The requests of a terminal (<c>fd_ioctl</c>) made of the host's pseudo-terminals, on Linux.</summary>
public sealed unsafe class WasiTerminalTests : IDisposable
{
    private const int TCGETS = 0x5401, TIOCGWINSZ = 0x5413, TIOCSWINSZ = 0x5414, TIOCGPGRP = 0x540f, TIOCNOTTY = 0x5422;
    private const int TIOCGPTN = unchecked((int)0x80045430), TIOCSPTLCK = 0x40045431;

    private readonly LinearMemory _mem = new(1);

    public void Dispose() => _mem.Dispose();

    private static int Neg(WasiErrno e) => -(int)e;
    private Span<byte> Mem(int addr, int len) => new(_mem.Base + addr, len);

    private int Open(WasiPreview1 w, string path, int dirfd = 3)
    {
        var b = Encoding.UTF8.GetBytes(path);
        b.CopyTo(Mem(0, b.Length));
        int r = w.path_open(_mem, dirfd, 0, 0, b.Length, 0, 2 | 64 /* read, write */, 0, 0, 100);
        Assert.Equal(0, r);
        return BinaryPrimitives.ReadInt32LittleEndian(Mem(100, 4));
    }

    [Fact]
    public void PseudoTerminalOfAHostDirectory()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/dev/ptmx")) return;
        using var w = new WasiPreview1(new WasiConfig { Preopens = [new("/dev", new HostFileSystem("/dev"))] });
        int master = Open(w, "ptmx");

        // posix_openpt, unlockpt, ptsname.
        BinaryPrimitives.WriteInt32LittleEndian(Mem(200, 4), 0);
        Assert.Equal(0, w.fd_ioctl(_mem, master, TIOCSPTLCK, 200));
        Assert.Equal(0, w.fd_ioctl(_mem, master, TIOCGPTN, 200));
        int n = BinaryPrimitives.ReadInt32LittleEndian(Mem(200, 4));
        int slave = Open(w, $"pts/{n}");

        Assert.Equal(0, w.fd_ioctl(_mem, slave, TCGETS, 300));
        Assert.Equal(0, w.fd_fdstat_get(_mem, slave, 500));
        Assert.Equal((byte)WasiFileType.CharacterDevice, Mem(500, 1)[0]);
        Assert.Equal(0UL, BinaryPrimitives.ReadUInt64LittleEndian(Mem(508, 8)) & ((1UL << 2) | (1UL << 5)));
        // The guest writes to the terminal, and reads what the master writes.
        "hi\n"u8.CopyTo(Mem(600, 3));
        BinaryPrimitives.WriteInt32LittleEndian(Mem(700, 4), 600);
        BinaryPrimitives.WriteInt32LittleEndian(Mem(704, 4), 3);
        Assert.Equal(0, w.fd_write(_mem, slave, 700, 1, 720));
        Assert.Equal(3, BinaryPrimitives.ReadInt32LittleEndian(Mem(720, 4)));
        Assert.NotEqual(0u, BinaryPrimitives.ReadUInt32LittleEndian(Mem(300 + 8, 4))); // c_cflag

        BinaryPrimitives.WriteUInt16LittleEndian(Mem(400, 2), 24);
        BinaryPrimitives.WriteUInt16LittleEndian(Mem(402, 2), 80);
        Assert.Equal(0, w.fd_ioctl(_mem, master, TIOCSWINSZ, 400));
        Mem(400, 8).Clear();
        Assert.Equal(0, w.fd_ioctl(_mem, slave, TIOCGWINSZ, 400));
        Assert.Equal(24, BinaryPrimitives.ReadUInt16LittleEndian(Mem(400, 2)));
        Assert.Equal(80, BinaryPrimitives.ReadUInt16LittleEndian(Mem(402, 2)));

        Assert.Equal(Neg(WasiErrno.Fault), w.fd_ioctl(_mem, slave, TCGETS, 65536 - 4));
        Assert.Equal(Neg(WasiErrno.NoTty), w.fd_ioctl(_mem, slave, TIOCGPGRP, 200));
        Assert.Equal(Neg(WasiErrno.NoSys), w.fd_ioctl(_mem, slave, TIOCNOTTY, 0));
        Assert.Equal(Neg(WasiErrno.NoTty), w.fd_ioctl(_mem, slave, 0x1234, 0));
        Assert.Equal(Neg(WasiErrno.Badf), w.fd_ioctl(_mem, 99, TCGETS, 300));
        // A directory, and a file that is no terminal.
        Assert.Equal(Neg(WasiErrno.NoTty), w.fd_ioctl(_mem, 3, TCGETS, 300));
        int nul = Open(w, "null");
        Assert.Equal(Neg(WasiErrno.NoTty), w.fd_ioctl(_mem, nul, TCGETS, 300));
    }

    [Fact]
    public void AFileStreamThatIsATerminal()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/dev/ptmx")) return;
        using var w0 = new WasiPreview1(new WasiConfig { Preopens = [new("/dev", new HostFileSystem("/dev"))] });
        int master = Open(w0, "ptmx");
        BinaryPrimitives.WriteInt32LittleEndian(Mem(200, 4), 0);
        Assert.Equal(0, w0.fd_ioctl(_mem, master, TIOCSPTLCK, 200));
        Assert.Equal(0, w0.fd_ioctl(_mem, master, TIOCGPTN, 200));
        int n = BinaryPrimitives.ReadInt32LittleEndian(Mem(200, 4));

        using var tty = new FileStream($"/dev/pts/{n}", FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 0);
        using var w = new WasiPreview1(new WasiConfig { Stdout = tty, Stderr = new MemoryStream() });
        Assert.Equal(0, w.fd_ioctl(_mem, 1, TCGETS, 300));
        // wasi-libc's isatty: a character device without the rights of seeking.
        Assert.Equal(0, w.fd_fdstat_get(_mem, 1, 500));
        Assert.Equal((byte)WasiFileType.CharacterDevice, Mem(500, 1)[0]);
        Assert.Equal(0UL, BinaryPrimitives.ReadUInt64LittleEndian(Mem(508, 8)) & ((1UL << 2) | (1UL << 5)));
        Assert.Equal(0, w.fd_fdstat_get(_mem, 2, 500));
        Assert.NotEqual(0UL, BinaryPrimitives.ReadUInt64LittleEndian(Mem(508, 8)) & ((1UL << 2) | (1UL << 5)));
        Assert.Equal(Neg(WasiErrno.NoTty), w.fd_ioctl(_mem, 2, TCGETS, 300));
        Assert.Equal(Neg(WasiErrno.NoTty), w.fd_ioctl(_mem, 0, TCGETS, 300));
    }
}

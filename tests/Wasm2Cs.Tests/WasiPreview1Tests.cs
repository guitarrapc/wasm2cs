using System.Buffers.Binary;
using System.Text;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasi;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary><see cref="WasiPreview1"/> called as a translated module calls it, on a memory of its own.</summary>
public sealed unsafe class WasiPreview1Tests : IDisposable
{
    private readonly LinearMemory _mem = new(1);
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        _mem.Dispose();
        foreach (var d in _tempDirs) Directory.Delete(d, recursive: true);
    }

    private const int Ok = 0;
    private static int E(WasiErrno e) => (int)e;

    private Span<byte> Mem(int addr, int len) => new(_mem.Base + addr, len);
    private uint U32(int addr) => BinaryPrimitives.ReadUInt32LittleEndian(Mem(addr, 4));
    private ulong U64(int addr) => BinaryPrimitives.ReadUInt64LittleEndian(Mem(addr, 8));
    private void PutU32(int addr, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(Mem(addr, 4), v);

    /// <summary>Puts a string at <paramref name="addr"/> and returns its length.</summary>
    private int Str(int addr, string s)
    {
        var b = Encoding.UTF8.GetBytes(s);
        b.CopyTo(Mem(addr, b.Length));
        return b.Length;
    }

    private string ReadStr(int addr, int len) => Encoding.UTF8.GetString(Mem(addr, len));

    private const ulong RightsRead = 1UL << 1, RightsWrite = 1UL << 6;
    private const int OCreat = 1, ODirectory = 2, OExcl = 4, OTrunc = 8;

    private int Open(WasiPreview1 w, int dirfd, string path, int oflags = 0, ulong rights = RightsRead | RightsWrite, int dirflags = 1, int fdflags = 0)
    {
        int len = Str(1000, path);
        int r = w.path_open(_mem, dirfd, dirflags, 1000, len, oflags, (long)rights, (long)WasiPreview1.RightsAll, fdflags, 2000);
        return r == Ok ? (int)U32(2000) : -r;
    }

    private int Write(WasiPreview1 w, int fd, string text)
    {
        int len = Str(4096, text);
        PutU32(3000, 4096);
        PutU32(3004, (uint)len);
        int r = w.fd_write(_mem, fd, 3000, 1, 3008);
        Assert.Equal(Ok, r);
        return (int)U32(3008);
    }

    private string Read(WasiPreview1 w, int fd, int max = 256)
    {
        PutU32(3000, 8192);
        PutU32(3004, (uint)max);
        Assert.Equal(Ok, w.fd_read(_mem, fd, 3000, 1, 3008));
        return ReadStr(8192, (int)U32(3008));
    }

    private string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "wasm2cs-wasi-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        _tempDirs.Add(d);
        return d;
    }

    [Fact]
    public void DefaultGivesNothing()
    {
        using var w = new WasiPreview1();
        Assert.Equal(Ok, w.args_sizes_get(_mem, 0, 4));
        Assert.Equal(0u, U32(0));
        Assert.Equal(0u, U32(4));
        Assert.Equal(Ok, w.environ_sizes_get(_mem, 0, 4));
        Assert.Equal(0u, U32(0));
        // No preopened directory: fd 3 is not open.
        Assert.Equal(E(WasiErrno.Badf), w.fd_prestat_get(_mem, 3, 0));
        // stdin is at its end, stdout discards.
        Assert.Equal("", Read(w, 0));
        Assert.Equal(5, Write(w, 1, "hello"));
        Assert.Equal(E(WasiErrno.Badf), w.fd_write(_mem, 0, 3000, 1, 3008));
        // Sockets: there are none.
        Assert.Equal(E(WasiErrno.NotSock), w.sock_shutdown(_mem, 1, 0));
        Assert.Equal(E(WasiErrno.Badf), w.sock_accept(_mem, 9, 0, 0));
    }

    [Fact]
    public void ArgsAndEnvironment()
    {
        using var w = new WasiPreview1(new WasiConfig { Args = ["prog", "äb"], Environment = ["A=1", "HOME=/"] });
        Assert.Equal(Ok, w.args_sizes_get(_mem, 0, 4));
        Assert.Equal(2u, U32(0));
        Assert.Equal((uint)("prog\0äb\0".Length + 1), U32(4)); // ä is two bytes
        Assert.Equal(Ok, w.args_get(_mem, 100, 200));
        Assert.Equal(200u, U32(100));
        Assert.Equal(205u, U32(104));
        Assert.Equal("prog\0äb\0", ReadStr(200, 9));
        Assert.Equal(Ok, w.environ_get(_mem, 100, 200));
        Assert.Equal("A=1\0HOME=/\0", ReadStr(200, 11));
        // A pointer past the memory is a fault.
        Assert.Equal(E(WasiErrno.Fault), w.args_get(_mem, 65535, 200));
    }

    [Fact]
    public void ClocksRandomAndExit()
    {
        using var w = new WasiPreview1(new WasiConfig { Random = new Random(1) });
        Assert.Equal(Ok, w.clock_time_get(_mem, 0, 0, 0));
        var now = (ulong)(DateTimeOffset.UtcNow - DateTimeOffset.UnixEpoch).Ticks * 100;
        Assert.InRange(U64(0), now - 60_000_000_000UL, now + 1_000_000_000UL);
        Assert.Equal(Ok, w.clock_time_get(_mem, 1, 0, 0));
        Assert.Equal(E(WasiErrno.Inval), w.clock_time_get(_mem, 9, 0, 0));
        Assert.Equal(Ok, w.clock_res_get(_mem, 1, 0));
        Assert.Equal(Ok, w.random_get(_mem, 0, 16));
        var expected = new byte[16];
        new Random(1).NextBytes(expected);
        Assert.Equal(expected, Mem(0, 16).ToArray());
        Assert.Equal(Ok, w.sched_yield(_mem));
        Assert.Equal(E(WasiErrno.NoSys), w.proc_raise(_mem, 6));
        Assert.Equal(42, w.Run(() => w.proc_exit(_mem, 42)));
        Assert.Equal(0, w.Run(() => { }));
    }

    [Fact]
    public void PollWaitsForTheClock()
    {
        using var w = new WasiPreview1();
        // One relative clock subscription of 1 ms, userdata 77.
        Mem(0, 48).Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(Mem(0, 8), 77);
        Mem(8, 1)[0] = 0;
        PutU32(16, 1);
        BinaryPrimitives.WriteUInt64LittleEndian(Mem(24, 8), 1_000_000);
        var t0 = DateTime.UtcNow;
        Assert.Equal(Ok, w.poll_oneoff(_mem, 0, 100, 1, 200));
        Assert.True(DateTime.UtcNow - t0 >= TimeSpan.FromMilliseconds(1) - TimeSpan.FromMilliseconds(0.5));
        Assert.Equal(1u, U32(200));
        Assert.Equal(77UL, U64(100));
        Assert.Equal(0, Mem(110, 1)[0]); // clock event

        // A clock and a write on stdout: the write is ready, no wait.
        BinaryPrimitives.WriteUInt64LittleEndian(Mem(24, 8), 60_000_000_000);
        Mem(48, 48).Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(Mem(48, 8), 5);
        Mem(56, 1)[0] = 2;
        PutU32(64, 1);
        t0 = DateTime.UtcNow;
        Assert.Equal(Ok, w.poll_oneoff(_mem, 0, 100, 2, 200));
        Assert.True(DateTime.UtcNow - t0 < TimeSpan.FromSeconds(10));
        Assert.Equal(1u, U32(200));
        Assert.Equal(5UL, U64(100));
        Assert.Equal(E(WasiErrno.Inval), w.poll_oneoff(_mem, 0, 100, 0, 200));
    }

    [Fact]
    public void Stdio()
    {
        var stdout = new MemoryStream();
        var stderr = new MemoryStream();
        using var w = new WasiPreview1(new WasiConfig { Stdin = new MemoryStream("input"u8.ToArray()), Stdout = stdout, Stderr = stderr });
        Assert.Equal("input", Read(w, 0));
        Assert.Equal("", Read(w, 0));
        Write(w, 1, "out");
        Write(w, 2, "err");
        Assert.Equal("out", Encoding.UTF8.GetString(stdout.ToArray()));
        Assert.Equal("err", Encoding.UTF8.GetString(stderr.ToArray()));
        Assert.Equal(Ok, w.fd_fdstat_get(_mem, 1, 0));
        Assert.Equal((byte)WasiFileType.CharacterDevice, Mem(0, 1)[0]);
        Assert.Equal(E(WasiErrno.Spipe), w.fd_seek(_mem, 1, 0, 0, 0));
    }

    [Fact]
    public void Preopens()
    {
        using var w = new WasiPreview1(new WasiConfig { Preopens = [new("/data", new MemoryFileSystem()), new("/tmp", new MemoryFileSystem())] });
        Assert.Equal(Ok, w.fd_prestat_get(_mem, 3, 0));
        Assert.Equal(0, Mem(0, 1)[0]);
        Assert.Equal(5u, U32(4));
        Assert.Equal(Ok, w.fd_prestat_dir_name(_mem, 3, 100, 5));
        Assert.Equal("/data", ReadStr(100, 5));
        Assert.Equal(E(WasiErrno.NameTooLong), w.fd_prestat_dir_name(_mem, 3, 100, 2));
        Assert.Equal(Ok, w.fd_prestat_get(_mem, 4, 0));
        Assert.Equal(E(WasiErrno.Badf), w.fd_prestat_get(_mem, 5, 0));
        Assert.Equal(Ok, w.fd_fdstat_get(_mem, 3, 0));
        Assert.Equal((byte)WasiFileType.Directory, Mem(0, 1)[0]);
    }

    public static TheoryData<string> FileSystems => ["memory", "host"];

    private IWasiFileSystem MakeFs(string kind) => kind == "memory" ? new MemoryFileSystem() : new HostFileSystem(TempDir());

    [Theory]
    [MemberData(nameof(FileSystems))]
    public void FilesReadWriteSeek(string kind)
    {
        using var w = new WasiPreview1(new WasiConfig { Preopens = [new("/", MakeFs(kind))] });
        Assert.Equal(-E(WasiErrno.NoEnt), Open(w, 3, "a.txt"));
        int fd = Open(w, 3, "a.txt", OCreat | OTrunc);
        Assert.Equal(4, fd);
        Assert.Equal(11, Write(w, fd, "hello world"));
        Assert.Equal(Ok, w.fd_tell(_mem, fd, 0));
        Assert.Equal(11UL, U64(0));
        Assert.Equal(Ok, w.fd_seek(_mem, fd, 6, 0, 0));
        Assert.Equal("world", Read(w, fd));
        Assert.Equal(Ok, w.fd_seek(_mem, fd, -5, 2, 0));
        Assert.Equal(6UL, U64(0));
        Assert.Equal(E(WasiErrno.Inval), w.fd_seek(_mem, fd, -100, 1, 0));

        // pread and pwrite leave the position alone.
        PutU32(3000, 8192);
        PutU32(3004, 5);
        Assert.Equal(Ok, w.fd_pread(_mem, fd, 3000, 1, 0, 3008));
        Assert.Equal("hello", ReadStr(8192, (int)U32(3008)));
        Str(4096, "HELLO");
        PutU32(3000, 4096);
        Assert.Equal(Ok, w.fd_pwrite(_mem, fd, 3000, 1, 0, 3008));
        Assert.Equal(Ok, w.fd_tell(_mem, fd, 0));
        Assert.Equal(6UL, U64(0));

        Assert.Equal(Ok, w.fd_filestat_get(_mem, fd, 0));
        Assert.Equal((byte)WasiFileType.RegularFile, Mem(16, 1)[0]);
        Assert.Equal(11UL, U64(32));
        Assert.Equal(Ok, w.fd_filestat_set_size(_mem, fd, 5));
        Assert.Equal(Ok, w.fd_close(_mem, fd));
        Assert.Equal(E(WasiErrno.Badf), w.fd_close(_mem, fd));

        // Append, exclusive create, and a read-only descriptor.
        fd = Open(w, 3, "a.txt", 0, RightsWrite, fdflags: 1);
        Write(w, fd, "!");
        Assert.Equal(Ok, w.fd_close(_mem, fd));
        Assert.Equal(-E(WasiErrno.Exist), Open(w, 3, "a.txt", OCreat | OExcl));
        fd = Open(w, 3, "a.txt", 0, RightsRead);
        Assert.Equal("HELLO!", Read(w, fd));
        Assert.Equal(E(WasiErrno.Badf), w.fd_write(_mem, fd, 3000, 1, 3008));
        Assert.Equal(Ok, w.fd_close(_mem, fd));

        // path_filestat_get
        int len = Str(1000, "a.txt");
        Assert.Equal(Ok, w.path_filestat_get(_mem, 3, 1, 1000, len, 0));
        Assert.Equal(6UL, U64(32));
    }

    [Theory]
    [MemberData(nameof(FileSystems))]
    public void Directories(string kind)
    {
        using var w = new WasiPreview1(new WasiConfig { Preopens = [new("/", MakeFs(kind))] });
        int len = Str(1000, "d");
        Assert.Equal(Ok, w.path_create_directory(_mem, 3, 1000, len));
        Assert.Equal(E(WasiErrno.Exist), w.path_create_directory(_mem, 3, 1000, len));
        Assert.Equal(Ok, w.fd_close(_mem, Open(w, 3, "d/x", OCreat, RightsWrite)));
        Assert.Equal(Ok, w.fd_close(_mem, Open(w, 3, "d/y", OCreat, RightsWrite)));
        Assert.Equal(-E(WasiErrno.IsDir), Open(w, 3, "d", 0, RightsWrite));
        Assert.Equal(-E(WasiErrno.NotDir), Open(w, 3, "d/x", ODirectory, RightsRead));
        Assert.Equal(-E(WasiErrno.NotDir), Open(w, 3, "d/x/", 0, RightsRead));

        int dfd = Open(w, 3, "d", ODirectory, RightsRead);
        Assert.True(dfd > 3);
        Assert.Equal(Ok, w.fd_readdir(_mem, dfd, 10000, 4096, 0, 0));
        var names = ReadDir(10000, (int)U32(0));
        Assert.Equal([".", "..", "x", "y"], names.Select(n => n.Name));
        Assert.Equal((byte)WasiFileType.RegularFile, names[2].Type);
        // From a cookie, and into a buffer that cuts the last entry.
        Assert.Equal(Ok, w.fd_readdir(_mem, dfd, 10000, 4096, 3, 0));
        Assert.Equal(["y"], ReadDir(10000, (int)U32(0)).Select(n => n.Name));
        Assert.Equal(Ok, w.fd_readdir(_mem, dfd, 10000, 30, 0, 0));
        Assert.Equal(30u, U32(0));

        // Paths relative to an opened directory.
        Assert.Equal(Ok, w.fd_close(_mem, Open(w, dfd, "../top", OCreat, RightsWrite)));
        Assert.Equal(-E(WasiErrno.NotCapable), Open(w, dfd, "../../etc/passwd", 0, RightsRead));
        Assert.Equal(-E(WasiErrno.NotCapable), Open(w, 3, "/etc/passwd", 0, RightsRead));

        len = Str(1000, "d");
        Assert.Equal(E(WasiErrno.NotEmpty), w.path_remove_directory(_mem, 3, 1000, len));
        int l1 = Str(1000, "d/x"), l2 = Str(1100, "d/z");
        Assert.Equal(Ok, w.path_rename(_mem, 3, 1000, l1, 3, 1100, l2));
        Assert.Equal(-E(WasiErrno.NoEnt), Open(w, 3, "d/x", 0, RightsRead));
        Assert.Equal(E(WasiErrno.IsDir), w.path_unlink_file(_mem, 3, 1000, Str(1000, "d")));
        Assert.Equal(Ok, w.path_unlink_file(_mem, 3, 1000, Str(1000, "d/z")));
        Assert.Equal(Ok, w.path_unlink_file(_mem, 3, 1000, Str(1000, "d/y")));
        Assert.Equal(Ok, w.fd_close(_mem, dfd));
        Assert.Equal(Ok, w.path_remove_directory(_mem, 3, 1000, Str(1000, "d")));
        Assert.Equal(E(WasiErrno.NotCapable), w.path_remove_directory(_mem, 3, 1000, Str(1000, "..")));
    }

    [Theory]
    [MemberData(nameof(FileSystems))]
    public void SymbolicLinks(string kind)
    {
        if (kind == "host" && OperatingSystem.IsWindows()) return; // needs a privilege there
        using var w = new WasiPreview1(new WasiConfig { Preopens = [new("/", MakeFs(kind))] });
        Assert.Equal(Ok, w.path_create_directory(_mem, 3, 1000, Str(1000, "sub")));
        int fd = Open(w, 3, "sub/f", OCreat, RightsWrite);
        Write(w, fd, "data");
        Assert.Equal(Ok, w.fd_close(_mem, fd));

        int t = Str(1200, "sub/f");
        Assert.Equal(Ok, w.path_symlink(_mem, 1200, t, 3, 1000, Str(1000, "ln")));
        Assert.Equal(Ok, w.path_readlink(_mem, 3, 1000, Str(1000, "ln"), 1300, 64, 0));
        Assert.Equal("sub/f", ReadStr(1300, (int)U32(0)));
        fd = Open(w, 3, "ln", 0, RightsRead);
        Assert.Equal("data", Read(w, fd));
        Assert.Equal(Ok, w.fd_close(_mem, fd));
        // Without following, opening the link itself is refused.
        Assert.Equal(-E(WasiErrno.Loop), Open(w, 3, "ln", 0, RightsRead, dirflags: 0));
        Assert.Equal(Ok, w.path_filestat_get(_mem, 3, 0, 1000, Str(1000, "ln"), 0));
        Assert.Equal((byte)WasiFileType.SymbolicLink, Mem(16, 1)[0]);

        // Links that lead out of the root are refused.
        t = Str(1200, "../../../../etc/passwd");
        Assert.Equal(Ok, w.path_symlink(_mem, 1200, t, 3, 1000, Str(1000, "out")));
        Assert.Equal(-E(WasiErrno.NotCapable), Open(w, 3, "out", 0, RightsRead));
        t = Str(1200, "/etc");
        Assert.Equal(Ok, w.path_symlink(_mem, 1200, t, 3, 1000, Str(1000, "abs")));
        Assert.Equal(-E(WasiErrno.NotCapable), Open(w, 3, "abs/passwd", 0, RightsRead));

        // A loop.
        t = Str(1200, "loop");
        Assert.Equal(Ok, w.path_symlink(_mem, 1200, t, 3, 1000, Str(1000, "loop")));
        Assert.Equal(-E(WasiErrno.Loop), Open(w, 3, "loop", 0, RightsRead));

        Assert.Equal(Ok, w.path_unlink_file(_mem, 3, 1000, Str(1000, "ln")));
        fd = Open(w, 3, "sub/f", 0, RightsRead);
        Assert.Equal("data", Read(w, fd));
    }

    [Fact]
    public void MemoryFileSystemSetupAndHardLinks()
    {
        var fs = new MemoryFileSystem();
        fs.AddFile("etc/motd", "hi"u8);
        using var w = new WasiPreview1(new WasiConfig { Preopens = [new("/", fs)] });
        int fd = Open(w, 3, "etc/motd", 0, RightsRead);
        Assert.Equal("hi", Read(w, fd));
        int l1 = Str(1000, "etc/motd"), l2 = Str(1100, "motd2");
        Assert.Equal(Ok, w.path_link(_mem, 3, 0, 1000, l1, 3, 1100, l2));
        Assert.Equal(Ok, w.path_filestat_get(_mem, 3, 0, 1100, l2, 0));
        Assert.Equal(2UL, U64(24));
        Assert.Equal(Ok, w.fd_close(_mem, Open(w, 3, "out.txt", OCreat, RightsWrite) is var o && o > 0 ? WriteAndReturn(w, o) : o));
        Assert.Equal("written", Encoding.UTF8.GetString(fs.ReadFile("out.txt")!));
    }

    private int WriteAndReturn(WasiPreview1 w, int fd)
    {
        Write(w, fd, "written");
        return fd;
    }

    [Fact]
    public void HostFileSystemSeesOnlyItsRoot()
    {
        var root = TempDir();
        File.WriteAllText(Path.Combine(root, "in.txt"), "inside");
        var outside = Path.Combine(Path.GetDirectoryName(root)!, Path.GetFileName(root) + "-outside.txt");
        File.WriteAllText(outside, "secret");
        try
        {
            using var w = new WasiPreview1(new WasiConfig { Preopens = [WasiPreopen.HostDirectory("/", root)] });
            int fd = Open(w, 3, "in.txt", 0, RightsRead);
            Assert.Equal("inside", Read(w, fd));
            Assert.Equal(-E(WasiErrno.NotCapable), Open(w, 3, "../" + Path.GetFileName(outside), 0, RightsRead));
            if (!OperatingSystem.IsWindows())
            {
                // A link the host made that points out of the root.
                File.CreateSymbolicLink(Path.Combine(root, "escape"), outside);
                Assert.Equal(-E(WasiErrno.NotCapable), Open(w, 3, "escape", 0, RightsRead));
                File.CreateSymbolicLink(Path.Combine(root, "escape2"), "../" + Path.GetFileName(outside));
                Assert.Equal(-E(WasiErrno.NotCapable), Open(w, 3, "escape2", 0, RightsRead));
            }
        }
        finally
        {
            File.Delete(outside);
        }
    }

    private List<(string Name, byte Type)> ReadDir(int addr, int used)
    {
        var list = new List<(string, byte)>();
        int p = 0;
        while (p + 24 <= used)
        {
            int nlen = (int)U32(addr + p + 16);
            byte type = Mem(addr + p + 20, 1)[0];
            if (p + 24 + nlen > used) break;
            list.Add((ReadStr(addr + p + 24, nlen), type));
            p += 24 + nlen;
        }
        return list;
    }
}

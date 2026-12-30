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
        // Signals take their default action: SIGCHLD (WASI 16) is ignored, SIGABRT ends the guest.
        Assert.Equal(Ok, w.proc_raise(_mem, 0));
        Assert.Equal(Ok, w.proc_raise(_mem, 16));
        Assert.Equal(E(WasiErrno.Inval), w.proc_raise(_mem, 31));
        Assert.Equal(128 + 6, w.Run(() => w.proc_raise(_mem, 6)));
        Assert.Equal(128 + 15, w.Run(() => w.proc_raise(_mem, 15)));
        Assert.Equal(128 + 31, w.Run(() => w.proc_raise(_mem, 30))); // WASI SIGSYS is Linux 31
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
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(Ok, w.poll_oneoff(_mem, 0, 100, 1, 200));
        // Never shorter than asked (the timers of .NET may end early; the wait goes on).
        Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(1), $"slept {sw.Elapsed.TotalMilliseconds} ms");
        Assert.Equal(1u, U32(200));
        Assert.Equal(77UL, U64(100));
        Assert.Equal(0, Mem(110, 1)[0]); // clock event

        // A clock and a write on stdout: the write is ready, no wait.
        BinaryPrimitives.WriteUInt64LittleEndian(Mem(24, 8), 60_000_000_000);
        Mem(48, 48).Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(Mem(48, 8), 5);
        Mem(56, 1)[0] = 2;
        PutU32(64, 1);
        sw.Restart();
        Assert.Equal(Ok, w.poll_oneoff(_mem, 0, 100, 2, 200));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10));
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

        // An absolute target is the guest's path: under the preopen "/" it is found from the
        // file system's root, never the host's.
        t = Str(1200, "/etc");
        Assert.Equal(Ok, w.path_symlink(_mem, 1200, t, 3, 1000, Str(1000, "abs")));
        Assert.Equal(-E(WasiErrno.NoEnt), Open(w, 3, "abs/passwd", 0, RightsRead));
        t = Str(1200, "/sub/f");
        Assert.Equal(Ok, w.path_symlink(_mem, 1200, t, 3, 1000, Str(1000, "sub/absf")));
        fd = Open(w, 3, "sub/absf", 0, RightsRead);
        Assert.Equal("data", Read(w, fd));
        Assert.Equal(Ok, w.fd_close(_mem, fd));
        t = Str(1200, "/sub/");
        Assert.Equal(Ok, w.path_symlink(_mem, 1200, t, 3, 1000, Str(1000, "absdir")));
        int sub = Open(w, 3, "absdir", ODirectory, RightsRead);
        Assert.True(sub > 3);
        // A directory opened through it still knows its preopen.
        fd = Open(w, sub, "absf", 0, RightsRead);
        Assert.Equal("data", Read(w, fd));
        Assert.Equal(Ok, w.fd_close(_mem, fd));
        Assert.Equal(Ok, w.fd_close(_mem, sub));

        // A loop.
        t = Str(1200, "loop");
        Assert.Equal(Ok, w.path_symlink(_mem, 1200, t, 3, 1000, Str(1000, "loop")));
        Assert.Equal(-E(WasiErrno.Loop), Open(w, 3, "loop", 0, RightsRead));

        Assert.Equal(Ok, w.path_unlink_file(_mem, 3, 1000, Str(1000, "ln")));
        fd = Open(w, 3, "sub/f", 0, RightsRead);
        Assert.Equal("data", Read(w, fd));
    }

    [Theory]
    [MemberData(nameof(FileSystems))]
    public void ANameThatEndsInASlashCreatesNoFile(string kind)
    {
        using var w = new WasiPreview1(new WasiConfig { Preopens = [new("/", MakeFs(kind))] });
        // As on Linux: EISDIR with O_CREAT, ENOENT without, and nothing is created.
        Assert.Equal(-E(WasiErrno.IsDir), Open(w, 3, "new/", OCreat, RightsWrite));
        Assert.Equal(-E(WasiErrno.NoEnt), Open(w, 3, "new/", 0, RightsRead));
        Assert.Equal(-E(WasiErrno.NoEnt), Open(w, 3, "new", 0, RightsRead));
        int fd = Open(w, 3, "new", OCreat, RightsWrite);
        Assert.True(fd > 3);
        Assert.Equal(Ok, w.fd_close(_mem, fd));
        // An existing file is no directory.
        Assert.Equal(-E(WasiErrno.NotDir), Open(w, 3, "new/", OCreat, RightsWrite));
    }

    [Theory]
    [MemberData(nameof(FileSystems))]
    public void AbsoluteLinksStayInTheirPreopen(string kind)
    {
        if (kind == "host" && OperatingSystem.IsWindows()) return; // needs a privilege there
        using var w = new WasiPreview1(new WasiConfig { Preopens = [new("/work", MakeFs(kind)), new("rel", MakeFs(kind))] });
        int fd = Open(w, 3, "f", OCreat, RightsWrite);
        Write(w, fd, "data");
        Assert.Equal(Ok, w.fd_close(_mem, fd));

        // Inside the preopen /work: followed.
        int t = Str(1200, "/work/f");
        Assert.Equal(Ok, w.path_symlink(_mem, 1200, t, 3, 1000, Str(1000, "in")));
        fd = Open(w, 3, "in", 0, RightsRead);
        Assert.Equal("data", Read(w, fd));
        Assert.Equal(Ok, w.fd_close(_mem, fd));
        t = Str(1200, "/work");
        Assert.Equal(Ok, w.path_symlink(_mem, 1200, t, 3, 1000, Str(1000, "self")));
        fd = Open(w, 3, "self/f", 0, RightsRead);
        Assert.Equal("data", Read(w, fd));
        Assert.Equal(Ok, w.fd_close(_mem, fd));

        // Anywhere else, a name that only starts like it included: refused.
        foreach (string target in (string[])["/f", "/etc/passwd", "/workshop/f", "/work/../etc/passwd"])
        {
            t = Str(1200, target);
            Assert.Equal(Ok, w.path_unlink_file(_mem, 3, 1000, Str(1000, "in")));
            Assert.Equal(Ok, w.path_symlink(_mem, 1200, t, 3, 1000, Str(1000, "in")));
            Assert.Equal(-E(WasiErrno.NotCapable), Open(w, 3, "in", 0, RightsRead));
        }

        // A preopen whose name is no absolute path has no place for one.
        t = Str(1200, "/rel/g");
        Assert.Equal(Ok, w.path_symlink(_mem, 1200, t, 4, 1000, Str(1000, "ln")));
        Assert.Equal(-E(WasiErrno.NotCapable), Open(w, 4, "ln", 0, RightsRead));
    }

    /// <summary>A shared file's array is the caller's: every way of writing copies it first.</summary>
    [Fact]
    public void MemoryFileSystemSharedFilesAreCopiedOnWrite()
    {
        byte[] shared = "0123456789"u8.ToArray();
        string[] names = ["over", "append", "trunc", "otrunc", "grow"];
        var fs = new MemoryFileSystem();
        var other = new MemoryFileSystem();
        foreach (string n in names) fs.AddSharedFile("d/" + n, shared);
        other.AddSharedFile("f", shared);
        using var w = new WasiPreview1(new WasiConfig { Preopens = [new("/", fs)] });

        int fd = Open(w, 3, "d/over", 0, RightsRead);
        Assert.Equal("0123456789", Read(w, fd));
        Assert.Equal(Ok, w.fd_close(_mem, fd));

        fd = Open(w, 3, "d/over", 0, RightsWrite);
        Write(w, fd, "ab");
        Assert.Equal(Ok, w.fd_close(_mem, fd));
        Assert.Equal("ab23456789", Encoding.UTF8.GetString(fs.ReadFile("d/over")!));

        fd = Open(w, 3, "d/append", 0, RightsWrite, fdflags: 1 /* APPEND */);
        Write(w, fd, "xy");
        Assert.Equal(Ok, w.fd_close(_mem, fd));
        Assert.Equal("0123456789xy", Encoding.UTF8.GetString(fs.ReadFile("d/append")!));

        fd = Open(w, 3, "d/trunc", 0, RightsWrite);
        Assert.Equal(Ok, w.fd_filestat_set_size(_mem, fd, 3));
        Assert.Equal(Ok, w.fd_filestat_set_size(_mem, fd, 6));
        Assert.Equal(Ok, w.fd_close(_mem, fd));
        Assert.Equal("012\0\0\0", Encoding.UTF8.GetString(fs.ReadFile("d/trunc")!));

        fd = Open(w, 3, "d/otrunc", OTrunc, RightsWrite);
        Write(w, fd, "new");
        Assert.Equal(Ok, w.fd_close(_mem, fd));
        Assert.Equal("new", Encoding.UTF8.GetString(fs.ReadFile("d/otrunc")!));

        fd = Open(w, 3, "d/grow", 0, RightsWrite);
        Assert.Equal(Ok, w.fd_filestat_set_size(_mem, fd, 12));
        Assert.Equal(Ok, w.fd_close(_mem, fd));
        Assert.Equal("0123456789\0\0", Encoding.UTF8.GetString(fs.ReadFile("d/grow")!));

        // A file given a time has it, to the nanosecond field of its stat.
        var at = new DateTimeOffset(2020, 1, 2, 3, 4, 5, TimeSpan.Zero);
        fs.AddSharedFile("timed", shared, at);
        int tl = Str(1000, "timed");
        Assert.Equal(Ok, w.path_filestat_get(_mem, 3, 0, 1000, tl, 0));
        Assert.Equal((ulong)at.ToUnixTimeSeconds() * 1_000_000_000, U64(48));

        // The caller's array, and the other file system's file of it, are as they were.
        Assert.Equal("0123456789", Encoding.UTF8.GetString(shared));
        Assert.Equal("0123456789", Encoding.UTF8.GetString(other.ReadFile("f")!));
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
                // A link the host made that points out of the root. Its absolute target is
                // taken as the guest's path, from the root: no such file there.
                File.CreateSymbolicLink(Path.Combine(root, "escape"), outside);
                Assert.Equal(-E(WasiErrno.NoEnt), Open(w, 3, "escape", 0, RightsRead));
                File.CreateSymbolicLink(Path.Combine(root, "escape2"), "../" + Path.GetFileName(outside));
                Assert.Equal(-E(WasiErrno.NotCapable), Open(w, 3, "escape2", 0, RightsRead));
            }
        }
        finally
        {
            File.Delete(outside);
        }
    }

    [Fact]
    public void HostFileSystemHoldsTheRootOnLinux()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = TempDir();
        var outside = TempDir();
        File.WriteAllText(Path.Combine(outside, "secret"), "secret");
        Directory.CreateDirectory(Path.Combine(root, "d"));
        File.WriteAllText(Path.Combine(root, "d", "f"), "data");
        using var fs = new HostFileSystem(root);
        Assert.True(fs.DescriptorRelative);

        // A directory replaced with a link after WasiPreview1 resolved the path: the call is
        // given a path through a link, and refuses it instead of following it out of the root.
        Directory.CreateSymbolicLink(Path.Combine(root, "swapped"), outside);
        Assert.Equal(WasiErrno.NotCapable, fs.Stat("swapped/secret", out _));
        Assert.Equal(WasiErrno.NotCapable, fs.OpenFile("swapped/secret", WasiOpenFlags.Read, out _));
        Assert.Equal(WasiErrno.NotCapable, fs.Unlink("swapped/secret"));
        Assert.Equal(WasiErrno.Loop, fs.OpenFile("swapped", WasiOpenFlags.Read, out _));
        Assert.True(File.Exists(Path.Combine(outside, "secret")));

        // Hard links, and the host's inode numbers.
        Assert.Equal(WasiErrno.Success, fs.Link("d/f", "g"));
        Assert.Equal(WasiErrno.Success, fs.Stat("d/f", out var a));
        Assert.Equal(WasiErrno.Success, fs.Stat("g", out var b));
        Assert.Equal(a.Inode, b.Inode);
        Assert.Equal(2UL, b.LinkCount);
        Assert.Equal(4UL, b.Size);
        Assert.Equal(WasiErrno.Success, fs.ReadDirectory("", out var entries));
        Assert.Equal(["d", "g", "swapped"], entries.Select(x => x.Name));
        Assert.Equal(a.Inode, entries[1].Inode);
        Assert.Equal(WasiFileType.SymbolicLink, entries[2].Type);
        Assert.Equal(WasiErrno.Success, fs.ReadLink("swapped", out var target));
        Assert.Equal(outside, target);
        Assert.Equal(WasiErrno.IsDir, fs.OpenFile("d", WasiOpenFlags.Read, out _));
        Assert.Equal(WasiErrno.NotCapable, fs.Stat("../x", out _));
    }

    /// <summary>Writes subscriptions at 0: (userdata, tag, fd or clock id, timeout ns).</summary>
    private void Subs(params (ulong UserData, byte Tag, uint Fd, ulong Timeout)[] subs)
    {
        for (int i = 0; i < subs.Length; i++)
        {
            var b = Mem(48 * i, 48);
            b.Clear();
            BinaryPrimitives.WriteUInt64LittleEndian(b, subs[i].UserData);
            b[8] = subs[i].Tag;
            BinaryPrimitives.WriteUInt32LittleEndian(b[16..], subs[i].Fd);
            BinaryPrimitives.WriteUInt64LittleEndian(b[24..], subs[i].Timeout);
        }
    }

    /// <summary>The events poll_oneoff wrote at 1000: userdata, errno, type, nbytes.</summary>
    private List<(ulong UserData, ushort Errno, byte Type, ulong NBytes)> Events()
    {
        var list = new List<(ulong, ushort, byte, ulong)>();
        for (int i = 0; i < (int)U32(2000); i++)
            list.Add((U64(1000 + 32 * i), BinaryPrimitives.ReadUInt16LittleEndian(Mem(1008 + 32 * i, 2)), Mem(1010 + 32 * i, 1)[0], U64(1016 + 32 * i)));
        return list;
    }

    [Fact]
    public void PollWaitsForStdin()
    {
        using var pipe = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.Out);
        using var reader = new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.In, pipe.ClientSafePipeHandle);
        using var w = new WasiPreview1(new WasiConfig { Stdin = reader });
        // Nothing to read yet: the 50 ms clock fires.
        Subs((1, 1, 0, 0), (2, 0, 1, 50_000_000));
        Assert.Equal(Ok, w.poll_oneoff(_mem, 0, 1000, 2, 2000));
        Assert.Equal([(2UL, (ushort)0, (byte)0, 0UL)], Events());
        // Once there is input, stdin is ready, with its size.
        pipe.Write("abc"u8);
        pipe.Flush();
        Subs((1, 1, 0, 0), (2, 0, 1, 10_000_000_000));
        Assert.Equal(Ok, w.poll_oneoff(_mem, 0, 1000, 2, 2000));
        Assert.Equal([(1UL, (ushort)0, (byte)1, 3UL)], Events());
        Assert.Equal("abc", Read(w, 0));
        // End of input is ready too, and reads nothing.
        pipe.Dispose();
        Subs((1, 1, 0, 0));
        Assert.Equal(Ok, w.poll_oneoff(_mem, 0, 1000, 1, 2000));
        Assert.Single(Events());
        Assert.Equal("", Read(w, 0));
    }

    [Fact]
    public void PreopenedSockets()
    {
        using var listener = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        listener.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        listener.Listen();
        using var w = new WasiPreview1(new WasiConfig { Sockets = [listener] });
        Assert.Equal(Ok, w.fd_fdstat_get(_mem, 3, 0));
        Assert.Equal((byte)WasiFileType.SocketStream, Mem(0, 1)[0]);
        Assert.Equal(E(WasiErrno.Badf), w.fd_prestat_get(_mem, 3, 0)); // not a directory
        Assert.Equal(E(WasiErrno.NotSock), w.sock_accept(_mem, 1, 0, 0));

        // Accept on a non-blocking listener with nobody connecting.
        Assert.Equal(Ok, w.fd_fdstat_set_flags(_mem, 3, 4));
        Assert.Equal(E(WasiErrno.Again), w.sock_accept(_mem, 3, 0, 0));
        Assert.Equal(Ok, w.fd_fdstat_set_flags(_mem, 3, 0));

        using var client = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        client.Connect(listener.LocalEndPoint!);
        Subs((7, 1, 3, 0));
        Assert.Equal(Ok, w.poll_oneoff(_mem, 0, 1000, 1, 2000));
        Assert.Equal(7UL, Events().Single().UserData);
        Assert.Equal(Ok, w.sock_accept(_mem, 3, 0, 100));
        int conn = (int)U32(100);
        Assert.Equal(4, conn);

        client.Send("ping"u8);
        PutU32(3000, 8192);
        PutU32(3004, 64);
        Assert.Equal(Ok, w.sock_recv(_mem, conn, 3000, 1, 0, 3008, 3012));
        Assert.Equal("ping", ReadStr(8192, (int)U32(3008)));

        Str(4096, "pong");
        PutU32(3000, 4096);
        PutU32(3004, 4);
        Assert.Equal(Ok, w.sock_send(_mem, conn, 3000, 1, 0, 3008));
        Assert.Equal(4u, U32(3008));
        var buf = new byte[4];
        int got = 0;
        while (got < 4) got += client.Receive(buf.AsSpan(got));
        Assert.Equal("pong", Encoding.UTF8.GetString(buf));

        // fd_write and fd_read work on a socket as well.
        Assert.Equal(3, Write(w, conn, "abc"));
        got = 0;
        while (got < 3) got += client.Receive(buf.AsSpan(got, 3 - got));
        client.Send("xyz"u8);
        Assert.Equal("xyz", Read(w, conn));

        // The peer closes: the socket is ready to read, and reads the end.
        client.Shutdown(System.Net.Sockets.SocketShutdown.Send);
        Subs((9, 1, (uint)conn, 0));
        Assert.Equal(Ok, w.poll_oneoff(_mem, 0, 1000, 1, 2000));
        Assert.Equal(9UL, Events().Single().UserData);
        Assert.Equal("", Read(w, conn));
        Assert.Equal(Ok, w.sock_shutdown(_mem, conn, 3));
        Assert.Equal(E(WasiErrno.Inval), w.sock_shutdown(_mem, conn, 0));
        Assert.Equal(Ok, w.fd_close(_mem, conn));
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

using System.Buffers.Binary;
using System.Text;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasi;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>The POSIX extension's processes and signals of <see cref="WasiPreview1"/>, called as a translated module calls them.</summary>
public sealed unsafe class WasiPosixProcessTests : IDisposable
{
    private readonly LinearMemory _mem = new(1);
    private int _next = 4096;

    public void Dispose() => _mem.Dispose();

    private static int Neg(WasiErrno e) => -(int)e;
    private Span<byte> Mem(int addr, int len) => new(_mem.Base + addr, len);
    private uint U32(int addr) => BinaryPrimitives.ReadUInt32LittleEndian(Mem(addr, 4));
    private ulong U64(int addr) => BinaryPrimitives.ReadUInt64LittleEndian(Mem(addr, 8));

    /// <summary>Puts a C string in memory and returns its address.</summary>
    private int CStr(string s)
    {
        var b = Encoding.UTF8.GetBytes(s + "\0");
        int at = _next;
        b.CopyTo(Mem(at, b.Length));
        _next += (b.Length + 7) & ~7;
        return at;
    }

    /// <summary>Puts a NULL-terminated array of C strings in memory and returns its address.</summary>
    private int Argv(params string[] items)
    {
        var ptrs = items.Select(CStr).ToList();
        int at = _next;
        for (int i = 0; i < ptrs.Count; i++) BinaryPrimitives.WriteUInt32LittleEndian(Mem(at + i * 4, 4), (uint)ptrs[i]);
        BinaryPrimitives.WriteUInt32LittleEndian(Mem(at + ptrs.Count * 4, 4), 0);
        _next += (ptrs.Count + 1) * 4 + 8;
        return at;
    }

    private int Spawn(WasiPreview1 w, string[] argv, int stdout = -1, int stderr = -1, int cwd = 0)
    {
        int r = w.proc_spawn(_mem, CStr(argv[0]), Argv(argv), 0, -1, stdout, stderr, cwd, 100);
        return r == 0 ? (int)U32(100) : r;
    }

    private string ReadAll(WasiPreview1 w, int fd)
    {
        var sb = new StringBuilder();
        while (true)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(Mem(200, 4), 1024);
            BinaryPrimitives.WriteUInt32LittleEndian(Mem(204, 4), 512);
            Assert.Equal(0, w.fd_read(_mem, fd, 200, 1, 208));
            int n = (int)U32(208);
            if (n == 0) return sb.ToString();
            sb.Append(Encoding.UTF8.GetString(Mem(1024, n)));
        }
    }

    [Fact]
    public void CommandsAreDeniedByDefault()
    {
        using var w = new WasiPreview1();
        Assert.Equal(Neg(WasiErrno.Acces), Spawn(w, ["/bin/sh", "-c", "true"]));
        Assert.Equal(Neg(WasiErrno.Child), w.proc_wait_any(_mem, 0, 300, 304));
        Assert.Equal(Neg(WasiErrno.Child), w.proc_wait(_mem, 4194304, 0, 304));
    }

    [Fact]
    public void SpawnWaitAndPipes()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        var stderr = new MemoryStream();
        WasiCommand? asked = null;
        using var w = new WasiPreview1(new WasiConfig { Stderr = stderr, AllowCommand = c => (asked = c) != null });
        Assert.Equal(0, w.pipe(_mem, 300));
        int rfd = (int)U32(300), wfd = (int)U32(304);
        int pid = Spawn(w, ["/bin/sh", "-c", "echo out; echo err >&2; exit 3"], stdout: wfd);
        Assert.True(pid >= 4194304, $"pid {pid}");
        Assert.Equal("/bin/sh", asked!.Path);
        Assert.Equal(["/bin/sh", "-c", "echo out; echo err >&2; exit 3"], asked.Args);
        // The guest closes its write end, as after a fork; the command's copy keeps the pipe open.
        Assert.Equal(0, w.fd_close(_mem, wfd));
        Assert.Equal(0, w.proc_wait(_mem, pid, 0, 308));
        Assert.Equal(3u << 8, U32(308));
        Assert.Equal("out\n", ReadAll(w, rfd));
        Assert.Equal("err\n", Encoding.UTF8.GetString(stderr.ToArray()));
        Assert.Equal(Neg(WasiErrno.Child), w.proc_wait(_mem, pid, 0, 308)); // waited for once
    }

    /// <summary>
    /// A command the embedder runs in this process (InProcessCommand): its streams are the guest's
    /// descriptors, its result the exit code, and AllowCommand is not asked about it.
    /// </summary>
    [Fact]
    public void InProcessCommandRunsWithTheGuestsDescriptors()
    {
        var stderr = new MemoryStream();
        WasiCommand? asked = null;
        bool allowAsked = false;
        using var w = new WasiPreview1(new WasiConfig
        {
            Stderr = stderr,
            AllowCommand = _ => allowAsked = true,
            InProcessCommand = c =>
            {
                asked = c;
                return (stdin, stdout, stderr, _) =>
                {
                    var input = new StreamReader(stdin).ReadToEnd();
                    stdout.Write(Encoding.UTF8.GetBytes("got " + input));
                    stderr.Write("err\n"u8);
                    return 3;
                };
            },
        });
        Assert.Equal(0, w.pipe(_mem, 300));
        int outR = (int)U32(300), outW = (int)U32(304);
        Assert.Equal(0, w.pipe(_mem, 300));
        int inR = (int)U32(300), inW = (int)U32(304);
        int r = w.proc_spawn(_mem, CStr("/tools/echo"), Argv("echo", "a"), Argv("K=v"), inR, outW, -1, CStr("/work"), 100);
        Assert.Equal(0, r);
        int pid = (int)U32(100);
        Assert.True(pid >= 4194304, $"pid {pid}");
        Assert.Equal("/tools/echo", asked!.Path);
        Assert.Equal(["echo", "a"], asked.Args);
        Assert.Equal(["K=v"], asked.Environment);
        Assert.Equal("/work", asked.GuestWorkingDirectory);
        Assert.False(allowAsked);

        "hello"u8.CopyTo(Mem(1024, 5));
        BinaryPrimitives.WriteUInt32LittleEndian(Mem(200, 4), 1024);
        BinaryPrimitives.WriteUInt32LittleEndian(Mem(204, 4), 5);
        Assert.Equal(0, w.fd_write(_mem, inW, 200, 1, 208));
        Assert.Equal(0, w.fd_close(_mem, inW));
        Assert.Equal(0, w.fd_close(_mem, inR));
        Assert.Equal(0, w.fd_close(_mem, outW)); // the command's hold keeps the pipe open
        Assert.Equal(0, w.proc_wait(_mem, pid, 0, 308));
        Assert.Equal(3u << 8, U32(308));
        Assert.Equal("got hello", ReadAll(w, outR));
        Assert.Equal("err\n", Encoding.UTF8.GetString(stderr.ToArray()));
        Assert.Equal(Neg(WasiErrno.Child), w.proc_wait(_mem, pid, 0, 308));
    }

    /// <summary>A signal that ends a process cancels an in-process command, which has then ended by it; a null falls to AllowCommand.</summary>
    [Fact]
    public void InProcessCommandIsSignalledAndNullFallsToAllowCommand()
    {
        using var started = new ManualResetEventSlim(false);
        using var w = new WasiPreview1(new WasiConfig
        {
            InProcessCommand = c => c.Path != "/tools/wait" ? null : (_, _, _, killed) =>
            {
                started.Set();
                killed.WaitHandle.WaitOne();
                killed.ThrowIfCancellationRequested();
                return 0;
            },
        });
        Assert.Equal(Neg(WasiErrno.Acces), Spawn(w, ["/bin/sh", "-c", "true"]));
        int pid = Spawn(w, ["/tools/wait"]);
        Assert.True(pid >= 4194304, $"pid {pid}");
        Assert.True(started.Wait(TimeSpan.FromSeconds(30)));
        Assert.Equal(Neg(WasiErrno.Again), w.proc_wait(_mem, pid, 1 /* WNOHANG */, 308));
        Assert.Equal(0, w.proc_kill(_mem, pid, 17)); // SIGCHLD: ignored by default
        Assert.Equal(Neg(WasiErrno.Again), w.proc_wait(_mem, pid, 1, 308));
        Assert.Equal(0, w.proc_kill(_mem, pid, 15));
        Assert.Equal(0, w.proc_wait(_mem, pid, 0, 308));
        Assert.Equal(15u, U32(308));
    }

    /// <summary>
    /// O_NONBLOCK on the read end of a pipe: a read that would wait fails with EAGAIN, what the
    /// guest has just written is there at once, and so is the end of the pipe once the write end
    /// is closed (CPython's test_os and test_io read a pipe so).
    /// </summary>
    [Fact]
    public void NonBlockingPipeRead()
    {
        using var w = new WasiPreview1();
        for (int round = 0; round < 50; round++)
        {
            Assert.Equal(0, w.pipe(_mem, 300));
            int rfd = (int)U32(300), wfd = (int)U32(304);
            Assert.Equal(0, w.fd_fdstat_set_flags(_mem, rfd, 4 /* NONBLOCK */));
            BinaryPrimitives.WriteUInt32LittleEndian(Mem(200, 4), 1024);
            BinaryPrimitives.WriteUInt32LittleEndian(Mem(204, 4), 16);
            Assert.Equal((int)WasiErrno.Again, w.fd_read(_mem, rfd, 200, 1, 208));

            "spam"u8.CopyTo(Mem(1024, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(Mem(204, 4), 4);
            Assert.Equal(0, w.fd_write(_mem, wfd, 200, 1, 208));
            Assert.Equal(4u, U32(208));
            Mem(1024, 4).Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(Mem(204, 4), 16);
            Assert.Equal(0, w.fd_read(_mem, rfd, 200, 1, 208));
            Assert.Equal(4u, U32(208));
            Assert.Equal("spam", Encoding.UTF8.GetString(Mem(1024, 4)));

            // Nothing more yet: still EAGAIN, not the end of the pipe.
            Assert.Equal((int)WasiErrno.Again, w.fd_read(_mem, rfd, 200, 1, 208));
            Assert.Equal(0, w.fd_close(_mem, wfd));
            Assert.Equal(0, w.fd_read(_mem, rfd, 200, 1, 208));
            Assert.Equal(0u, U32(208));
            Assert.Equal(0, w.fd_read(_mem, rfd, 200, 1, 208));
            Assert.Equal(0u, U32(208));
            Assert.Equal(0, w.fd_close(_mem, rfd));
        }
    }

    /// <summary>
    /// O_NONBLOCK on the write end of a pipe: writes fill the pipe to its capacity (the last
    /// one in part) and then fail with EAGAIN until the reader has taken something out.
    /// </summary>
    [Fact]
    public void NonBlockingPipeWrite()
    {
        var done = Task.Run(() =>
        {
            using var w = new WasiPreview1();
            Assert.Equal(0, w.pipe(_mem, 300));
            int rfd = (int)U32(300), wfd = (int)U32(304);
            Assert.Equal(0, w.fd_fdstat_set_flags(_mem, rfd, 4 /* NONBLOCK */));
            Assert.Equal(0, w.fd_fdstat_set_flags(_mem, wfd, 4 /* NONBLOCK */));
            Mem(4096, 10000).Fill((byte)'x');
            BinaryPrimitives.WriteUInt32LittleEndian(Mem(200, 4), 4096);
            BinaryPrimitives.WriteUInt32LittleEndian(Mem(204, 4), 10000);
            long written = 0;
            int r;
            while ((r = w.fd_write(_mem, wfd, 200, 1, 208)) == 0)
            {
                Assert.InRange(U32(208), 1u, 10000u);
                written += U32(208);
                Assert.True(written <= 65536, $"{written} bytes went into the pipe");
            }
            Assert.Equal((int)WasiErrno.Again, r);
            Assert.Equal(65536, written);

            // The reader takes it all out, and the pipe has room again.
            long read = 0;
            while ((r = w.fd_read(_mem, rfd, 200, 1, 208)) == 0) read += U32(208);
            Assert.Equal((int)WasiErrno.Again, r);
            Assert.Equal(written, read);
            Assert.Equal(0, w.fd_write(_mem, wfd, 200, 1, 208));
            Assert.Equal(10000u, U32(208));
        });
        Assert.True(done.Wait(TimeSpan.FromSeconds(20)), "a non-blocking write to a full pipe waited");
        done.GetAwaiter().GetResult();
    }

    /// <summary>
    /// The read end of a pipe closes at once while its write end is still open, also after a
    /// non-blocking read or a poll has started reading it ahead; so does the whole table.
    /// </summary>
    [Fact]
    public void ReadEndClosesBeforeTheWriteEnd()
    {
        var done = Task.Run(() =>
        {
            using var w = new WasiPreview1();
            for (int round = 0; round < 2; round++)
            {
                Assert.Equal(0, w.pipe(_mem, 300));
                int rfd = (int)U32(300), wfd = (int)U32(304);
                Assert.Equal(0, w.fd_fdstat_set_flags(_mem, rfd, 4 /* NONBLOCK */));
                BinaryPrimitives.WriteUInt32LittleEndian(Mem(200, 4), 1024);
                BinaryPrimitives.WriteUInt32LittleEndian(Mem(204, 4), 16);
                Assert.Equal((int)WasiErrno.Again, w.fd_read(_mem, rfd, 200, 1, 208));
                // The first round closes the read end first; the second leaves both to Dispose.
                if (round == 0)
                {
                    Assert.Equal(0, w.fd_close(_mem, rfd));
                    Assert.Equal(0, w.fd_close(_mem, wfd));
                }
            }
        });
        Assert.True(done.Wait(TimeSpan.FromSeconds(20)), "closing the read end of a pipe waited for its write end");
        done.GetAwaiter().GetResult();
    }

    [Fact]
    public void KillAndWaitAny()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var w = new WasiPreview1(new WasiConfig { AllowCommand = _ => true });
        int pid = Spawn(w, ["/bin/sleep", "30"]);
        Assert.Equal(Neg(WasiErrno.Again), w.proc_wait_any(_mem, 1 /* WNOHANG */, 300, 304));
        Assert.Equal(0, w.proc_kill(_mem, pid, 0));
        Assert.Equal(0, w.proc_kill(_mem, pid, 15));
        Assert.Equal(0, w.proc_wait_any(_mem, 0, 300, 304));
        Assert.Equal((uint)pid, U32(300));
        Assert.Equal(15u, U32(304)); // ended by SIGTERM
        Assert.Equal(Neg(WasiErrno.Srch), w.proc_kill(_mem, pid, 15));
    }

    [Fact]
    public void ExecEndsTheGuestAsTheCommandEnds()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        var dir = Directory.CreateTempSubdirectory("wasiexec").FullName;
        try
        {
            var stdout = new MemoryStream();
            using var host = new HostFileSystem(dir);
            using var w = new WasiPreview1(new WasiConfig { Stdout = stdout, Preopens = [new("/", host)], AllowCommand = _ => true });
            // The command starts in the host directory of the guest's working directory.
            int code = w.Run(() => w.proc_exec(_mem, CStr("/bin/sh"), Argv("/bin/sh", "-c", "pwd; exit 7"), 0, CStr("/")));
            Assert.Equal(7, code);
            string pwd = Encoding.UTF8.GetString(stdout.ToArray()).TrimEnd('\n');
            // macOS's temporary directory is under /var, a link to /private/var: the command is
            // in the directory's real path.
            if (OperatingSystem.IsMacOS() && pwd.StartsWith("/private/", StringComparison.Ordinal)) pwd = pwd["/private".Length..];
            Assert.Equal(Path.GetFullPath(dir), pwd);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void IdsAndGroups()
    {
        using var w = new WasiPreview1(new WasiConfig { Identity = new WasiIdentity(Pid: 42, ParentPid: 7, Uid: 1000, Gid: 100) { Groups = [100, 27] } });
        Assert.Equal(0, w.proc_ids(_mem, 0));
        Assert.Equal([42u, 7u, 1000u, 1000u, 100u, 100u], Enumerable.Range(0, 6).Select(i => U32(i * 4)));
        Assert.Equal(0, w.proc_groups(_mem, 100, 0, 200));
        Assert.Equal(2u, U32(200));
        Assert.Equal(Neg(WasiErrno.Range), w.proc_groups(_mem, 100, 1, 200));
        Assert.Equal(0, w.proc_groups(_mem, 100, 2, 200));
        Assert.Equal(27u, U32(104));
        Assert.Equal(0, w.proc_getpgid(_mem, 0, 300));
        Assert.Equal(42u, U32(300));
        Assert.Equal(Neg(WasiErrno.Perm), w.proc_setsid(_mem, 300)); // it leads its group
        Assert.Equal(0, w.proc_setpgid(_mem, 0, 9));
        Assert.Equal(0, w.proc_setsid(_mem, 300));
        Assert.Equal(42u, U32(300));
        Assert.Equal(Neg(WasiErrno.Srch), w.proc_getpgid(_mem, 5, 300));
        Assert.Equal(0, w.proc_times(_mem, 400));
    }

    [Fact]
    public void SignalsTheGuestHandles()
    {
        using var w = new WasiPreview1(new WasiConfig { Identity = new WasiIdentity(Pid: 5) });
        const int Usr1 = 10, Term = 15, Alrm = 14;
        Assert.Equal(0, w.proc_signal_register(_mem, 64));
        Assert.Equal(1, w.proc_signal_register(_mem, 64));
        Assert.Equal(Neg(WasiErrno.Inval), w.proc_signal_register(_mem, 66));
        Assert.Equal(0, w.proc_signal_dispositions(_mem, (long)(1UL << (Usr1 - 1) | 1UL << (Alrm - 1)), 0, 0));

        Assert.Equal(0, w.proc_kill(_mem, 5, Usr1));
        Assert.Equal(1u, U32(64));
        Assert.Equal(0, w.proc_signal_take(_mem, 80));
        Assert.Equal(1UL << (Usr1 - 1), U64(80));
        Assert.Equal(0, w.proc_signal_take(_mem, 80));
        Assert.Equal(0UL, U64(80)); // taken

        // SIGCHLD does nothing by default; SIGTERM, which the guest does not handle, ends it.
        Assert.Equal(0, w.proc_kill(_mem, 5, 17));
        Assert.Equal(128 + Term, w.Run(() => w.proc_kill(_mem, 0, Term)));

        // The interval timer posts SIGALRM.
        BinaryPrimitives.WriteUInt32LittleEndian(Mem(64, 4), 0);
        Assert.Equal(0, w.proc_itimer(_mem, 1, 20_000_000, 0, 96));
        Assert.Equal(0, w.proc_itimer(_mem, 0, 0, 0, 96));
        Assert.InRange(U64(96), 1UL, 20_000_000UL);
        var until = DateTime.UtcNow.AddSeconds(5);
        while (U32(64) == 0 && DateTime.UtcNow < until) Thread.Sleep(5);
        Assert.Equal(0, w.proc_signal_take(_mem, 80));
        Assert.Equal(1UL << (Alrm - 1), U64(80));
        Assert.Equal(0, w.proc_itimer(_mem, 0, 0, 0, 96));
        Assert.Equal(0UL, U64(96)); // fired once
    }

    [Fact]
    public void ASignalInterruptsBlockingSocketCalls()
    {
        using var listener = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        listener.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        listener.Listen();
        using var client = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        client.Connect(listener.LocalEndPoint!);
        using var server = listener.Accept();
        // fd 3: a listener with nobody connecting; fd 4: a connection nothing is sent on.
        using var lonely = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        lonely.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        lonely.Listen();
        using var w = new WasiPreview1(new WasiConfig { Identity = new WasiIdentity(Pid: 5), Sockets = [lonely, server] });
        const int Usr1 = 10;
        Assert.Equal(0, w.proc_signal_dispositions(_mem, (long)(1UL << (Usr1 - 1)), 0, 0));

        // One iovec of 16 bytes at 100.
        BinaryPrimitives.WriteUInt32LittleEndian(Mem(0, 4), 100);
        BinaryPrimitives.WriteUInt32LittleEndian(Mem(4, 4), 16);
        foreach (Func<int> call in new Func<int>[] { () => w.sock_recv(_mem, 4, 0, 1, 0, 200, 204), () => w.sock_accept(_mem, 3, 0, 200) })
        {
            var t = Task.Run(call);
            Thread.Sleep(100);
            Assert.False(t.IsCompleted, t.IsCompleted ? $"ended with {t.Result}" : "");
            Assert.Equal(0, w.proc_kill(_mem, 5, Usr1));
            Assert.True(t.Wait(5000));
            Assert.Equal((int)WasiErrno.Intr, t.Result);
            Assert.Equal(0, w.proc_signal_take(_mem, 80));
        }
        // Data still arrives on a blocking receive.
        var r = Task.Run(() => w.sock_recv(_mem, 4, 0, 1, 0, 200, 204));
        Thread.Sleep(50);
        client.Send("hi"u8);
        Assert.True(r.Wait(5000));
        Assert.Equal(0, r.Result);
        Assert.Equal(2u, U32(200));
    }

    [Fact]
    public void ASignalInterruptsWaits()
    {
        using var w = new WasiPreview1(new WasiConfig { Identity = new WasiIdentity(Pid: 5), AllowCommand = _ => true });
        const int Usr1 = 10;
        Assert.Equal(0, w.proc_signal_dispositions(_mem, (long)(1UL << (Usr1 - 1)), 0, 0));

        // poll_oneoff on a clock of 10 s.
        var subs = Mem(300, 48);
        subs.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(subs[24..], 10_000_000_000); // clock: id 0 (realtime), timeout
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var t = Task.Run(() => w.poll_oneoff(_mem, 300, 400, 1, 500));
        Thread.Sleep(100);
        Assert.Equal(0, w.proc_kill(_mem, 5, Usr1));
        Assert.True(t.Wait(5000));
        Assert.Equal((int)WasiErrno.Intr, t.Result);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Equal(0, w.proc_signal_take(_mem, 80));

        if (!OperatingSystem.IsLinux()) return;
        // waitpid for a command that does not end.
        int pid = Spawn(w, ["/bin/sleep", "30"]);
        var wt = Task.Run(() => w.proc_wait(_mem, pid, 0, 600));
        Thread.Sleep(100);
        Assert.Equal(0, w.proc_kill(_mem, 5, Usr1));
        Assert.True(wt.Wait(5000));
        Assert.Equal(Neg(WasiErrno.Intr), wt.Result);
        Assert.Equal(0, w.proc_signal_take(_mem, 80));
        Assert.Equal(0, w.proc_kill(_mem, pid, 9));
        Assert.Equal(0, w.proc_wait(_mem, pid, 0, 600));
        Assert.Equal(9u, U32(600));
    }

    [Fact]
    public void Fifos()
    {
        using (var mw = new WasiPreview1(new WasiConfig { Preopens = [new("/", new MemoryFileSystem())] }))
            Assert.Equal(Neg(WasiErrno.NotSup), mw.path_mkfifo(_mem, CStr("/p"), 2, 0x180));
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateTempSubdirectory("wasififo").FullName;
        try
        {
            using var host = new HostFileSystem(dir);
            using var w = new WasiPreview1(new WasiConfig { Preopens = [new("/", host)] });
            int p = CStr("/p");
            Assert.Equal(0, w.path_mkfifo(_mem, p, 2, 0x180));
            Assert.Equal(Neg(WasiErrno.Exist), w.path_mkfifo(_mem, p, 2, 0x180));
            Assert.Equal(0, w.path_filestat_ext(_mem, p, 2, 1, 300));
            Assert.Equal(0x1000u | 0x180, U32(300));
            // A writer of the host; the open of each end waits for the other.
            var writer = Task.Run(() => File.WriteAllText(Path.Combine(dir, "p"), "fifo"));
            Assert.Equal(0, w.path_open_mode(_mem, 0, p, 2, 0, 1L << 1, 0, 0, 400));
            Assert.True(writer.Wait(5000));
            Assert.Equal("fifo", ReadAll(w, (int)U32(400)));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

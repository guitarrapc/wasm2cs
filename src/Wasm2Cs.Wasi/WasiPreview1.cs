using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

/// <summary>
/// An implementation of every function of WASI preview1 (<c>wasi_snapshot_preview1</c>). Each
/// function takes the guest's memory and its wasm arguments and returns the WASI errno, so that
/// one instance serves any translated module: a module translated with <c>--wasi</c> binds its
/// imports to it with the generated <c>WasiImports</c> class.
/// </summary>
/// <remarks>
/// <para>
/// The guest gets only what <see cref="WasiConfig"/> gives it. The functions are virtual: a host
/// that needs other behaviour for some of them (a console of its own, devices) derives from this
/// class and overrides those.
/// </para>
/// <para>
/// Sockets: preview1 has only <c>sock_accept</c>, <c>sock_recv</c>, <c>sock_send</c> and
/// <c>sock_shutdown</c>, of the sockets the host preopens (<see cref="WasiConfig.Sockets"/>, none
/// by default) and the connections accepted on them.
/// </para>
/// </remarks>
public partial class WasiPreview1 : IDisposable
{
    /// <summary>The configuration the instance was made with.</summary>
    public WasiConfig Config { get; }

    /// <summary>
    /// Guards the descriptor tables of the fork family (the guest and the instances it forked):
    /// one lock, since the forks share open file descriptions.
    /// </summary>
    private readonly object _lock;
    /// <summary>The fork family's processes, whose tables may share descriptors.</summary>
    private readonly List<WasiPreview1> _family;
    private readonly List<Descriptor?> _fds = [];
    private readonly byte[][] _args;
    private readonly byte[][] _env;
    private readonly long _start;

    public WasiPreview1(WasiConfig? config = null)
    {
        Config = config ?? new WasiConfig();
        _lock = new object();
        _family = [this];
        _records = [];
        _pid = Config.Identity.Pid;
        _ppid = Config.Identity.ParentPid;
        _args = [.. Config.Args.Select(Utf8Z)];
        _env = [.. Config.Environment.Select(Utf8Z)];
        _start = Config.TimeProvider.GetTimestamp();
        _fds.Add(StandardStream(new StreamDescriptor(Config.Stdin ?? Stream.Null, null) { HostFd = Config.HostStdioFd(Config.Stdin, 0) }));
        _fds.Add(StandardStream(new StreamDescriptor(null, Config.Stdout ?? Stream.Null) { HostFd = Config.HostStdioFd(Config.Stdout, 1) }));
        _fds.Add(StandardStream(new StreamDescriptor(null, Config.Stderr ?? Stream.Null) { HostFd = Config.HostStdioFd(Config.Stderr, 2) }));
        foreach (var p in Config.Preopens)
            if (p.FileSystem is HostFileSystem { Errors: null } host) host.Errors = Config.Errors;
        foreach (var p in Config.Preopens)
            _fds.Add(new DirectoryDescriptor(p.FileSystem, "", p.GuestPath, p.GuestPath.StartsWith('/') ? p.GuestPath.TrimEnd('/') : null) { RightsBase = DirRights, RightsInheriting = RightsAll });
        // Sockets come after the directories: wasi-libc looks for preopened directories from fd 3
        // up and stops at the first descriptor that is none.
        foreach (var sock in Config.Sockets)
            _fds.Add(new SocketDescriptor(sock) { RightsBase = SocketRights, RightsInheriting = SocketRights });
    }

    /// <summary>Tells <see cref="WasiConfig.Errors"/> of <paramref name="e"/>, an error of <paramref name="op"/> that no call returns.</summary>
    private void Report(string op, Exception e) => Config.Errors?.Invoke(op, e);

    private static byte[] Utf8Z(string s)
    {
        var b = new byte[Encoding.UTF8.GetByteCount(s) + 1];
        Encoding.UTF8.GetBytes(s, b);
        return b;
    }

    /// <summary>
    /// Runs the guest's entry point (such as <c>_start</c>) and returns its exit code: the code it
    /// passed to <c>proc_exit</c>, 128 plus the signal when a signal ended it, or 0 when it returned.
    /// With threads, the first of its threads to end the guest decides; a trap in another thread
    /// is thrown as <see cref="WasiEndedException"/>.
    /// </summary>
    public int Run(Action start)
    {
        ArgumentNullException.ThrowIfNull(start);
        if (_threadStackSize > 0)
        {
            // With threads, another thread may end the guest while this one waits.
            Exception? error = null;
            var done = new ManualResetEventSlim(false); // not disposed: the thread may still set it after an early return
            var main = new Thread(() =>
            {
                try
                {
                    start();
                }
                catch (Exception e)
                {
                    error = e;
                }
                finally
                {
                    done.Set();
                }
            }, _threadStackSize)
            { IsBackground = true, Name = "wasi main" };
            main.Start();
            WaitHandle.WaitAny([done.WaitHandle, _endedEvent.WaitHandle]);
            if (!done.IsSet) return EndedCode(Ended!);
            if (error != null) start = () => System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
            else start = () => { };
        }
        try
        {
            start();
            return Ended is { } e ? EndedCode(e) : 0;
        }
        catch (Exception e) when (e is WasiExitException or WasiSignalException)
        {
            if (_threadStackSize == 0) return EndedCode(e);
            // The other threads end too, and the first thread to end the guest decides.
            End(e);
            return EndedCode(Ended!);
        }
        catch (WasiEndedException e)
        {
            return EndedCode(e.InnerException!);
        }
    }

    private Exception? _ended;

    /// <summary>
    /// Ends the guest from one of its threads (wasi-threads): records how it ended (a
    /// <see cref="WasiExitException"/>, <see cref="WasiSignalException"/> or trap), which
    /// <see cref="Run"/> and <see cref="ThrowIfEnded"/> then report. The first one counts.
    /// </summary>
    public void End(Exception how)
    {
        ArgumentNullException.ThrowIfNull(how);
        Interlocked.CompareExchange(ref _ended, how, null);
        _endedEvent.Set();
    }

    private readonly ManualResetEventSlim _endedEvent = new(false);
    private int _threadStackSize;

    /// <summary>Called by <see cref="WasiThreads"/>: <see cref="Run"/> then runs the entry point on a thread of this stack size.</summary>
    internal void UseThreads(int stackSize) => _threadStackSize = stackSize;

    /// <summary>How the guest was ended by one of its threads, or null.</summary>
    public Exception? Ended => Volatile.Read(ref _ended);

    /// <summary>Throws when a thread of the guest has ended it: the generated binding calls it before each WASI call of a guest with threads.</summary>
    public void ThrowIfEnded()
    {
        if (Volatile.Read(ref _ended) is { } e) throw new WasiEndedException(e);
    }

    private int EndedCode(Exception e) => e switch
    {
        WasiExitException x => x.ExitCode,
        WasiSignalException s => 128 + s.Signal,
        _ => throw new WasiEndedException(e),
    };

    /// <summary>Closes the files the guest left open (those no fork of it still has).</summary>
    public void Dispose()
    {
        KillCommands();
        CloseTable();
        GC.SuppressFinalize(this);
    }

    /// <summary>Leaves the fork family and closes the descriptors no other process of it has.</summary>
    private void CloseTable()
    {
        ReleaseAllRecordLocks();
        List<Descriptor> closing = [];
        lock (_lock)
        {
            _family.Remove(this);
            foreach (var d in _fds.Where(d => d != null).Distinct(ReferenceEqualityComparer.Instance))
                if (((Descriptor)d!).Holds == 0 && !InFamilyLocked((Descriptor)d)) closing.Add((Descriptor)d);
            _fds.Clear();
        }
        foreach (var d in closing) Close(d);
    }

    /// <summary>Whether a table of the fork family has <paramref name="d"/>.</summary>
    private bool InFamilyLocked(Descriptor d)
    {
        foreach (var w in _family)
            foreach (var x in w._fds)
                if (ReferenceEquals(x, d)) return true;
        return false;
    }

    // ------------------------------------------------------------------ constants

    private const int Success = (int)WasiErrno.Success;
    private const int Fault = (int)WasiErrno.Fault;
    private const int Badf = (int)WasiErrno.Badf;
    private const int Inval = (int)WasiErrno.Inval;

    /// <summary>Every right of preview1 (bits 0 to 29).</summary>
    public const ulong RightsAll = (1UL << 30) - 1;
    private const ulong RightFdRead = 1UL << 1;
    private const ulong RightFdWrite = 1UL << 6;
    private const ulong DirRights = RightsAll & ~(RightFdRead | RightFdWrite | (1UL << 2) | (1UL << 5));

    private const ushort FdflagAppend = 1;

    // ------------------------------------------------------------------ descriptors

    private abstract class Descriptor
    {
        public ulong RightsBase = RightsAll, RightsInheriting = RightsAll;
        public ushort Flags;
        /// <summary>How many users outside the table hold it open, such as the pumps of a command's streams.</summary>
        public int Holds;
        public abstract WasiFileType Type { get; }
    }

    private sealed class StreamDescriptor(Stream? input, Stream? output) : Descriptor
    {
        public readonly Stream? Input = input;
        public readonly Stream? Output = output;
        /// <summary>The type the guest sees: a character device for the standard streams, unknown for a pipe.</summary>
        public WasiFileType Kind = WasiFileType.CharacterDevice;
        /// <summary>Whether the descriptor's close disposes the streams (a pipe's ends).</summary>
        public bool Owned;
        /// <summary>The host's descriptor of the stream, of a standard stream of <see cref="WasiConfig.FromHost"/>; -1 for none.</summary>
        public int HostFd = -1;
        public override WasiFileType Type => Kind;

        /// <summary>
        /// Reads <see cref="Input"/> ahead on a thread of its own, once the guest has polled it:
        /// a <see cref="Stream"/> cannot tell whether a read would wait. From then on every read
        /// of the descriptor goes through it.
        /// </summary>
        public InputPump? Pump;

        public InputPump StartPump()
        {
            lock (this) return Pump ??= new InputPump(Input!);
        }

        public int Read(Span<byte> buffer)
        {
            int got = Pump is { } p ? p.Read(buffer) : Input!.Read(buffer);
            if (Pipe is { } traffic) Interlocked.Add(ref traffic.Taken, got);
            return got;
        }

        /// <summary>What the guest wrote into the pipe this descriptor is an end of; null for other streams.</summary>
        public PipeTraffic? Pipe;

        /// <summary>
        /// Whether a read would not wait, and how many bytes it would find. The pump reads the
        /// pipe on a thread of its own, so what the guest has just written (or the end of the
        /// pipe it has just closed) may not have reached it: for a pipe this waits until the pump
        /// has caught up with the guest's own writes, which are already in the pipe.
        /// </summary>
        public bool Ready(out ulong available)
        {
            var pump = StartPump();
            if (Pipe is { } traffic) pump.CatchUp(traffic);
            return pump.Ready(out available);
        }
    }

    /// <summary>The guest's writes to a pipe of <c>pipe</c>, shared by its two ends.</summary>
    private sealed class PipeTraffic
    {
        /// <summary>
        /// What a pipe holds before a non-blocking write to it fails with EAGAIN, as a pipe of
        /// Linux does. The host's own limit differs by system and is not used: such a write
        /// reads the pipe ahead (the read end's pump), so that it never waits in the host.
        /// </summary>
        public const long Capacity = 65536;

        /// <summary>The bytes written through the write end.</summary>
        public long Written;
        /// <summary>The bytes read through the read end.</summary>
        public long Taken;
        /// <summary>The read end, until it is closed.</summary>
        public volatile StreamDescriptor? Reader;

        /// <summary>How many bytes a non-blocking write may add now.</summary>
        public long Room => Capacity - (Interlocked.Read(ref Written) - Interlocked.Read(ref Taken));
        /// <summary>Whether the write end is closed, so that the end of the pipe is on its way to the reader.</summary>
        public volatile bool Closed;
    }

    private sealed class InputPump
    {
        private readonly object _lock = new();
        private readonly Queue<byte[]> _chunks = new();
        private int _offset; // into the first chunk
        private bool _eof;
        private bool _abandoned;
        private long _pumped; // bytes taken from the stream
        private readonly Stream _input;

        public readonly ManualResetEventSlim Changed = new(false);

        public InputPump(Stream input)
        {
            _input = input;
            var t = new Thread(() =>
            {
                var buf = new byte[4096];
                while (true)
                {
                    int n;
                    try
                    {
                        n = input.Read(buf);
                    }
                    catch (Exception)
                    {
                        n = 0;
                    }
                    bool abandoned;
                    lock (_lock)
                    {
                        abandoned = _abandoned;
                        if (n == 0 || abandoned) _eof = true;
                        else _chunks.Enqueue(buf.AsSpan(0, n).ToArray());
                        _pumped += n;
                        Monitor.PulseAll(_lock);
                    }
                    Changed.Set();
                    if (abandoned) input.Dispose();
                    if (n == 0 || abandoned) return;
                }
            })
            { IsBackground = true, Name = "wasi stdin" };
            t.Start();
        }

        /// <summary>
        /// The descriptor is closed: the stream is disposed, now if the pump has reached its
        /// end, else by the pump when the read it waits in returns.
        /// </summary>
        public void Abandon()
        {
            lock (_lock)
            {
                if (!_eof)
                {
                    _abandoned = true;
                    return;
                }
            }
            _input.Dispose();
        }

        /// <summary>
        /// Waits until what the guest wrote into the pipe, and its end once the write end is
        /// closed, has come out of the stream. Both are in the pipe already, so the wait ends.
        /// </summary>
        public void CatchUp(PipeTraffic traffic)
        {
            long written = Interlocked.Read(ref traffic.Written);
            bool closed = traffic.Closed;
            lock (_lock)
            {
                while (!_eof && (_pumped < written || closed)) Monitor.Wait(_lock);
            }
        }

        /// <summary>Whether a read would not wait, and how many bytes it would find.</summary>
        public bool Ready(out ulong available)
        {
            lock (_lock)
            {
                available = (ulong)(_chunks.Sum(c => (long)c.Length) - _offset);
                return available > 0 || _eof;
            }
        }

        public int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            lock (_lock)
            {
                while (_chunks.Count == 0 && !_eof) Monitor.Wait(_lock);
                int got = 0;
                while (got < buffer.Length && _chunks.Count > 0)
                {
                    var c = _chunks.Peek();
                    int n = Math.Min(c.Length - _offset, buffer.Length - got);
                    c.AsSpan(_offset, n).CopyTo(buffer[got..]);
                    got += n;
                    _offset += n;
                    if (_offset == c.Length)
                    {
                        _chunks.Dequeue();
                        _offset = 0;
                    }
                }
                if (_chunks.Count == 0 && !_eof) Changed.Reset();
                return got;
            }
        }
    }

    private sealed class FileDescriptor(IWasiFile file, bool canRead, bool canWrite) : Descriptor
    {
        public readonly IWasiFile File = file;
        public readonly bool CanRead = canRead, CanWrite = canWrite;
        public ulong Position;
        /// <summary>The type the guest sees: a regular file, or a character device (a terminal, <c>/dev/null</c>).</summary>
        public WasiFileType Kind = WasiFileType.RegularFile;
        public override WasiFileType Type => Kind;
    }

    private sealed class DirectoryDescriptor(IWasiFileSystem fs, string path, string? preopen, string? root) : Descriptor
    {
        public readonly IWasiFileSystem Fs = fs;
        public readonly string Path = path;
        public readonly string? Preopen = preopen;
        /// <summary>
        /// The guest's absolute path of the file system's root (its preopen's name without a
        /// trailing slash, so "" for "/"), by which an absolute link target is found in it;
        /// null when the preopen's name is not an absolute path.
        /// </summary>
        public readonly string? Root = root;
        public override WasiFileType Type => WasiFileType.Directory;
    }

    /// <summary>Releases what a descriptor holds. See <see cref="Drop"/>.</summary>
    private static void Close(Descriptor? d)
    {
        switch (d)
        {
            case FileDescriptor f: f.File.Dispose(); break;
            case SocketDescriptor s: s.Socket.Dispose(); break;
            case StreamDescriptor { Owned: true } p:
                // A pump may be waiting in a read of the stream, and disposing a pipe then waits
                // for that read, which ends only with the write end: the pump disposes it.
                if (p.Pump is { } pump) pump.Abandon();
                else p.Input?.Dispose();
                p.Output?.Dispose();
                if (p is { Input: not null, Pipe: { } read }) read.Reader = null;
                // The write end of a pipe: its end is now on its way to the reader.
                if (p is { Output: not null, Pipe: { } traffic }) traffic.Closed = true;
                break;
        }
    }

    /// <summary>
    /// Releases a descriptor taken out of a slot once no other slot has it: a duplicate
    /// (<c>fd_dup</c>) shares the open file, its offset included, and the file closes with the
    /// last slot that has it.
    /// </summary>
    private void Drop(Descriptor? d)
    {
        if (d == null) return;
        ReleaseRecordLocks(d);
        lock (_lock)
        {
            if (d.Holds > 0 || InFamilyLocked(d)) return;
        }
        ReleaseFlocks(d);
        Close(d);
    }

    /// <summary>Keeps a descriptor open outside the table until <see cref="Unhold"/>.</summary>
    private void Hold(Descriptor d)
    {
        lock (_lock) d.Holds++;
    }

    private void Unhold(Descriptor d)
    {
        lock (_lock) d.Holds--;
        Drop(d);
    }

    private Descriptor? Get(int fd)
    {
        lock (_lock) return (uint)fd < (uint)_fds.Count ? _fds[fd] : null;
    }

    private int Add(Descriptor d)
    {
        lock (_lock)
        {
            int i = _fds.IndexOf(null);
            if (i < 0)
            {
                i = _fds.Count;
                _fds.Add(d);
            }
            else
            {
                _fds[i] = d;
            }
            return i;
        }
    }

    // ------------------------------------------------------------------ guest memory

    /// <summary>
    /// The width of the guest's pointers and of <c>__wasi_size_t</c>: 4 bytes for a memory32
    /// guest, 8 for a memory64 one. The words of the structures that hold them (iovecs, prestat)
    /// and the sizes the functions write back have this width too.
    /// </summary>
    private readonly record struct Abi(int Word)
    {
        public static readonly Abi Wasm32 = new(4);
        public static readonly Abi Wasm64 = new(8);

        public ulong Read(ReadOnlySpan<byte> b) => Word == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(b) : BinaryPrimitives.ReadUInt64LittleEndian(b);

        public void Put(Span<byte> b, ulong v)
        {
            if (Word == 4) BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)v);
            else BinaryPrimitives.WriteUInt64LittleEndian(b, v);
        }
    }

    /// <summary>The bytes [addr, addr+len) of the guest's memory, or false when they are not all in it.</summary>
    protected static unsafe bool TryBytes(LinearMemory? memory, ulong addr, ulong len, out Span<byte> span)
    {
        span = default;
        if (memory == null || len > int.MaxValue || !memory.TryCheck(addr, len)) return false;
        span = new Span<byte>(memory.Base + addr, (int)len);
        return true;
    }

    private static bool TryReadString(LinearMemory memory, ulong addr, ulong len, out string s)
    {
        s = "";
        if (!TryBytes(memory, addr, len, out var b)) return false;
        s = Encoding.UTF8.GetString(b);
        return true;
    }

    private static void U32(Span<byte> b, int off, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b[off..], v);

    private static void U64(Span<byte> b, int off, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(b[off..], v);

    private static bool WriteU32(LinearMemory memory, ulong addr, uint v)
    {
        if (!TryBytes(memory, addr, 4, out var b)) return false;
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        return true;
    }

    private static bool WriteU64(LinearMemory memory, ulong addr, ulong v)
    {
        if (!TryBytes(memory, addr, 8, out var b)) return false;
        BinaryPrimitives.WriteUInt64LittleEndian(b, v);
        return true;
    }

    /// <summary>Writes a size (or pointer) of the guest's width.</summary>
    private static bool WriteWord(LinearMemory memory, Abi abi, ulong addr, ulong v)
    {
        if (!TryBytes(memory, addr, (ulong)abi.Word, out var b)) return false;
        abi.Put(b, v);
        return true;
    }

    /// <summary>Whether a word of the guest's width at <paramref name="addr"/> is in its memory.</summary>
    private static bool HasWord(LinearMemory memory, Abi abi, ulong addr) => TryBytes(memory, addr, (ulong)abi.Word, out _);

    /// <summary>The buffers of an iovec or ciovec array: (pointer, length) pairs of the guest's width.</summary>
    private static bool TryIovecs(LinearMemory memory, Abi abi, ulong iovs, ulong count, out List<(ulong Addr, ulong Len)> list)
    {
        list = [];
        int entry = 2 * abi.Word;
        if (count > int.MaxValue / (ulong)entry || !TryBytes(memory, iovs, count * (ulong)entry, out var a)) return false;
        for (int i = 0; i < (int)count; i++)
        {
            ulong p = abi.Read(a[(entry * i)..]);
            ulong n = abi.Read(a[(entry * i + abi.Word)..]);
            if (!TryBytes(memory, p, n, out _)) return false;
            list.Add((p, n));
        }
        return true;
    }

    // ------------------------------------------------------------------ args, environ

    private static int SizesGet(LinearMemory memory, Abi abi, byte[][] items, ulong count, ulong size)
    {
        if (!HasWord(memory, abi, count) || !HasWord(memory, abi, size)) return Fault;
        WriteWord(memory, abi, count, (ulong)items.Length);
        WriteWord(memory, abi, size, (ulong)items.Sum(a => (long)a.Length));
        return Success;
    }

    private static int ItemsGet(LinearMemory memory, Abi abi, byte[][] items, ulong ptrs, ulong buf)
    {
        if (!TryBytes(memory, ptrs, (ulong)items.Length * (ulong)abi.Word, out var p)) return Fault;
        if (!TryBytes(memory, buf, (ulong)items.Sum(a => (long)a.Length), out var b)) return Fault;
        ulong at = buf;
        int off = 0;
        for (int i = 0; i < items.Length; i++)
        {
            abi.Put(p[(abi.Word * i)..], at);
            items[i].CopyTo(b[off..]);
            at += (ulong)items[i].Length;
            off += items[i].Length;
        }
        return Success;
    }

    private int Do_args_sizes_get(LinearMemory memory, Abi abi, ulong argc, ulong argvBufSize) => SizesGet(memory, abi, _args, argc, argvBufSize);

    private int Do_args_get(LinearMemory memory, Abi abi, ulong argv, ulong argvBuf) => ItemsGet(memory, abi, _args, argv, argvBuf);

    private int Do_environ_sizes_get(LinearMemory memory, Abi abi, ulong count, ulong bufSize) => SizesGet(memory, abi, _env, count, bufSize);

    private int Do_environ_get(LinearMemory memory, Abi abi, ulong environ, ulong environBuf) => ItemsGet(memory, abi, _env, environ, environBuf);

    // ------------------------------------------------------------------ clocks, random, process

    private const int ClockRealtime = 0, ClockMonotonic = 1, ClockProcessCpu = 2, ClockThreadCpu = 3;

    /// <summary>The time of a clock in nanoseconds, or null for a clock that does not exist.</summary>
    protected virtual ulong? ClockNow(int id) => id switch
    {
        ClockRealtime => (ulong)Math.Max(0, (Config.TimeProvider.GetUtcNow() - DateTimeOffset.UnixEpoch).Ticks) * 100,
        ClockMonotonic or ClockProcessCpu or ClockThreadCpu => (ulong)Config.TimeProvider.GetElapsedTime(_start).Ticks * 100,
        _ => null,
    };

    private int Do_clock_res_get(LinearMemory memory, Abi abi, int id, ulong resolution)
    {
        if ((uint)id > ClockThreadCpu) return Inval;
        return WriteU64(memory, resolution, 100) ? Success : Fault;
    }

    private int Do_clock_time_get(LinearMemory memory, Abi abi, int id, long precision, ulong time)
    {
        if (ClockNow(id) is not { } now) return Inval;
        return WriteU64(memory, time, now) ? Success : Fault;
    }

    private int Do_random_get(LinearMemory memory, Abi abi, ulong buf, ulong bufLen)
    {
        if (!TryBytes(memory, buf, bufLen, out var b)) return Fault;
        if (Config.Random is { } r)
        {
            lock (r) r.NextBytes(b);
        }
        else
        {
            RandomNumberGenerator.Fill(b);
        }
        return Success;
    }

    /// <summary>Ends the guest: throws <see cref="WasiExitException"/>, which <see cref="Run"/> catches.</summary>
    private void Do_proc_exit(LinearMemory memory, Abi abi, int code) => throw new WasiExitException(code);

    /// <summary>
    /// Raises a WASI signal (0 to 30) in the guest. A signal the guest handles through the POSIX
    /// extension is left pending for it; otherwise it takes its default action: the ones ignored by
    /// default (SIGCHLD, SIGURG, SIGWINCH) and the ones that stop or continue a process, which
    /// cannot stop a guest, do nothing; any other ends the guest with <see cref="WasiSignalException"/>.
    /// Signal 0 does nothing.
    /// </summary>
    private int Do_proc_raise(LinearMemory memory, Abi abi, int signal)
    {
        if ((uint)signal > 30) return Inval;
        if (signal == 0) return Success;
        return PostSignal(LinuxSignal(signal), synchronous: true);
    }

    // WASI numbering: SIGCHLD 16, SIGCONT 17, SIGSTOP 18, SIGTSTP 19, SIGTTIN 20, SIGTTOU 21, SIGURG 22, SIGWINCH 27.
    private const uint DefaultIgnoredSignals = 1u << 16 | 1u << 17 | 1u << 18 | 1u << 19 | 1u << 20 | 1u << 21 | 1u << 22 | 1u << 27;

    /// <summary>The Linux number of a WASI signal: WASI has no SIGSTKFLT (Linux 16), so the ones past it are one apart.</summary>
    private static int LinuxSignal(int wasi) => wasi < 16 ? wasi : wasi + 1;

    private int Do_sched_yield(LinearMemory memory, Abi abi)
    {
        Thread.Yield();
        return Success;
    }

    /// <summary>Waits <paramref name="ns"/> nanoseconds by the timers of <see cref="WasiConfig.TimeProvider"/>.</summary>
    protected virtual void Sleep(ulong ns)
    {
        // Task.Delay takes at most uint.MaxValue - 1 milliseconds.
        var span = TimeSpan.FromTicks((long)Math.Min(ns / 100, (ulong)TimeSpan.FromMilliseconds(uint.MaxValue - 1).Ticks));
        if (ns % 100 != 0 && span.Ticks < long.MaxValue) span += TimeSpan.FromTicks(1);
        Task.Delay(span, Config.TimeProvider).GetAwaiter().GetResult();
    }
}

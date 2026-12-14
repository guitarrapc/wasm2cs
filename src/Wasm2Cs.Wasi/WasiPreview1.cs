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

    private readonly object _lock = new();
    private readonly List<Descriptor?> _fds = [];
    private readonly byte[][] _args;
    private readonly byte[][] _env;
    private readonly long _start;

    public WasiPreview1(WasiConfig? config = null)
    {
        Config = config ?? new WasiConfig();
        _args = [.. Config.Args.Select(Utf8Z)];
        _env = [.. Config.Environment.Select(Utf8Z)];
        _start = Config.TimeProvider.GetTimestamp();
        _fds.Add(new StreamDescriptor(Config.Stdin ?? Stream.Null, null));
        _fds.Add(new StreamDescriptor(null, Config.Stdout ?? Stream.Null));
        _fds.Add(new StreamDescriptor(null, Config.Stderr ?? Stream.Null));
        foreach (var p in Config.Preopens)
            _fds.Add(new DirectoryDescriptor(p.FileSystem, "", p.GuestPath) { RightsBase = DirRights, RightsInheriting = RightsAll });
        // Sockets come after the directories: wasi-libc looks for preopened directories from fd 3
        // up and stops at the first descriptor that is none.
        foreach (var sock in Config.Sockets)
            _fds.Add(new SocketDescriptor(sock) { RightsBase = SocketRights, RightsInheriting = SocketRights });
    }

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

    /// <summary>Closes the files the guest left open.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var d in _fds) Close(d);
            _fds.Clear();
        }
        GC.SuppressFinalize(this);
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
        public abstract WasiFileType Type { get; }
    }

    private sealed class StreamDescriptor(Stream? input, Stream? output) : Descriptor
    {
        public readonly Stream? Input = input;
        public readonly Stream? Output = output;
        public override WasiFileType Type => WasiFileType.CharacterDevice;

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

        public int Read(Span<byte> buffer) => Pump is { } p ? p.Read(buffer) : Input!.Read(buffer);
    }

    private sealed class InputPump
    {
        private readonly object _lock = new();
        private readonly Queue<byte[]> _chunks = new();
        private int _offset; // into the first chunk
        private bool _eof;

        public readonly ManualResetEventSlim Changed = new(false);

        public InputPump(Stream input)
        {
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
                    lock (_lock)
                    {
                        if (n == 0) _eof = true;
                        else _chunks.Enqueue(buf.AsSpan(0, n).ToArray());
                        Monitor.PulseAll(_lock);
                    }
                    Changed.Set();
                    if (n == 0) return;
                }
            })
            { IsBackground = true, Name = "wasi stdin" };
            t.Start();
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
        public override WasiFileType Type => WasiFileType.RegularFile;
    }

    private sealed class DirectoryDescriptor(IWasiFileSystem fs, string path, string? preopen) : Descriptor
    {
        public readonly IWasiFileSystem Fs = fs;
        public readonly string Path = path;
        public readonly string? Preopen = preopen;
        public override WasiFileType Type => WasiFileType.Directory;
    }

    /// <summary>Releases what a descriptor holds once no slot of the table has it.</summary>
    private static void Close(Descriptor? d)
    {
        switch (d)
        {
            case FileDescriptor f: f.File.Dispose(); break;
            case SocketDescriptor s: s.Socket.Dispose(); break;
        }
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

    /// <summary>The bytes [addr, addr+len) of the guest's memory, or false when they are not all in it.</summary>
    protected static unsafe bool TryBytes(LinearMemory? memory, int addr, int len, out Span<byte> span) =>
        TryBytes(memory, (uint)addr, (uint)len, out span);

    protected static unsafe bool TryBytes(LinearMemory? memory, uint addr, uint len, out Span<byte> span)
    {
        span = default;
        if (memory == null || len > int.MaxValue || !memory.TryCheck(addr, len)) return false;
        span = new Span<byte>(memory.Base + addr, (int)len);
        return true;
    }

    private static bool TryReadString(LinearMemory memory, int addr, int len, out string s)
    {
        s = "";
        if (!TryBytes(memory, addr, len, out var b)) return false;
        s = Encoding.UTF8.GetString(b);
        return true;
    }

    private static void U32(Span<byte> b, int off, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b[off..], v);

    private static void U64(Span<byte> b, int off, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(b[off..], v);

    private static bool WriteU32(LinearMemory memory, int addr, uint v)
    {
        if (!TryBytes(memory, addr, 4, out var b)) return false;
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        return true;
    }

    private static bool WriteU64(LinearMemory memory, int addr, ulong v)
    {
        if (!TryBytes(memory, addr, 8, out var b)) return false;
        BinaryPrimitives.WriteUInt64LittleEndian(b, v);
        return true;
    }

    /// <summary>The buffers of an iovec or ciovec array.</summary>
    private static bool TryIovecs(LinearMemory memory, int iovs, int count, out List<(uint Addr, uint Len)> list)
    {
        list = [];
        if ((uint)count > int.MaxValue / 8 || !TryBytes(memory, (uint)iovs, (uint)count * 8U, out var a)) return false;
        for (int i = 0; i < count; i++)
        {
            uint p = BinaryPrimitives.ReadUInt32LittleEndian(a[(8 * i)..]);
            uint n = BinaryPrimitives.ReadUInt32LittleEndian(a[(8 * i + 4)..]);
            if (!TryBytes(memory, p, n, out _)) return false;
            list.Add((p, n));
        }
        return true;
    }

    // ------------------------------------------------------------------ args, environ

    private static int SizesGet(LinearMemory memory, byte[][] items, int count, int size)
    {
        if (!TryBytes(memory, count, 4, out _) || !TryBytes(memory, size, 4, out _)) return Fault;
        WriteU32(memory, count, (uint)items.Length);
        WriteU32(memory, size, (uint)items.Sum(a => a.Length));
        return Success;
    }

    private static int ItemsGet(LinearMemory memory, byte[][] items, int ptrs, int buf)
    {
        if (!TryBytes(memory, (uint)ptrs, (uint)items.Length * 4, out var p)) return Fault;
        if (!TryBytes(memory, (uint)buf, (uint)items.Sum(a => a.Length), out var b)) return Fault;
        uint at = (uint)buf;
        int off = 0;
        for (int i = 0; i < items.Length; i++)
        {
            U32(p, 4 * i, at);
            items[i].CopyTo(b[off..]);
            at += (uint)items[i].Length;
            off += items[i].Length;
        }
        return Success;
    }

    public virtual int args_sizes_get(LinearMemory memory, int argc, int argvBufSize) => SizesGet(memory, _args, argc, argvBufSize);

    public virtual int args_get(LinearMemory memory, int argv, int argvBuf) => ItemsGet(memory, _args, argv, argvBuf);

    public virtual int environ_sizes_get(LinearMemory memory, int count, int bufSize) => SizesGet(memory, _env, count, bufSize);

    public virtual int environ_get(LinearMemory memory, int environ, int environBuf) => ItemsGet(memory, _env, environ, environBuf);

    // ------------------------------------------------------------------ clocks, random, process

    private const int ClockRealtime = 0, ClockMonotonic = 1, ClockProcessCpu = 2, ClockThreadCpu = 3;

    /// <summary>The time of a clock in nanoseconds, or null for a clock that does not exist.</summary>
    protected virtual ulong? ClockNow(int id) => id switch
    {
        ClockRealtime => (ulong)Math.Max(0, (Config.TimeProvider.GetUtcNow() - DateTimeOffset.UnixEpoch).Ticks) * 100,
        ClockMonotonic or ClockProcessCpu or ClockThreadCpu => (ulong)Config.TimeProvider.GetElapsedTime(_start).Ticks * 100,
        _ => null,
    };

    public virtual int clock_res_get(LinearMemory memory, int id, int resolution)
    {
        if ((uint)id > ClockThreadCpu) return Inval;
        return WriteU64(memory, resolution, 100) ? Success : Fault;
    }

    public virtual int clock_time_get(LinearMemory memory, int id, long precision, int time)
    {
        if (ClockNow(id) is not { } now) return Inval;
        return WriteU64(memory, time, now) ? Success : Fault;
    }

    public virtual int random_get(LinearMemory memory, int buf, int bufLen)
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
    public virtual void proc_exit(LinearMemory memory, int code) => throw new WasiExitException(code);

    /// <summary>
    /// Raises a WASI signal (0 to 30) in the guest. preview1 has no handlers, so the signal takes
    /// its default action: the ones ignored by default (SIGCHLD, SIGURG, SIGWINCH) and the ones that
    /// stop or continue a process, which cannot stop a guest, do nothing; any other ends the guest
    /// with <see cref="WasiSignalException"/>. Signal 0 does nothing.
    /// </summary>
    public virtual int proc_raise(LinearMemory memory, int signal)
    {
        if ((uint)signal > 30) return Inval;
        if (signal == 0 || (DefaultIgnoredSignals & (1u << signal)) != 0) return Success;
        throw new WasiSignalException(LinuxSignal(signal));
    }

    // WASI numbering: SIGCHLD 16, SIGCONT 17, SIGSTOP 18, SIGTSTP 19, SIGTTIN 20, SIGTTOU 21, SIGURG 22, SIGWINCH 27.
    private const uint DefaultIgnoredSignals = 1u << 16 | 1u << 17 | 1u << 18 | 1u << 19 | 1u << 20 | 1u << 21 | 1u << 22 | 1u << 27;

    /// <summary>The Linux number of a WASI signal: WASI has no SIGSTKFLT (Linux 16), so the ones past it are one apart.</summary>
    private static int LinuxSignal(int wasi) => wasi < 16 ? wasi : wasi + 1;

    public virtual int sched_yield(LinearMemory memory)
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

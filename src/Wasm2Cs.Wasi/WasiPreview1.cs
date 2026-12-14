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
/// <c>sock_shutdown</c> of sockets the host preopens; this class preopens none, so they fail with
/// <see cref="WasiErrno.NotSock"/> or <see cref="WasiErrno.Badf"/>. <c>proc_raise</c> fails with
/// <see cref="WasiErrno.NoSys"/>.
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
    }

    private static byte[] Utf8Z(string s)
    {
        var b = new byte[Encoding.UTF8.GetByteCount(s) + 1];
        Encoding.UTF8.GetBytes(s, b);
        return b;
    }

    /// <summary>
    /// Runs the guest's entry point (such as <c>_start</c>) and returns its exit code: the code it
    /// passed to <c>proc_exit</c>, or 0 when it returned.
    /// </summary>
    public int Run(Action start)
    {
        ArgumentNullException.ThrowIfNull(start);
        try
        {
            start();
            return 0;
        }
        catch (WasiExitException e)
        {
            return e.ExitCode;
        }
    }

    /// <summary>Closes the files the guest left open.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var d in _fds) (d as FileDescriptor)?.File.Dispose();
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

    public virtual int proc_raise(LinearMemory memory, int signal) => (int)WasiErrno.NoSys;

    public virtual int sched_yield(LinearMemory memory)
    {
        Thread.Yield();
        return Success;
    }

    // ------------------------------------------------------------------ poll

    private const byte EventClock = 0, EventFdRead = 1, EventFdWrite = 2;

    public virtual int poll_oneoff(LinearMemory memory, int input, int output, int nsubscriptions, int nevents)
    {
        if (nsubscriptions <= 0) return Inval;
        uint n = (uint)nsubscriptions;
        if (n > int.MaxValue / 48) return Inval;
        if (!TryBytes(memory, (uint)input, n * 48, out var subs)) return Fault;
        if (!TryBytes(memory, (uint)output, n * 32, out _)) return Fault;
        if (!TryBytes(memory, nevents, 4, out _)) return Fault;

        // Each subscription's event, as far as known now: (userdata, errno, type, nbytes), and the
        // clocks still to wait for.
        var events = new List<(ulong UserData, ushort Errno, byte Type, ulong NBytes)>();
        var clocks = new List<(ulong UserData, ulong Wait)>();
        for (int i = 0; i < (int)n; i++)
        {
            var s = subs.Slice(48 * i, 48);
            ulong userdata = BinaryPrimitives.ReadUInt64LittleEndian(s);
            byte tag = s[8];
            switch (tag)
            {
                case EventClock:
                    {
                        int id = (int)BinaryPrimitives.ReadUInt32LittleEndian(s[16..]);
                        ulong timeout = BinaryPrimitives.ReadUInt64LittleEndian(s[24..]);
                        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(s[40..]);
                        if (ClockNow(id) is not { } now)
                        {
                            events.Add((userdata, (ushort)WasiErrno.Inval, tag, 0));
                            break;
                        }
                        ulong wait = (flags & 1) != 0 ? (timeout > now ? timeout - now : 0) : timeout;
                        clocks.Add((userdata, wait));
                        break;
                    }
                case EventFdRead or EventFdWrite:
                    {
                        int fd = (int)BinaryPrimitives.ReadUInt32LittleEndian(s[16..]);
                        var d = Get(fd);
                        if (d == null)
                        {
                            events.Add((userdata, (ushort)WasiErrno.Badf, tag, 0));
                            break;
                        }
                        ulong nbytes = 0;
                        if (tag == EventFdRead && d is FileDescriptor f && f.File.GetSize(out var size) == WasiErrno.Success)
                            nbytes = size > f.Position ? size - f.Position : 0;
                        // Files and streams are always ready; a read of a stream may block.
                        events.Add((userdata, 0, tag, nbytes));
                        break;
                    }
                default:
                    return Inval;
            }
        }

        if (clocks.Count > 0)
        {
            ulong min = clocks.Min(c => c.Wait);
            if (events.Count == 0 && min > 0) Sleep(min);
            if (events.Count == 0 || min == 0)
                foreach (var c in clocks)
                    if (c.Wait <= min) events.Add((c.UserData, 0, EventClock, 0));
        }

        TryBytes(memory, (uint)output, (uint)events.Count * 32, out var o);
        o.Clear();
        for (int i = 0; i < events.Count; i++)
        {
            var e = o.Slice(32 * i, 32);
            U64(e, 0, events[i].UserData);
            BinaryPrimitives.WriteUInt16LittleEndian(e[8..], events[i].Errno);
            e[10] = events[i].Type;
            U64(e, 16, events[i].NBytes);
        }
        WriteU32(memory, nevents, (uint)events.Count);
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

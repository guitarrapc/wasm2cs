using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

// The POSIX extension's processes and signals.
//
// Commands: the guest starts commands of the host (posix_spawn, exec) when
// WasiConfig.AllowCommand allows them, and knows each by a pid token from 4194304 up, above every
// pid a host hands out. A command's standard streams are the guest's descriptors, pumped to and
// from the host process's pipes. The guest waits for its commands (waitpid, wait) and signals
// them (kill).
//
// Signals use Linux numbering. The guest's C library reports the signals it handles, ignores and
// blocks (proc_signal_dispositions) and the word each thread polls (proc_signal_register); a
// signal it handles is left pending, the word set, and the thread takes it (proc_signal_take).
// One that it neither handles nor ignores takes its default action: nothing for SIGCHLD, SIGCONT,
// SIGURG, SIGWINCH and the stop signals (a guest cannot stop), the end of the guest for the others.
//
// The process is a sandbox's: the ids start as WasiConfig.Identity's (changes: PosixCreds.cs),
// and the process group and session are the guest's own bookkeeping.
public partial class WasiPreview1
{
    // ------------------------------------------------------------------ signals

    private const int SigKill = 9, SigAlrm = 14, SigChld = 17, SigStop = 19;
    private static ulong SigBit(int sig) => 1UL << (sig - 1);

    /// <summary>The signals whose default action is to do nothing: CHLD, CONT, STOP, TSTP, TTIN, TTOU, URG, WINCH.</summary>
    private static readonly ulong s_defaultIgnored =
        SigBit(17) | SigBit(18) | SigBit(19) | SigBit(20) | SigBit(21) | SigBit(22) | SigBit(23) | SigBit(28);

    private readonly object _sigLock = new();
    private ulong _sigHandled, _sigIgnored, _sigPending;
    private readonly Dictionary<int, ulong> _sigBlocked = [];
    private readonly Dictionary<int, (LinearMemory Memory, ulong Addr)> _sigWords = [];

    private static bool IsSignal(int sig) => sig is >= 1 and <= 64;

    /// <summary>Set while a signal the guest handles is pending: it wakes the calls that wait.</summary>
    private readonly ManualResetEventSlim _sigWake = new(false);

    /// <summary>
    /// Whether a signal the guest handles is pending and not blocked by the calling thread: a call
    /// that waits ends with <c>EINTR</c> then, for the guest to run the handler.
    /// </summary>
    private bool Interrupted()
    {
        lock (_sigLock) return (_sigPending & ~_sigBlocked.GetValueOrDefault(Environment.CurrentManagedThreadId)) != 0;
    }

    /// <summary>
    /// Waits for one of <paramref name="handles"/>, at most <paramref name="timeout"/>, or until a
    /// signal interrupts the wait (true). Ends the call when another thread ended the guest.
    /// </summary>
    private bool WaitInterruptible(WaitHandle[] handles, TimeSpan timeout)
    {
        if (Interrupted()) return true;
        bool wakeable;
        lock (_sigLock) wakeable = _sigPending == 0; // the event is set already for one the thread blocks
        var all = wakeable ? [.. handles, _sigWake.WaitHandle, _endedEvent.WaitHandle] : handles.Append(_endedEvent.WaitHandle).ToArray();
        if (!wakeable && timeout > TimeSpan.FromMilliseconds(50)) timeout = TimeSpan.FromMilliseconds(50);
        WaitHandle.WaitAny(all, timeout);
        ThrowIfEnded();
        return Interrupted();
    }

    /// <summary>Whether the guest has handlers for signals (its C library reported them).</summary>
    private bool HandlesSignals
    {
        get
        {
            lock (_sigLock) return _sigHandled != 0;
        }
    }

    private void ResetWakeLocked()
    {
        if (_sigPending == 0) _sigWake.Reset();
    }

    /// <summary>
    /// Posts a signal (Linux numbering) to the guest: pending for a handler, nothing when it is
    /// ignored, and otherwise its default action. A signal that ends the guest throws
    /// <see cref="WasiSignalException"/> when <paramref name="synchronous"/> (the guest's own
    /// thread raised it), and ends the guest with <see cref="End"/> otherwise.
    /// </summary>
    private int PostSignal(int sig, bool synchronous)
    {
        ulong bit = SigBit(sig);
        lock (_sigLock)
        {
            if (sig != SigKill && sig != SigStop)
            {
                if ((_sigHandled & bit) != 0)
                {
                    _sigPending |= bit;
                    WakeLocked(bit);
                    _sigWake.Set();
                    return Success;
                }
                if (((_sigIgnored | s_defaultIgnored) & bit) != 0) return Success;
            }
            else if (sig == SigStop)
            {
                return Success;
            }
        }
        var ex = new WasiSignalException(sig);
        if (synchronous) throw ex;
        End(ex);
        lock (_sigLock) WakeLocked(ulong.MaxValue);
        return Success;
    }

    /// <summary>Sets the word of each thread that does not block the signal, for it to take it.</summary>
    private unsafe void WakeLocked(ulong bit)
    {
        foreach (var (tid, (mem, addr)) in _sigWords)
        {
            if ((_sigBlocked.GetValueOrDefault(tid) & bit) == bit && bit != ulong.MaxValue) continue;
            if (TryBytes(mem, addr, 4, out var w))
                fixed (byte* p = w) Volatile.Write(ref *(int*)p, 1);
        }
    }

    private int Px_proc_signal_register(LinearMemory memory, Abi abi, ulong flagPtr)
    {
        if (!TryBytes(memory, flagPtr, 4, out _)) return Neg(WasiErrno.Fault);
        if (flagPtr % 4 != 0) return Neg(WasiErrno.Inval);
        int tid = Environment.CurrentManagedThreadId;
        lock (_sigLock)
        {
            if (_sigWords.TryGetValue(tid, out var w) && ReferenceEquals(w.Memory, memory) && w.Addr == flagPtr) return 1;
            _sigWords[tid] = (memory, flagPtr);
            if ((_sigPending & ~_sigBlocked.GetValueOrDefault(tid)) != 0) WakeLocked(_sigPending);
            return 0;
        }
    }

    private int Px_proc_signal_dispositions(LinearMemory memory, Abi abi, long handled, long ignored, long blocked)
    {
        ulong never = SigBit(SigKill) | SigBit(SigStop);
        lock (_sigLock)
        {
            _sigHandled = (ulong)handled & ~never;
            _sigIgnored = (ulong)ignored & ~never;
            _sigBlocked[Environment.CurrentManagedThreadId] = (ulong)blocked & ~never;
            // A pending signal that now has no effect is discarded.
            _sigPending &= _sigHandled;
            if (_sigPending != 0) WakeLocked(_sigPending);
            ResetWakeLocked();
        }
        return Success;
    }

    private int Px_proc_signal_ignored(LinearMemory memory, Abi abi, int sig) => 0;

    private int Px_proc_signal_take(LinearMemory memory, Abi abi, ulong maskPtr)
    {
        ThrowIfEnded();
        if (!TryBytes(memory, maskPtr, 8, out _)) return Neg(WasiErrno.Fault);
        lock (_sigLock)
        {
            ulong waiting = _sigPending;
            _sigPending &= _sigBlocked.GetValueOrDefault(Environment.CurrentManagedThreadId);
            ResetWakeLocked();
            WriteU64(memory, maskPtr, waiting);
        }
        return Success;
    }

    private void Px_proc_terminate(LinearMemory memory, Abi abi, int sig) => throw new WasiSignalException(sig);

    private ITimer? _itimer;
    private long _itimerDue, _itimerInterval; // timestamps of Config.TimeProvider; ns

    private int Px_proc_itimer(LinearMemory memory, Abi abi, int set, long value, long interval, ulong oldPtr)
    {
        if (!TryBytes(memory, oldPtr, 16, out _)) return Neg(WasiErrno.Fault);
        if (set != 0 && (value < 0 || interval < 0)) return Neg(WasiErrno.Inval);
        var tp = Config.TimeProvider;
        lock (_sigLock)
        {
            long now = tp.GetTimestamp();
            ulong left = 0;
            if (_itimer != null)
            {
                double ns = (double)(_itimerDue - now) * 1e9 / tp.TimestampFrequency;
                left = (ulong)Math.Max(1, ns);
            }
            WriteU64(memory, oldPtr, left);
            WriteU64(memory, oldPtr + 8, _itimer != null ? (ulong)_itimerInterval : 0);
            if (set == 0) return Success;
            _itimer?.Dispose();
            _itimer = null;
            if (value == 0) return Success;
            _itimerInterval = interval;
            _itimerDue = now + (long)(value / 1e9 * tp.TimestampFrequency);
            _itimer = tp.CreateTimer(_ => OnAlarm(), null, TimeSpan.FromTicks(Math.Max(1, value / 100)),
                interval == 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromTicks(Math.Max(1, interval / 100)));
        }
        return Success;
    }

    private void OnAlarm()
    {
        var tp = Config.TimeProvider;
        lock (_sigLock)
        {
            if (_itimerInterval == 0)
            {
                _itimer?.Dispose();
                _itimer = null;
            }
            else
            {
                _itimerDue = tp.GetTimestamp() + (long)(_itimerInterval / 1e9 * tp.TimestampFrequency);
            }
        }
        PostSignal(SigAlrm, synchronous: false);
    }

    // ------------------------------------------------------------------ ids, groups, times

    private int _pgid = -1, _sid = -1;
    private readonly int _pid, _ppid;
    private int OwnPid => _pid;
    private int Pgid => _pgid < 0 ? OwnPid : _pgid;

    private int Px_proc_ids(LinearMemory memory, Abi abi, ulong outPtr)
    {
        if (!TryBytes(memory, outPtr, 24, out var o)) return Neg(WasiErrno.Fault);
        int uid, euid, gid, egid;
        lock (_credLock)
        {
            var ids = IdsLocked();
            (uid, euid, gid, egid) = (ids[0], ids[1], ids[3], ids[4]);
        }
        U32(o, 0, (uint)_pid);
        U32(o, 4, (uint)_ppid);
        U32(o, 8, (uint)uid);
        U32(o, 12, (uint)euid);
        U32(o, 16, (uint)gid);
        U32(o, 20, (uint)egid);
        return Success;
    }

    private int Px_proc_groups(LinearMemory memory, Abi abi, ulong bufPtr, int capacity, ulong countPtr)
    {
        if (capacity < 0) return Neg(WasiErrno.Inval);
        uint[] groups;
        lock (_credLock) groups = GroupsLocked();
        if (!WriteU32(memory, countPtr, (uint)groups.Length)) return Neg(WasiErrno.Fault);
        if (capacity == 0) return Success;
        if (capacity < groups.Length) return Neg(WasiErrno.Range);
        if (!TryBytes(memory, bufPtr, (ulong)groups.Length * 4, out var o)) return Neg(WasiErrno.Fault);
        for (int i = 0; i < groups.Length; i++) U32(o, i * 4, groups[i]);
        return Success;
    }

    private int Px_proc_getpgid(LinearMemory memory, Abi abi, int pid, ulong outPtr)
    {
        if (!TryBytes(memory, outPtr, 4, out _)) return Neg(WasiErrno.Fault);
        int pg;
        lock (_children)
        {
            if (pid == 0 || pid == OwnPid) pg = Pgid;
            else if (_children.TryGetValue(pid, out var c)) pg = c.Pgid;
            else return Neg(WasiErrno.Srch);
        }
        WriteU32(memory, outPtr, (uint)pg);
        return Success;
    }

    private int Px_proc_setpgid(LinearMemory memory, Abi abi, int pid, int pgid)
    {
        if (pgid < 0) return Neg(WasiErrno.Inval);
        lock (_children)
        {
            if (pid == 0 || pid == OwnPid)
            {
                _pgid = pgid == 0 ? OwnPid : pgid;
                return Success;
            }
            if (!_children.TryGetValue(pid, out var c)) return Neg(WasiErrno.Srch);
            c.Pgid = pgid == 0 ? pid : pgid;
            return Success;
        }
    }

    private int Px_proc_setsid(LinearMemory memory, Abi abi, ulong outPtr)
    {
        if (!TryBytes(memory, outPtr, 4, out _)) return Neg(WasiErrno.Fault);
        lock (_children)
        {
            if (Pgid == OwnPid) return Neg(WasiErrno.Perm); // it leads a group already
            _pgid = _sid = OwnPid;
        }
        WriteU32(memory, outPtr, (uint)OwnPid);
        return Success;
    }

    private long _childUser, _childSystem; // ns of the commands waited for

    private int Px_proc_times(LinearMemory memory, Abi abi, ulong outPtr)
    {
        if (!TryBytes(memory, outPtr, 32, out var o)) return Neg(WasiErrno.Fault);
        using var self = Process.GetCurrentProcess();
        U64(o, 0, (ulong)self.UserProcessorTime.Ticks * 100);
        U64(o, 8, (ulong)self.PrivilegedProcessorTime.Ticks * 100);
        U64(o, 16, (ulong)Interlocked.Read(ref _childUser));
        U64(o, 24, (ulong)Interlocked.Read(ref _childSystem));
        return Success;
    }

    // ------------------------------------------------------------------ commands

    private const int FirstPidToken = 4194304, WNoHang = 1;

    private sealed class Child(int pid, int pgid, Process? process, WasiPreview1? fork = null)
    {
        /// <summary>Of a command that runs in this process (<see cref="WasiConfig.InProcessCommand"/>): cancelled when a signal ends it.</summary>
        public CancellationTokenSource? Killed;
        public readonly int Pid = pid;
        public int Pgid = pgid;
        /// <summary>The host process of a command; null for a fork and for a command that runs in this process.</summary>
        public readonly Process? Process = process;
        /// <summary>The process of a fork (<c>proc_fork</c>); null for a command.</summary>
        public readonly WasiPreview1? Fork = fork;
        /// <summary>The wait status of a fork or of a command that runs in this process, once it has ended.</summary>
        public int ForkStatus;
        /// <summary>Completes once the command has ended and its output has been copied.</summary>
        public Task Done = Task.CompletedTask;
        /// <summary>The last signal the guest sent it that ends a process.</summary>
        public int Signal;
    }

    private readonly Dictionary<int, Child> _children = [];
    private int _nextPid = FirstPidToken;

    private static bool TryReadCString(LinearMemory memory, ulong ptr, out string s)
    {
        s = "";
        const int Max = 1 << 20;
        for (ulong n = 0; n < Max; n++)
        {
            if (!TryBytes(memory, ptr + n, 1, out var b)) return false;
            if (b[0] == 0)
            {
                TryBytes(memory, ptr, n, out var all);
                s = Encoding.UTF8.GetString(all);
                return true;
            }
        }
        return false;
    }

    /// <summary>A NULL-terminated array of pointers (of the guest's width) to C strings.</summary>
    private static bool TryReadStrings(LinearMemory memory, Abi abi, ulong ptr, out List<string> list)
    {
        list = [];
        for (int i = 0; i < 1 << 16; i++)
        {
            if (!TryBytes(memory, ptr + (ulong)(i * abi.Word), (ulong)abi.Word, out var w)) return false;
            ulong p = abi.Read(w);
            if (p == 0) return true;
            if (!TryReadCString(memory, p, out var s)) return false;
            list.Add(s);
        }
        return false;
    }

    /// <summary>The host directory of a guest directory, where it is one of a host directory.</summary>
    private string? HostDirectoryOf(string guestDir)
    {
        if (ResolveGuest(guestDir.Length == 0 ? "/" : guestDir, true, out var dir, out var p) != WasiErrno.Success) return null;
        return dir.Fs is HostFileSystem host ? Path.Combine(host.Root, p) : null;
    }

    private int StartCommand(LinearMemory memory, Abi abi, ulong pathPtr, ulong argvPtr, ulong envpPtr, int[] stdio, ulong cwdPtr, out Child? child)
    {
        child = null;
        if (!TryReadCString(memory, pathPtr, out var path)) return Neg(WasiErrno.Fault);
        List<string> args = [path], env;
        if (argvPtr != 0 && !TryReadStrings(memory, abi, argvPtr, out args)) return Neg(WasiErrno.Fault);
        if (envpPtr != 0)
        {
            if (!TryReadStrings(memory, abi, envpPtr, out env)) return Neg(WasiErrno.Fault);
        }
        else
        {
            env = [.. CurrentEnvironment.Select(kv => kv.Key + "=" + kv.Value)];
        }
        string cwd = WorkingDirectory;
        if (cwdPtr != 0 && !TryReadCString(memory, cwdPtr, out cwd)) return Neg(WasiErrno.Fault);
        if (path.Length == 0) return Neg(WasiErrno.NoEnt);

        var streams = new Descriptor?[3];
        for (int i = 0; i < 3; i++)
        {
            int fd = stdio[i] < 0 ? i : stdio[i];
            streams[i] = Get(fd);
            if (streams[i] == null && stdio[i] >= 0) return Neg(WasiErrno.Badf);
        }

        var cmd = new WasiCommand(path, args, env, HostDirectoryOf(cwd)) { GuestWorkingDirectory = cwd };
        if (Config.InProcessCommand?.Invoke(cmd) is { } run)
        {
            child = StartInProcess(run, streams);
            return child == null ? Neg(WasiErrno.Again) : Success;
        }
        if (Config.AllowCommand?.Invoke(cmd) != true) return Neg(WasiErrno.Acces);

        var psi = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args.Skip(1)) psi.ArgumentList.Add(a);
        psi.Environment.Clear();
        foreach (var kv in env)
        {
            int eq = kv.IndexOf('=');
            if (eq > 0) psi.Environment[kv[..eq]] = kv[(eq + 1)..];
        }
        if (cmd.WorkingDirectory != null) psi.WorkingDirectory = cmd.WorkingDirectory;

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new Win32Exception(2);
        }
        catch (Win32Exception e)
        {
            return Neg(e.NativeErrorCode switch { 2 => WasiErrno.NoEnt, 13 => WasiErrno.Acces, 8 => WasiErrno.NoExec, 20 => WasiErrno.NotDir, _ => WasiErrno.Io });
        }

        lock (_children)
        {
            child = new Child(_nextPid++, Pgid, process);
            _children[child.Pid] = child;
        }
        Pump(streams[0], process.StandardInput.BaseStream);
        var outDone = Pump(process.StandardOutput.BaseStream, streams[1]);
        var errDone = Pump(process.StandardError.BaseStream, streams[2]);
        var c = child;
        c.Done = Task.WhenAll(process.WaitForExitAsync(), outDone, errDone).ContinueWith(_ =>
        {
            // SIGCHLD: nothing, unless the guest handles it.
            try
            {
                PostSignal(SigChld, synchronous: false);
            }
            catch (Exception e) { Report("proc_spawn", e); }
        }, TaskScheduler.Default);
        return Success;
    }

    /// <summary>
    /// Starts a command that runs in this process, on a thread of its own: its standard streams
    /// read and write the guest's descriptors, and its result is its exit code. A signal that ends
    /// a process cancels its token; it has ended by the signal when it then throws
    /// <see cref="OperationCanceledException"/>. Another exception ends it as SIGABRT does.
    /// </summary>
    private Child? StartInProcess(WasiInProcessCommand run, Descriptor?[] streams)
    {
        Child c;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_children)
        {
            c = new Child(_nextPid++, Pgid, null) { Killed = new CancellationTokenSource(), Done = done.Task };
            _children[c.Pid] = c;
        }
        foreach (var d in streams)
            if (d != null) Hold(d);
        var thread = new Thread(() =>
        {
            int status;
            try
            {
                using var stdin = new DescriptorStream(streams[0], read: true);
                using var stdout = new DescriptorStream(streams[1], read: false);
                using var stderr = new DescriptorStream(streams[2], read: false);
                status = (run(stdin, stdout, stderr, c.Killed!.Token) & 0xFF) << 8;
            }
            catch (OperationCanceledException) when (c.Killed!.IsCancellationRequested)
            {
                status = (c.Signal != 0 ? c.Signal : SigKill) & 0x7F;
            }
            catch (Exception e)
            {
                Report("proc_spawn", e);
                status = 6; // SIGABRT
            }
            foreach (var d in streams)
                if (d != null) Unhold(d);
            c.ForkStatus = status;
            done.SetResult();
            try
            {
                PostSignal(SigChld, synchronous: false);
            }
            catch (Exception e) { Report("proc_spawn", e); }
        }, _threadStackSize > 0 ? _threadStackSize : 8 << 20)
        { IsBackground = true, Name = "wasi command " + c.Pid };
        try
        {
            thread.Start();
        }
        catch (OutOfMemoryException)
        {
            lock (_children) _children.Remove(c.Pid);
            foreach (var d in streams)
                if (d != null) Unhold(d);
            return null;
        }
        return c;
    }

    /// <summary>A descriptor of the guest as a standard stream of a command that runs in this process.</summary>
    private sealed class DescriptorStream(Descriptor? d, bool read) : Stream
    {
        public override bool CanRead => read;
        public override bool CanWrite => !read;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (!read) throw new NotSupportedException();
            if (d == null || d is DirectoryDescriptor || count == 0) return 0;
            if (offset == 0 && count == buffer.Length) return Math.Max(0, ReadDescriptor(d, buffer));
            var tmp = new byte[count];
            int n = Math.Max(0, ReadDescriptor(d, tmp));
            tmp.AsSpan(0, n).CopyTo(buffer.AsSpan(offset));
            return n;
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (read) throw new NotSupportedException();
            if (d != null && !buffer.IsEmpty) WriteDescriptor(d, buffer);
        }
    }

    /// <summary>Copies a descriptor of the guest into a command's stdin, until either ends.</summary>
    private void Pump(Descriptor? from, Stream to)
    {
        if (from == null || from is DirectoryDescriptor)
        {
            to.Dispose();
            return;
        }
        Hold(from);
        new Thread(() =>
        {
            var buf = new byte[16384];
            try
            {
                while (true)
                {
                    int n = ReadDescriptor(from, buf);
                    if (n <= 0) break;
                    to.Write(buf, 0, n);
                    to.Flush();
                }
            }
            catch (Exception e) when (e is not (ObjectDisposedException or IOException)) { Report("proc_spawn", e); }
            finally
            {
                try { to.Dispose(); } catch (Exception) { }
                Unhold(from);
            }
        })
        { IsBackground = true, Name = "wasi command stdin" }.Start();
    }

    /// <summary>Copies a command's output to a descriptor of the guest (a null one discards it).</summary>
    private Task Pump(Stream from, Descriptor? to)
    {
        if (to != null) Hold(to);
        return Task.Factory.StartNew(() =>
        {
            var buf = new byte[16384];
            try
            {
                int n;
                while ((n = from.Read(buf, 0, buf.Length)) > 0)
                    if (to != null) WriteDescriptor(to, buf.AsSpan(0, n));
            }
            catch (Exception e) when (e is not (ObjectDisposedException or IOException)) { Report("proc_spawn", e); }
            finally
            {
                if (to != null) Unhold(to);
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private static int ReadDescriptor(Descriptor d, byte[] buf)
    {
        switch (d)
        {
            case StreamDescriptor { Input: not null } s:
                return s.Read(buf);
            case FileDescriptor f:
                lock (f)
                {
                    if (f.File.Read(buf, f.Position, out int n) != WasiErrno.Success) return 0;
                    f.Position += (ulong)n;
                    return n;
                }
            case SocketDescriptor s:
                return s.Socket.Receive(buf);
            default:
                return 0;
        }
    }

    private static void WriteDescriptor(Descriptor d, ReadOnlySpan<byte> data)
    {
        switch (d)
        {
            case StreamDescriptor { Output: not null } s:
                s.Output.Write(data);
                s.Output.Flush();
                break;
            case FileDescriptor f:
                lock (f)
                {
                    ulong at = f.Position;
                    if ((f.Flags & FdflagAppend) != 0 && f.File.GetSize(out var size) == WasiErrno.Success) at = size;
                    if (f.File.Write(data, at, out int n) == WasiErrno.Success) f.Position = at + (ulong)n;
                }
                break;
            case SocketDescriptor s:
                while (!data.IsEmpty) data = data[s.Socket.Send(data)..];
                break;
        }
    }

    private int Px_proc_spawn(LinearMemory memory, Abi abi, ulong pathPtr, ulong argvPtr, ulong envpPtr, int stdinFd, int stdoutFd, int stderrFd, ulong cwdPtr, ulong pidOutPtr)
    {
        if (!TryBytes(memory, pidOutPtr, 4, out _)) return Neg(WasiErrno.Fault);
        int r = StartCommand(memory, abi, pathPtr, argvPtr, envpPtr, [stdinFd, stdoutFd, stderrFd], cwdPtr, out var child);
        if (r != Success) return r;
        WriteU32(memory, pidOutPtr, (uint)child!.Pid);
        return Success;
    }

    private int Px_proc_exec(LinearMemory memory, Abi abi, ulong pathPtr, ulong argvPtr, ulong envpPtr, ulong cwdPtr)
    {
        int r = StartCommand(memory, abi, pathPtr, argvPtr, envpPtr, [0, 1, 2], cwdPtr, out var child);
        if (r != Success) return r;
        // A process image cannot be replaced: the guest waits for the command and ends as it ended.
        child!.Done.Wait();
        lock (_children) _children.Remove(child.Pid);
        int status = Status(child);
        if ((status & 0x7F) != 0) throw new WasiSignalException(status & 0x7F);
        throw new WasiExitException((status >> 8) & 0xFF);
    }

    /// <summary>The POSIX wait status of a command that has ended.</summary>
    private int Status(Child c)
    {
        if (c.Process == null) return c.ForkStatus;
        int code = c.Process.ExitCode;
        try
        {
            Interlocked.Add(ref _childUser, c.Process.UserProcessorTime.Ticks * 100);
            Interlocked.Add(ref _childSystem, c.Process.PrivilegedProcessorTime.Ticks * 100);
        }
        catch (Exception) { } // not every host keeps them for a process that has ended
        c.Process.Dispose();
        // .NET reports a process a signal ended as 128 + the signal.
        if (c.Signal != 0 && code == 128 + c.Signal) return c.Signal & 0x7F;
        return (code & 0xFF) << 8;
    }

    private int Reap(LinearMemory memory, IEnumerable<Child> candidates, int options, ulong pidOutPtr, ulong statusOutPtr)
    {
        var list = candidates.ToList();
        if (list.Count == 0) return Neg(WasiErrno.Child);
        while (true)
        {
            var done = list.Where(c => c.Done.IsCompleted).OrderBy(c => c.Pid).FirstOrDefault();
            if (done != null)
            {
                lock (_children)
                {
                    if (!_children.Remove(done.Pid)) continue; // another thread reaped it
                }
                if (pidOutPtr != ulong.MaxValue) WriteU32(memory, pidOutPtr, (uint)done.Pid);
                WriteU32(memory, statusOutPtr, (uint)Status(done));
                return Success;
            }
            if ((options & WNoHang) != 0) return Neg(WasiErrno.Again);
            if (WaitInterruptible([.. list.Select(c => ((IAsyncResult)c.Done).AsyncWaitHandle)], Timeout.InfiniteTimeSpan))
                return Neg(WasiErrno.Intr);
        }
    }

    private int Px_proc_wait(LinearMemory memory, Abi abi, int pid, int options, ulong statusOutPtr)
    {
        if (!TryBytes(memory, statusOutPtr, 4, out _)) return Neg(WasiErrno.Fault);
        Child? c;
        lock (_children) _children.TryGetValue(pid, out c);
        if (c == null) return Neg(WasiErrno.Child);
        return Reap(memory, [c], options, ulong.MaxValue, statusOutPtr);
    }

    private int Px_proc_wait_any(LinearMemory memory, Abi abi, int options, ulong pidOutPtr, ulong statusOutPtr)
    {
        if (!TryBytes(memory, pidOutPtr, 4, out _) || !TryBytes(memory, statusOutPtr, 4, out _)) return Neg(WasiErrno.Fault);
        List<Child> all;
        lock (_children) all = [.. _children.Values];
        return Reap(memory, all, options, pidOutPtr, statusOutPtr);
    }

    private int Px_proc_wait_group(LinearMemory memory, Abi abi, int pgid, int options, ulong pidOutPtr, ulong statusOutPtr)
    {
        if (!TryBytes(memory, pidOutPtr, 4, out _) || !TryBytes(memory, statusOutPtr, 4, out _)) return Neg(WasiErrno.Fault);
        List<Child> group;
        lock (_children)
        {
            int g = pgid == 0 ? Pgid : pgid;
            group = [.. _children.Values.Where(c => c.Pgid == g)];
        }
        return Reap(memory, group, options, pidOutPtr, statusOutPtr);
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int HostKill(int pid, int sig);

    /// <summary>Sends a signal (Linux numbering) to a command; one that has ended and is not waited for takes it and does nothing.</summary>
    private static int SignalCommand(Child c, int sig)
    {
        if (c.Done.IsCompleted || sig == 0) return Success;
        if (c.Fork != null)
        {
            c.Fork.PostSignal(sig, synchronous: false);
            return Success;
        }
        if (c.Killed != null)
        {
            // A command in this process has no handlers: a signal that ends a process cancels it.
            if (((s_defaultIgnored | SigBit(SigStop)) & SigBit(sig)) != 0) return Success;
            c.Signal = sig;
            c.Killed.Cancel();
            return Success;
        }
        try
        {
            if (c.Process!.HasExited) return Success;
            if (OperatingSystem.IsLinux())
            {
                if (HostKill(c.Process.Id, sig) < 0) return Neg(WasiErrno.Srch);
            }
            else if (sig is 1 or 2 or 3 or 6 or 9 or 15)
            {
                // Elsewhere the numbers differ but for these: the command is ended.
                c.Process.Kill();
            }
            else
            {
                return Neg(WasiErrno.Inval);
            }
            if (!(((s_defaultIgnored | SigBit(SigStop)) & SigBit(sig)) != 0)) c.Signal = sig;
            return Success;
        }
        catch (InvalidOperationException) { return Success; }
    }

    private int Px_proc_kill(LinearMemory memory, Abi abi, int pid, int sig)
    {
        if (sig != 0 && !IsSignal(sig)) return Neg(WasiErrno.Inval);
        List<Child> targets;
        bool self;
        lock (_children)
        {
            if (pid > 0)
            {
                self = pid == OwnPid;
                if (!self && !_children.ContainsKey(pid)) return Neg(WasiErrno.Srch);
                targets = self ? [] : [_children[pid]];
            }
            else if (pid == -1)
            {
                self = false;
                targets = [.. _children.Values];
                if (targets.Count == 0) return Neg(WasiErrno.Srch);
            }
            else
            {
                int g = pid == 0 ? Pgid : -pid;
                self = g == Pgid;
                targets = [.. _children.Values.Where(c => c.Pgid == g)];
                if (!self && targets.Count == 0) return Neg(WasiErrno.Srch);
            }
        }
        int r = Success;
        foreach (var c in targets) r = SignalCommand(c, sig);
        // The guest last: a signal that ends it does not return.
        if (self && sig != 0) return PostSignal(sig, synchronous: true);
        return r;
    }

    /// <summary>Ends the commands the guest started and has not waited for.</summary>
    private void KillCommands()
    {
        List<Child> all;
        lock (_children) all = [.. _children.Values];
        foreach (var c in all)
        {
            try
            {
                if (c.Fork != null) c.Fork.End(new WasiSignalException(SigKill));
                else if (c.Killed != null) c.Killed.Cancel();
                else if (!c.Process!.HasExited) c.Process.Kill(entireProcessTree: true);
            }
            catch (Exception e) { Report("proc_kill", e); }
        }
        lock (_sigLock) _itimer?.Dispose();
    }
}

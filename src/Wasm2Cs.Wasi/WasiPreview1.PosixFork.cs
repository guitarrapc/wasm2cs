using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

// fork (proc_fork): the child is a pseudo-process of the guest's fork family. Its instance is a
// copy of the parent's (copy-on-write memory on Linux, globals), made by the generated binding,
// and runs the module's export __wasip1_posix_extension_fork_child on a thread of its own, whose
// result is its exit status. Its WasiPreview1 is a copy of the parent's: the descriptors share
// their open file descriptions with the parent's, and the working directory, environment, umask,
// process group and signal dispositions are the parent's at the fork. It has only the forking
// thread. The parent knows it by a pid token, waits for it and signals it as for a command.
public partial class WasiPreview1
{
    /// <summary>The process a fork of <paramref name="parent"/> runs as, with pid <paramref name="pid"/>.</summary>
    private WasiPreview1(WasiPreview1 parent, int pid)
    {
        Config = parent.Config;
        _lock = parent._lock;
        _family = parent._family;
        _records = parent._records;
        _pid = pid;
        _ppid = parent._pid;
        _args = parent._args;
        _env = parent._env;
        _start = parent._start;
        _threadStackSize = parent._threadStackSize;
        lock (_lock)
        {
            _fds.AddRange(parent._fds);
            _cloexec.UnionWith(parent._cloexec);
            _cwd = parent._cwd;
            _umask = parent._umask;
            _environment = parent._environment == null ? null : new Dictionary<string, string>(parent._environment);
            _pgid = parent.Pgid;
            _sid = parent._sid;
            _syslogIdent = parent._syslogIdent;
            _family.Add(this);
        }
        CopyCredentials(parent);
        lock (parent._sigLock)
        {
            _sigHandled = parent._sigHandled;
            _sigIgnored = parent._sigIgnored;
        }
    }

    private int Px_proc_fork(LinearMemory memory, Abi abi, ulong pidOutPtr) => -(int)WasiErrno.NoSys;

    /// <summary>
    /// <c>proc_fork</c> for a module that can fork (the generated binding calls it): makes the
    /// child's process, has <paramref name="makeChild"/> make its instance (a copy of the calling
    /// one, bound to the child's process) and return what runs it, starts that on a thread of its
    /// own, and writes the child's pid token at <paramref name="pidOutPtr"/>. Returns 0 or a
    /// negative errno: <c>ENOSYS</c> unless <see cref="WasiConfig.AllowFork"/>.
    /// </summary>
    public int Fork(LinearMemory memory, ulong pidOutPtr, Func<WasiPreview1, Func<int>> makeChild)
    {
        ArgumentNullException.ThrowIfNull(makeChild);
        if (!Config.AllowFork) return -(int)WasiErrno.NoSys;
        if (!TryBytes(memory, pidOutPtr, 4, out _)) return Neg(WasiErrno.Fault);
        int pid;
        lock (_children) pid = _nextPid++;
        var proc = new WasiPreview1(this, pid);
        Func<int> run;
        try
        {
            run = makeChild(proc);
        }
        catch (Exception e) when (e is WasmTrap or OutOfMemoryException or ArgumentException)
        {
            proc.CloseTable();
            return Neg(WasiErrno.Again);
        }
        var child = new Child(pid, proc.Pgid, null, proc);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        child.Done = done.Task;
        lock (_children) _children[pid] = child;
        var thread = new Thread(() =>
        {
            child.ForkStatus = RunFork(proc, run);
            proc.KillCommands();
            proc.CloseTable();
            done.SetResult();
            try
            {
                PostSignal(SigChld, synchronous: false);
            }
            catch (Exception e) { Report("proc_fork", e); }
        }, _threadStackSize > 0 ? _threadStackSize : 8 << 20)
        { IsBackground = true, Name = "wasi fork " + pid };
        try
        {
            thread.Start();
        }
        catch (OutOfMemoryException)
        {
            lock (_children) _children.Remove(pid);
            proc.CloseTable();
            return Neg(WasiErrno.Again);
        }
        WriteU32(memory, pidOutPtr, (uint)pid);
        return Success;
    }

    /// <summary>Runs a fork to its end: its POSIX wait status.</summary>
    private static int RunFork(WasiPreview1 proc, Func<int> run)
    {
        try
        {
            return (run() & 0xFF) << 8;
        }
        catch (WasiExitException e)
        {
            return (e.ExitCode & 0xFF) << 8;
        }
        catch (WasiSignalException e)
        {
            return e.Signal & 0x7F;
        }
        catch (WasiEndedException e) when (proc.Ended is { } how)
        {
            _ = e;
            return how switch
            {
                WasiExitException x => (x.ExitCode & 0xFF) << 8,
                WasiSignalException s => s.Signal & 0x7F,
                _ => 6,
            };
        }
        catch (Exception)
        {
            // A trap ends the fork as SIGABRT does.
            return 6;
        }
    }
}

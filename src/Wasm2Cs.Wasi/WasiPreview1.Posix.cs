using System.IO.Pipes;
using System.Text;
using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

// wasm2go's POSIX extension (module wasip1_posix_extension, and a few of its functions under
// wasi_snapshot_preview1): what a C library needs for the POSIX functions preview1 has no call
// for. The functions report errors as a negative errno (-ENOSYS is -52), but fd_dup, fd_dup2,
// fd_dupfd and fd_closefrom, which return the errno itself, as preview1's functions do.
//
// The paths these functions take are the guest's absolute paths ("/" and the names under it; a
// path without a leading "/" is taken from "/" too, as the guest's C library makes every path
// absolute before it calls): a path is looked up in the preopened directory whose name is the
// longest leading part of it, and resolved there as preview1's path functions resolve theirs.
public partial class WasiPreview1
{
    private readonly HashSet<int> _cloexec = [];
    private uint _umask = 0x12; // 022
    private string _cwd = "/";
    private Dictionary<string, string>? _environment;

    /// <summary>The largest descriptor number the extension's dup calls hand out, plus one.</summary>
    protected const int MaxDescriptors = 1 << 16;

    /// <summary>The working directory the guest reported (<c>proc_chdir</c>); <c>/</c> until it reports one.</summary>
    public string WorkingDirectory
    {
        get
        {
            lock (_lock) return _cwd;
        }
    }

    /// <summary>The guest's file mode creation mask (<c>proc_umask</c>); <c>022</c> until it sets one.</summary>
    public uint Umask
    {
        get
        {
            lock (_lock) return _umask;
        }
    }

    /// <summary>
    /// The guest's environment as it has changed it (<c>proc_setenv</c>): the configuration's
    /// <see cref="WasiConfig.Environment"/> until then. A command it starts gets this one.
    /// </summary>
    public IReadOnlyDictionary<string, string> CurrentEnvironment
    {
        get
        {
            lock (_lock) return new Dictionary<string, string>(_environment ?? InitialEnvironment(), StringComparer.Ordinal);
        }
    }

    private Dictionary<string, string> InitialEnvironment()
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var kv in Config.Environment)
        {
            int eq = kv.IndexOf('=');
            if (eq > 0) env.TryAdd(kv[..eq], kv[(eq + 1)..]);
        }
        return env;
    }

    // ------------------------------------------------------------------ helpers

    private static int Neg(WasiErrno e) => -(int)e;

    /// <summary>
    /// Hands a variable-length record to the guest: its size (u32) at <paramref name="needed"/>, and
    /// the record at <paramref name="buf"/> when <paramref name="bufLen"/> bytes are enough
    /// (-ERANGE otherwise: the guest calls again with a buffer of the size it was told).
    /// </summary>
    private static int WriteRecord(LinearMemory memory, ReadOnlySpan<byte> rec, ulong buf, int bufLen, ulong needed)
    {
        if (bufLen < 0 || !WriteU32(memory, needed, (uint)rec.Length)) return Neg(WasiErrno.Fault);
        if (bufLen < rec.Length) return Neg(WasiErrno.Range);
        if (!TryBytes(memory, buf, (ulong)rec.Length, out var o)) return Neg(WasiErrno.Fault);
        rec.CopyTo(o);
        return Success;
    }

    private static string[] Components(string path) =>
        path.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(c => c != ".").ToArray();

    /// <summary>
    /// Resolves an absolute guest path: the preopened directory it is under and the path in its
    /// file system. Returns a WASI errno.
    /// </summary>
    private WasiErrno ResolveGuest(string guestPath, bool follow, out DirectoryDescriptor dir, out string path)
    {
        dir = null!;
        path = "";
        if (guestPath.Length == 0) return WasiErrno.NoEnt;
        if (guestPath.Contains('\0')) return WasiErrno.Inval;
        var parts = Components(guestPath);
        DirectoryDescriptor? best = null;
        int bestLen = -1;
        lock (_lock)
        {
            foreach (var d in _fds)
            {
                if (d is not DirectoryDescriptor { Preopen: { } name } dd) continue;
                var pre = Components(name);
                if (pre.Length <= bestLen || pre.Length > parts.Length) continue;
                bool match = true;
                for (int i = 0; i < pre.Length && match; i++) match = pre[i] == parts[i];
                if (!match) continue;
                best = dd;
                bestLen = pre.Length;
            }
        }
        if (best == null) return WasiErrno.NoEnt;
        dir = best;
        var rest = string.Join('/', parts.Skip(bestLen));
        if (rest.Length == 0) return WasiErrno.Success; // the preopened directory itself
        if (guestPath.EndsWith('/')) rest += "/";
        return Resolve(best, rest, follow, out path);
    }

    private int GuestPathArg(LinearMemory memory, ulong ptr, int len, bool follow, out DirectoryDescriptor dir, out string path)
    {
        dir = null!;
        path = "";
        if (len < 0 || !TryReadString(memory, ptr, (ulong)len, out var s)) return Neg(WasiErrno.Fault);
        var e = ResolveGuest(s, follow, out dir, out path);
        return e == WasiErrno.Success ? Success : Neg(e);
    }

    private static WasiErrno PosixStatOf(IWasiFileSystem fs, string path, out WasiPosixStat stat)
    {
        if (fs is IWasiPosixFileSystem p) return p.PosixStat(path, out stat);
        var e = fs.Stat(path, out var st);
        stat = e == WasiErrno.Success ? WasiPosixStat.Default(st) : default;
        return e;
    }

    private static void WriteStatExt(Span<byte> b, in WasiPosixStat s)
    {
        b[..32].Clear();
        U32(b, 0, s.Mode);
        U32(b, 4, s.Uid);
        U32(b, 8, s.Gid);
        U32(b, 12, s.BlockSize);
        U64(b, 16, s.RDev);
        U64(b, 24, s.Blocks);
    }

    /// <summary>Enters a descriptor under the lowest free number that is at least <paramref name="min"/>.</summary>
    private int AddFrom(Descriptor d, int min)
    {
        lock (_lock)
        {
            for (int i = min; i < _fds.Count; i++)
            {
                if (_fds[i] == null)
                {
                    _fds[i] = d;
                    return i;
                }
            }
            if (Math.Max(min, _fds.Count) >= MaxDescriptors) return -1;
            while (_fds.Count < min) _fds.Add(null);
            _fds.Add(d);
            return _fds.Count - 1;
        }
    }

    // ------------------------------------------------------------------ descriptors

    private int Px_fd_dup(LinearMemory memory, Abi abi, int fd, ulong outPtr) => Px_fd_dupfd(memory, abi, fd, 0, outPtr);

    private int Px_fd_dupfd(LinearMemory memory, Abi abi, int fd, int min, ulong outPtr)
    {
        if (!TryBytes(memory, outPtr, 4, out _)) return Fault;
        if (min < 0 || min >= MaxDescriptors) return Inval;
        var d = Get(fd);
        if (d == null) return Badf;
        int nfd = AddFrom(d, min);
        if (nfd < 0) return E(WasiErrno.Mfile);
        WriteU32(memory, outPtr, (uint)nfd);
        return Success;
    }

    private int Px_fd_dup2(LinearMemory memory, Abi abi, int from, int to)
    {
        Descriptor? old;
        lock (_lock)
        {
            var d = (uint)from < (uint)_fds.Count ? _fds[from] : null;
            if (d == null || to < 0 || to >= MaxDescriptors) return Badf;
            if (from == to) return Success;
            while (_fds.Count <= to) _fds.Add(null);
            old = _fds[to];
            _fds[to] = d;
            _cloexec.Remove(to);
        }
        Drop(old);
        return Success;
    }

    private int Px_fd_cloexec(LinearMemory memory, Abi abi, int fd, int set, int value, ulong oldPtr)
    {
        if (!TryBytes(memory, oldPtr, 4, out _)) return Neg(WasiErrno.Fault);
        lock (_lock)
        {
            if ((uint)fd >= (uint)_fds.Count || _fds[fd] == null) return Neg(WasiErrno.Badf);
            WriteU32(memory, oldPtr, _cloexec.Contains(fd) ? 1u : 0u);
            if (set != 0)
            {
                if (value != 0) _cloexec.Add(fd);
                else _cloexec.Remove(fd);
            }
        }
        return Success;
    }

    /// <summary>Whether the guest marked a descriptor close-on-exec (<c>fd_cloexec</c>).</summary>
    protected bool IsCloseOnExec(int fd)
    {
        lock (_lock) return _cloexec.Contains(fd);
    }

    private int Px_fd_closefrom(LinearMemory memory, Abi abi, int lowFd)
    {
        var closing = new List<Descriptor>();
        lock (_lock)
        {
            for (int i = Math.Max(lowFd, 0); i < _fds.Count; i++)
            {
                if (_fds[i] is { } d) closing.Add(d);
                _fds[i] = null;
                _cloexec.Remove(i);
            }
            while (_fds.Count > 0 && _fds[^1] == null) _fds.RemoveAt(_fds.Count - 1);
        }
        foreach (var d in closing.Distinct()) Drop(d);
        return Success;
    }

    private int Px_fd_chmod(LinearMemory memory, Abi abi, int fd, int mode) => Get(fd) switch
    {
        null => Neg(WasiErrno.Badf),
        FileDescriptor { File: IWasiPosixFile f } => Neg(f.SetMode((uint)mode & 0xFFF)),
        FileDescriptor => Neg(WasiErrno.NoSys),
        DirectoryDescriptor { Fs: IWasiPosixFileSystem fs } dd => Neg(fs.SetMode(dd.Path, (uint)mode & 0xFFF)),
        DirectoryDescriptor => Neg(WasiErrno.NoSys),
        _ => Neg(WasiErrno.Inval),
    };

    private int Px_fd_chown(LinearMemory memory, Abi abi, int fd, int uid, int gid) => Get(fd) switch
    {
        null => Neg(WasiErrno.Badf),
        FileDescriptor { File: IWasiPosixFile f } => Neg(f.SetOwner(uid, gid)),
        DirectoryDescriptor { Fs: IWasiPosixFileSystem fs } dd => Neg(fs.SetOwner(dd.Path, uid, gid)),
        _ => Neg(WasiErrno.NoSys),
    };

    private int Px_fd_filestat_ext(LinearMemory memory, Abi abi, int fd, ulong outPtr)
    {
        if (!TryBytes(memory, outPtr, 32, out var o)) return Neg(WasiErrno.Fault);
        WasiPosixStat st;
        WasiErrno e;
        switch (Get(fd))
        {
            case null:
                return Neg(WasiErrno.Badf);
            case FileDescriptor { File: IWasiPosixFile f }:
                e = f.PosixStat(out st);
                break;
            case FileDescriptor f:
                e = f.File.Stat(out var fst);
                st = WasiPosixStat.Default(fst);
                break;
            case DirectoryDescriptor dd:
                e = PosixStatOf(dd.Fs, dd.Path, out st);
                break;
            case SocketDescriptor:
                e = WasiErrno.Success;
                st = new WasiPosixStat(WasiPosixStat.TypeSocket | 0x1FF, 0, 0, 4096, 0, 0);
                break;
            default:
                // A stream: what the embedder gave the guest is a pipe to it.
                e = WasiErrno.Success;
                st = new WasiPosixStat(WasiPosixStat.TypeFifo | 0x180, 0, 0, 4096, 0, 0);
                break;
        }
        if (e != WasiErrno.Success) return Neg(e);
        WriteStatExt(o, st);
        return Success;
    }

    private int Px_fd_path(LinearMemory memory, Abi abi, int fd, ulong bufPtr, int bufLen, ulong neededPtr)
    {
        var d = Get(fd);
        if (d == null) return Neg(WasiErrno.Badf);
        if (d is not DirectoryDescriptor dd) return Neg(WasiErrno.NotDir);
        return WriteRecord(memory, Encoding.UTF8.GetBytes(GuestPathOf(dd)), bufPtr, bufLen, neededPtr);
    }

    /// <summary>The absolute guest path a directory descriptor was opened under.</summary>
    private string GuestPathOf(DirectoryDescriptor dd)
    {
        if (dd.Preopen != null) return "/" + string.Join('/', Components(dd.Preopen));
        // The preopened directory of the same file system with the longest name holds it.
        string? root = null;
        lock (_lock)
        {
            foreach (var d in _fds)
                if (d is DirectoryDescriptor { Preopen: { } name } p && ReferenceEquals(p.Fs, dd.Fs) && (root == null || name.Length > root.Length))
                    root = name;
        }
        var parts = Components(root ?? "/").Concat(Components(dd.Path));
        return "/" + string.Join('/', parts);
    }

    // ------------------------------------------------------------------ paths

    private const int AccessExec = 1, AccessWrite = 2, AccessRead = 4, AccessEffective = 1;

    private int Px_path_access(LinearMemory memory, Abi abi, ulong pathPtr, int pathLen, int amode, int flags)
    {
        int r = GuestPathArg(memory, pathPtr, pathLen, true, out var dir, out var p);
        if (r != Success) return r;
        if ((amode & ~(AccessRead | AccessWrite | AccessExec)) != 0 || (flags & ~AccessEffective) != 0) return Neg(WasiErrno.Inval);
        var e = PosixStatOf(dir.Fs, p, out var st);
        if (e != WasiErrno.Success) return Neg(e);
        // The guest is the owner of what it reaches: the owner's bits decide.
        uint owner = (st.Mode >> 6) & 7;
        if ((amode & AccessRead) != 0 && (owner & 4) == 0) return Neg(WasiErrno.Acces);
        if ((amode & AccessWrite) != 0 && (owner & 2) == 0) return Neg(WasiErrno.Acces);
        if ((amode & AccessExec) != 0 && (owner & 1) == 0) return Neg(WasiErrno.Acces);
        return Success;
    }

    private int Px_path_chmod(LinearMemory memory, Abi abi, ulong pathPtr, int pathLen, int mode)
    {
        int r = GuestPathArg(memory, pathPtr, pathLen, true, out var dir, out var p);
        if (r != Success) return r;
        return dir.Fs is IWasiPosixFileSystem fs ? Neg(fs.SetMode(p, (uint)mode & 0xFFF)) : Neg(WasiErrno.NoSys);
    }

    private int Px_path_chown(LinearMemory memory, Abi abi, ulong pathPtr, int pathLen, int uid, int gid, int follow)
    {
        int r = GuestPathArg(memory, pathPtr, pathLen, follow != 0, out var dir, out var p);
        if (r != Success) return r;
        return dir.Fs is IWasiPosixFileSystem fs ? Neg(fs.SetOwner(p, uid, gid)) : Neg(WasiErrno.NoSys);
    }

    private int Px_path_create_directory_mode(LinearMemory memory, Abi abi, ulong pathPtr, int pathLen, int mode)
    {
        int r = GuestPathArg(memory, pathPtr, pathLen, false, out var dir, out var p);
        if (r != Success) return r;
        if (p.Length == 0) return Neg(WasiErrno.Exist);
        uint m = (uint)mode & 0xFFF & ~Umask;
        return Neg(dir.Fs is IWasiPosixFileSystem fs ? fs.CreateDirectory(p, m) : dir.Fs.CreateDirectory(p));
    }

    private int Px_path_filestat_ext(LinearMemory memory, Abi abi, ulong pathPtr, int pathLen, int follow, ulong outPtr)
    {
        int r = GuestPathArg(memory, pathPtr, pathLen, follow != 0, out var dir, out var p);
        if (r != Success) return r;
        if (!TryBytes(memory, outPtr, 32, out var o)) return Neg(WasiErrno.Fault);
        var e = PosixStatOf(dir.Fs, p, out var st);
        if (e != WasiErrno.Success) return Neg(e);
        WriteStatExt(o, st);
        return Success;
    }

    private int Px_path_open_mode(LinearMemory memory, Abi abi, int dirflags, ulong pathPtr, int pathLen, int oflags, long fsRightsBase, int fdflags, int mode, ulong openedFdPtr)
    {
        int r = GuestPathArg(memory, pathPtr, pathLen, (dirflags & LookupSymlinkFollow) != 0, out var dir, out var p);
        if (r != Success) return r;
        if (!TryBytes(memory, openedFdPtr, 4, out _)) return Neg(WasiErrno.Fault);
        r = OpenAt(dir, p, oflags, fsRightsBase, (long)RightsAll, fdflags, (uint)mode & 0xFFF & ~Umask, EndsInSlash(memory, pathPtr, (ulong)pathLen), out int fd);
        if (r != Success) return -r;
        WriteU32(memory, openedFdPtr, (uint)fd);
        return Success;
    }

    private int Px_path_mkfifo(LinearMemory memory, Abi abi, ulong pathPtr, int pathLen, int mode)
    {
        int r = GuestPathArg(memory, pathPtr, pathLen, false, out var dir, out var p);
        if (r != Success) return r;
        if (p.Length == 0 || dir.Fs.Stat(p, out _) == WasiErrno.Success) return Neg(WasiErrno.Exist);
        return dir.Fs is IWasiPosixFileSystem fs ? Neg(fs.MakeFifo(p, (uint)mode & 0xFFF & ~Umask)) : Neg(WasiErrno.NotSup);
    }

    // ------------------------------------------------------------------ pipes

    private int Px_pipe(LinearMemory memory, Abi abi, ulong fdsOutPtr)
    {
        if (!TryBytes(memory, fdsOutPtr, 8, out _)) return Neg(WasiErrno.Fault);
        AnonymousPipeServerStream server;
        AnonymousPipeClientStream client;
        try
        {
            server = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
            client = new AnonymousPipeClientStream(PipeDirection.Out, server.ClientSafePipeHandle);
        }
        catch (IOException e)
        {
            Report("pipe", e);
            return Neg(WasiErrno.Nfile);
        }
        var traffic = new PipeTraffic();
        var reader = new StreamDescriptor(server, null) { Kind = WasiFileType.Unknown, Owned = true, Pipe = traffic, RightsBase = RightFdRead | PollRight, RightsInheriting = 0 };
        traffic.Reader = reader;
        int rfd = Add(reader);
        int wfd = Add(new StreamDescriptor(null, client) { Kind = WasiFileType.Unknown, Owned = true, Pipe = traffic, RightsBase = RightFdWrite | PollRight, RightsInheriting = 0 });
        WriteU32(memory, fdsOutPtr, (uint)rfd);
        WriteU32(memory, fdsOutPtr + 4, (uint)wfd);
        return Success;
    }

    private const ulong PollRight = 1UL << 27; // poll_fd_readwrite

    // ------------------------------------------------------------------ working directory, environment, umask

    private int Px_proc_chdir(LinearMemory memory, Abi abi, ulong pathPtr, int pathLen)
    {
        if (pathLen < 0 || !TryReadString(memory, pathPtr, (ulong)pathLen, out var dir)) return Neg(WasiErrno.Fault);
        if (!dir.StartsWith('/')) return Neg(WasiErrno.Inval);
        lock (_lock) _cwd = dir;
        return Success;
    }

    private int Px_proc_setenv(LinearMemory memory, Abi abi, ulong namePtr, int nameLen, ulong valuePtr, int valueLen, int hasValue)
    {
        if (nameLen < 0 || !TryReadString(memory, namePtr, (ulong)nameLen, out var name)) return Neg(WasiErrno.Fault);
        string? value = null;
        if (hasValue != 0 && (valueLen < 0 || !TryReadString(memory, valuePtr, (ulong)valueLen, out value))) return Neg(WasiErrno.Fault);
        if (name.Length == 0 || name.Contains('=')) return Neg(WasiErrno.Inval);
        lock (_lock)
        {
            _environment ??= InitialEnvironment();
            if (value == null) _environment.Remove(name);
            else _environment[name] = value;
        }
        return Success;
    }

    private int Px_proc_umask(LinearMemory memory, Abi abi, int mask)
    {
        lock (_lock)
        {
            uint prev = _umask;
            _umask = (uint)mask & 0x1FF;
            return (int)prev;
        }
    }
}

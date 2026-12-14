using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Wasm2Cs.Wasi;

/// <summary>
/// <see cref="HostFileSystem"/> on Linux: the root is held open, and every call walks from it with
/// <c>openat</c> one component at a time without following a link (<c>O_NOFOLLOW</c>), then acts
/// with the <c>*at</c> call on the last component. Nothing outside the root can be reached, even
/// when what is under it changes while the guest runs.
/// </summary>
internal sealed unsafe class LinuxAtFileSystem : IWasiPosixFileSystem, IDisposable
{
    private readonly int _root;
    private int _disposed;

    private LinuxAtFileSystem(int root) => _root = root;

    /// <summary>Told of an error that has no errno of its own (the call fails with EIO).</summary>
    internal Action<string, Exception>? Errors;

    /// <summary>The errno of <paramref name="ex"/>, telling <see cref="Errors"/> of one that has none (EIO).</summary>
    internal WasiErrno Fail(Exception ex, [System.Runtime.CompilerServices.CallerMemberName] string op = "")
    {
        var e = PathHostFileSystem.Errno(ex);
        if (e == WasiErrno.Io) Errors?.Invoke(op, ex);
        return e;
    }

    // ------------------------------------------------------------------ constants

    // O_DIRECTORY and O_NOFOLLOW are those of arm and arm64; x86 and x64 have the generic ones.
    private static readonly bool s_arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm;
    private const int O_RDONLY = 0, O_WRONLY = 1, O_RDWR = 2, O_CREAT = 0x40, O_EXCL = 0x80, O_TRUNC = 0x200;
    private const int O_NOCTTY = 0x100, O_CLOEXEC = 0x80000, O_PATH = 0x200000;
    private static readonly int O_DIRECTORY = s_arm ? 0x4000 : 0x10000;
    private static readonly int O_NOFOLLOW = s_arm ? 0x8000 : 0x20000;
    private const int AT_SYMLINK_NOFOLLOW = 0x100, AT_REMOVEDIR = 0x200, AT_EMPTY_PATH = 0x1000;
    private const uint STATX_BASIC_STATS = 0x7FF;
    private const long UTIME_OMIT = (1L << 30) - 2;

    /// <summary>The file system of <paramref name="root"/>, or null where this way is not available.</summary>
    public static LinuxAtFileSystem? TryOpen(string root)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64)) return null;
        try
        {
            int fd = Open(-100, root, O_PATH | O_DIRECTORY | O_CLOEXEC, 0);
            if (fd < 0) return null;
            var fs = new LinuxAtFileSystem(fd);
            // The calls this class needs (statx and getdents64 came with glibc 2.28 and 2.30).
            if (fs.StatAt(fd, "", AT_EMPTY_PATH, out _) != WasiErrno.Success || fs.ReadDirectory("", out _) != WasiErrno.Success)
            {
                fs.Dispose();
                return null;
            }
            return fs;
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) close(_root);
    }

    // ------------------------------------------------------------------ libc

    [DllImport("libc", SetLastError = true)] private static extern int openat(int dirfd, byte* path, int flags, uint mode);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int mkdirat(int dirfd, byte* path, uint mode);
    [DllImport("libc", SetLastError = true)] private static extern int unlinkat(int dirfd, byte* path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int renameat(int olddirfd, byte* oldpath, int newdirfd, byte* newpath);
    [DllImport("libc", SetLastError = true)] private static extern int symlinkat(byte* target, int newdirfd, byte* linkpath);
    [DllImport("libc", SetLastError = true)] private static extern int linkat(int olddirfd, byte* oldpath, int newdirfd, byte* newpath, int flags);
    [DllImport("libc", SetLastError = true)] private static extern nint readlinkat(int dirfd, byte* path, byte* buf, nuint size);
    [DllImport("libc", SetLastError = true)] private static extern int utimensat(int dirfd, byte* path, long* times, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int futimens(int fd, long* times);
    [DllImport("libc", SetLastError = true)] private static extern int statx(int dirfd, byte* path, int flags, uint mask, byte* buf);
    [DllImport("libc", SetLastError = true)] private static extern nint getdents64(int fd, byte* buf, nuint count);
    [DllImport("libc", SetLastError = true)] private static extern int fchmod(int fd, uint mode);
    [DllImport("libc", SetLastError = true)] private static extern int fchown(int fd, int uid, int gid);
    [DllImport("libc", SetLastError = true)] private static extern int fchownat(int dirfd, byte* path, int uid, int gid, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int chmod(byte* path, uint mode);
    [DllImport("libc", SetLastError = true)] private static extern nint read(int fd, byte* buf, nuint count);
    [DllImport("libc", SetLastError = true)] private static extern nint write(int fd, byte* buf, nuint count);
    [DllImport("libc", SetLastError = true)] private static extern int mknodat(int dirfd, byte* path, uint mode, ulong dev);

    private static byte[] Z(string s)
    {
        var b = new byte[Encoding.UTF8.GetByteCount(s) + 1];
        Encoding.UTF8.GetBytes(s, b);
        return b;
    }

    private static int Open(int dirfd, string path, int flags, uint mode)
    {
        fixed (byte* p = Z(path)) return openat(dirfd, p, flags, mode);
    }

    private static WasiErrno LastErrno() => Errno(Marshal.GetLastPInvokeError());

    /// <summary>The WASI errno of a Linux errno (the same numbers on x64 and arm64).</summary>
    internal static WasiErrno Errno(int e) => e switch
    {
        1 => WasiErrno.Perm,
        2 => WasiErrno.NoEnt,
        3 => WasiErrno.Srch,
        4 => WasiErrno.Intr,
        5 => WasiErrno.Io,
        6 => WasiErrno.Nxio,
        7 => WasiErrno.TooBig,
        8 => WasiErrno.NoExec,
        9 => WasiErrno.Badf,
        10 => WasiErrno.Child,
        11 => WasiErrno.Again,
        12 => WasiErrno.NoMem,
        13 => WasiErrno.Acces,
        14 => WasiErrno.Fault,
        16 => WasiErrno.Busy,
        17 => WasiErrno.Exist,
        18 => WasiErrno.Xdev,
        19 => WasiErrno.NoDev,
        20 => WasiErrno.NotDir,
        21 => WasiErrno.IsDir,
        22 => WasiErrno.Inval,
        23 => WasiErrno.Nfile,
        24 => WasiErrno.Mfile,
        25 => WasiErrno.NoTty,
        26 => WasiErrno.TxtBsy,
        27 => WasiErrno.Fbig,
        28 => WasiErrno.NoSpc,
        29 => WasiErrno.Spipe,
        30 => WasiErrno.Rofs,
        31 => WasiErrno.Mlink,
        32 => WasiErrno.Pipe,
        33 => WasiErrno.Dom,
        34 => WasiErrno.Range,
        35 => WasiErrno.Deadlk,
        36 => WasiErrno.NameTooLong,
        37 => WasiErrno.NoLck,
        38 => WasiErrno.NoSys,
        39 => WasiErrno.NotEmpty,
        40 => WasiErrno.Loop,
        42 => WasiErrno.NoMsg,
        43 => WasiErrno.Idrm,
        67 => WasiErrno.NoLink,
        71 => WasiErrno.Proto,
        72 => WasiErrno.Multihop,
        74 => WasiErrno.BadMsg,
        75 => WasiErrno.Overflow,
        84 => WasiErrno.Ilseq,
        88 => WasiErrno.NotSock,
        89 => WasiErrno.DestAddrReq,
        90 => WasiErrno.MsgSize,
        91 => WasiErrno.ProtoType,
        92 => WasiErrno.NoProtoOpt,
        93 => WasiErrno.ProtoNoSupport,
        95 => WasiErrno.NotSup,
        97 => WasiErrno.AfNoSupport,
        98 => WasiErrno.AddrInUse,
        99 => WasiErrno.AddrNotAvail,
        100 => WasiErrno.NetDown,
        101 => WasiErrno.NetUnreach,
        102 => WasiErrno.NetReset,
        103 => WasiErrno.ConnAborted,
        104 => WasiErrno.ConnReset,
        105 => WasiErrno.NoBufs,
        106 => WasiErrno.IsConn,
        107 => WasiErrno.NotConn,
        110 => WasiErrno.TimedOut,
        111 => WasiErrno.ConnRefused,
        113 => WasiErrno.HostUnreach,
        114 => WasiErrno.Already,
        115 => WasiErrno.InProgress,
        116 => WasiErrno.Stale,
        122 => WasiErrno.Dquot,
        125 => WasiErrno.Canceled,
        130 => WasiErrno.OwnerDead,
        131 => WasiErrno.NotRecoverable,
        _ => WasiErrno.Io,
    };

    // ------------------------------------------------------------------ walking

    /// <summary>
    /// A descriptor of the directory that holds <paramref name="path"/> (opened component by
    /// component from the root, never through a link; the caller closes it unless it is the
    /// root), and the last component. The root itself has no parent: <see cref="WasiErrno.Busy"/>.
    /// </summary>
    private WasiErrno Parent(string path, out int dirfd, out string name)
    {
        dirfd = _root;
        name = "";
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return WasiErrno.Busy;
        foreach (var p in parts)
            if (p is "." or "..") return WasiErrno.NotCapable;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            int next = Open(dirfd, parts[i], O_PATH | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC, 0);
            var err = next < 0 ? LastErrno() : WasiErrno.Success;
            // Linux answers a link opened with O_DIRECTORY | O_NOFOLLOW with ENOTDIR.
            if (err == WasiErrno.NotDir && StatAt(dirfd, parts[i], 0, out var st) == WasiErrno.Success && st.Type == WasiFileType.SymbolicLink)
                err = WasiErrno.Loop;
            if (dirfd != _root) close(dirfd);
            if (next < 0)
            {
                dirfd = -1;
                // A link where a directory should be: changed under the guest, or a file.
                return err == WasiErrno.Loop ? WasiErrno.NotCapable : err;
            }
            dirfd = next;
        }
        name = parts[^1];
        return WasiErrno.Success;
    }

    private void Release(int dirfd)
    {
        if (dirfd >= 0 && dirfd != _root) close(dirfd);
    }

    /// <summary>Runs <paramref name="op"/> on the parent descriptor and name of <paramref name="path"/>.</summary>
    private WasiErrno At(string path, Func<int, byte[], int> op, WasiErrno onRoot)
    {
        var e = Parent(path, out int dirfd, out var name);
        if (e == WasiErrno.Busy) return onRoot;
        if (e != WasiErrno.Success) return e;
        try
        {
            return op(dirfd, Z(name)) < 0 ? LastErrno() : WasiErrno.Success;
        }
        finally
        {
            Release(dirfd);
        }
    }

    // ------------------------------------------------------------------ stat

    private WasiErrno StatAt(int dirfd, string name, int flags, out WasiFileStat stat)
    {
        stat = default;
        var buf = stackalloc byte[256];
        int r;
        fixed (byte* p = Z(name)) r = statx(dirfd, p, flags | AT_SYMLINK_NOFOLLOW, STATX_BASIC_STATS, buf);
        if (r < 0) return LastErrno();
        stat = FromStatx(new ReadOnlySpan<byte>(buf, 256));
        return WasiErrno.Success;
    }

    internal static WasiFileStat FromStatx(ReadOnlySpan<byte> b)
    {
        uint nlink = BinaryPrimitives.ReadUInt32LittleEndian(b[16..]);
        ushort mode = BinaryPrimitives.ReadUInt16LittleEndian(b[28..]);
        ulong ino = BinaryPrimitives.ReadUInt64LittleEndian(b[32..]);
        ulong size = BinaryPrimitives.ReadUInt64LittleEndian(b[40..]);
        ulong devMajor = BinaryPrimitives.ReadUInt32LittleEndian(b[136..]);
        ulong devMinor = BinaryPrimitives.ReadUInt32LittleEndian(b[140..]);
        ulong dev = ((devMajor & 0xFFFFF000UL) << 32) | ((devMajor & 0xFFFUL) << 8) | ((devMinor & 0xFFFFFF00UL) << 12) | (devMinor & 0xFFUL);
        return new WasiFileStat(dev, ino, TypeOfMode(mode), nlink, size, Time(b[64..]), Time(b[112..]), Time(b[96..]));

        static ulong Time(ReadOnlySpan<byte> ts)
        {
            long sec = BinaryPrimitives.ReadInt64LittleEndian(ts);
            uint nsec = BinaryPrimitives.ReadUInt32LittleEndian(ts[8..]);
            return sec < 0 ? 0 : (ulong)sec * 1_000_000_000UL + nsec;
        }
    }

    private static WasiFileType TypeOfMode(ushort mode) => (mode & 0xF000) switch
    {
        0x4000 => WasiFileType.Directory,
        0x8000 => WasiFileType.RegularFile,
        0xA000 => WasiFileType.SymbolicLink,
        0x2000 => WasiFileType.CharacterDevice,
        0x6000 => WasiFileType.BlockDevice,
        0xC000 => WasiFileType.SocketStream,
        _ => WasiFileType.Unknown,
    };

    public WasiErrno Stat(string path, out WasiFileStat stat)
    {
        stat = default;
        var e = Parent(path, out int dirfd, out var name);
        if (e == WasiErrno.Busy) return StatAt(_root, "", AT_EMPTY_PATH, out stat);
        if (e != WasiErrno.Success) return e;
        try
        {
            return StatAt(dirfd, name, 0, out stat);
        }
        finally
        {
            Release(dirfd);
        }
    }

    // ------------------------------------------------------------------ files and directories

    public WasiErrno ReadLink(string path, out string target)
    {
        string t = "";
        var e = At(path, (dirfd, name) =>
        {
            var buf = new byte[4096];
            nint n;
            fixed (byte* p = name)
            fixed (byte* b = buf)
                n = readlinkat(dirfd, p, b, (nuint)buf.Length);
            if (n >= 0) t = Encoding.UTF8.GetString(buf, 0, (int)n);
            return (int)Math.Min(n, 0);
        }, WasiErrno.Inval);
        target = t;
        return e;
    }

    public WasiErrno OpenFile(string path, WasiOpenFlags flags, out IWasiFile? file) => OpenFile(path, flags, 0x1B6, out file);

    public WasiErrno OpenFile(string path, WasiOpenFlags flags, uint mode, out IWasiFile? file)
    {
        file = null;
        var e = Parent(path, out int dirfd, out var name);
        if (e == WasiErrno.Busy) return WasiErrno.IsDir;
        if (e != WasiErrno.Success) return e;
        try
        {
            bool write = (flags & (WasiOpenFlags.Write | WasiOpenFlags.Truncate)) != 0;
            int f = write ? ((flags & WasiOpenFlags.Read) != 0 ? O_RDWR : O_WRONLY) : O_RDONLY;
            if ((flags & WasiOpenFlags.Create) != 0) f |= O_CREAT;
            if ((flags & WasiOpenFlags.Exclusive) != 0) f |= O_EXCL;
            if ((flags & WasiOpenFlags.Truncate) != 0) f |= O_TRUNC;
            // A terminal the guest opens never becomes the controlling terminal of the host's process.
            int fd = Open(dirfd, name, f | O_NOFOLLOW | O_NOCTTY | O_CLOEXEC, mode & 0xFFF); // less the process's umask
            if (fd < 0) return LastErrno();
            // A directory opens for reading: it is no regular file. A FIFO and a character device
            // (a terminal, /dev/null) are read and written as streams.
            if (StatAt(fd, "", AT_EMPTY_PATH, out var st) != WasiErrno.Success
                || (st.Type != WasiFileType.RegularFile && st.Type != WasiFileType.CharacterDevice && !IsFifo(fd)))
            {
                close(fd);
                return st.Type == WasiFileType.Directory ? WasiErrno.IsDir : WasiErrno.Inval;
            }
            file = new AtFile(this, new SafeFileHandle(fd, ownsHandle: true), stream: st.Type != WasiFileType.RegularFile);
            return WasiErrno.Success;
        }
        finally
        {
            Release(dirfd);
        }
    }

    public WasiErrno ReadDirectory(string path, out IReadOnlyList<WasiDirEntry> entries)
    {
        entries = [];
        int fd;
        var e = Parent(path, out int dirfd, out var name);
        if (e == WasiErrno.Busy)
        {
            fd = Open(_root, ".", O_RDONLY | O_DIRECTORY | O_CLOEXEC, 0);
        }
        else
        {
            if (e != WasiErrno.Success) return e;
            fd = Open(dirfd, name, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC, 0);
            Release(dirfd);
        }
        if (fd < 0)
        {
            e = LastErrno();
            return e == WasiErrno.Loop ? WasiErrno.NotDir : e;
        }
        try
        {
            var list = new List<WasiDirEntry>();
            var buf = new byte[32768];
            while (true)
            {
                nint n;
                fixed (byte* b = buf) n = getdents64(fd, b, (nuint)buf.Length);
                if (n < 0) return LastErrno();
                if (n == 0) break;
                int off = 0;
                while (off < n)
                {
                    ulong ino = BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(off));
                    ushort reclen = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off + 16));
                    byte type = buf[off + 18];
                    var nameSpan = buf.AsSpan(off + 19, reclen - 19);
                    int z = nameSpan.IndexOf((byte)0);
                    var entry = Encoding.UTF8.GetString(z < 0 ? nameSpan : nameSpan[..z]);
                    if (entry is not ("." or ".."))
                        list.Add(new WasiDirEntry(entry, type switch
                        {
                            4 => WasiFileType.Directory,
                            8 => WasiFileType.RegularFile,
                            10 => WasiFileType.SymbolicLink,
                            2 => WasiFileType.CharacterDevice,
                            6 => WasiFileType.BlockDevice,
                            12 => WasiFileType.SocketStream,
                            _ => WasiFileType.Unknown,
                        }, ino));
                    off += reclen;
                }
            }
            list.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            entries = list;
            return WasiErrno.Success;
        }
        finally
        {
            close(fd);
        }
    }

    public WasiErrno CreateDirectory(string path) => CreateDirectory(path, 0x1FF);

    public WasiErrno CreateDirectory(string path, uint mode) =>
        At(path, (dirfd, name) => { fixed (byte* p = name) return mkdirat(dirfd, p, mode & 0xFFF); }, WasiErrno.Exist);

    private static bool IsFifo(int fd) =>
        PosixStatAt(fd, "", AT_EMPTY_PATH, out var st) == WasiErrno.Success && (st.Mode & WasiPosixStat.TypeMask) == WasiPosixStat.TypeFifo;

    public WasiErrno MakeFifo(string path, uint mode) =>
        At(path, (dirfd, name) => { fixed (byte* p = name) return mknodat(dirfd, p, 0x1000 | (mode & 0xFFF), 0); }, WasiErrno.Exist);

    // ------------------------------------------------------------------ POSIX attributes

    private static WasiErrno PosixStatAt(int dirfd, string name, int flags, out WasiPosixStat stat)
    {
        stat = default;
        var buf = stackalloc byte[256];
        int r;
        fixed (byte* p = Z(name)) r = statx(dirfd, p, flags | AT_SYMLINK_NOFOLLOW, STATX_BASIC_STATS, buf);
        if (r < 0) return LastErrno();
        var b = new ReadOnlySpan<byte>(buf, 256);
        uint major = BinaryPrimitives.ReadUInt32LittleEndian(b[128..]), minor = BinaryPrimitives.ReadUInt32LittleEndian(b[132..]);
        ulong rdev = (((ulong)major & 0xFFFFF000UL) << 32) | (((ulong)major & 0xFFFUL) << 8) | (((ulong)minor & 0xFFFFFF00UL) << 12) | ((ulong)minor & 0xFFUL);
        stat = new WasiPosixStat(
            BinaryPrimitives.ReadUInt16LittleEndian(b[28..]),
            BinaryPrimitives.ReadUInt32LittleEndian(b[20..]),
            BinaryPrimitives.ReadUInt32LittleEndian(b[24..]),
            BinaryPrimitives.ReadUInt32LittleEndian(b[4..]),
            rdev,
            BinaryPrimitives.ReadUInt64LittleEndian(b[48..]));
        return WasiErrno.Success;
    }

    public WasiErrno PosixStat(string path, out WasiPosixStat stat)
    {
        stat = default;
        var e = Parent(path, out int dirfd, out var name);
        if (e == WasiErrno.Busy) return PosixStatAt(_root, "", AT_EMPTY_PATH, out stat);
        if (e != WasiErrno.Success) return e;
        try
        {
            return PosixStatAt(dirfd, name, 0, out stat);
        }
        finally
        {
            Release(dirfd);
        }
    }

    public WasiErrno SetMode(string path, uint mode)
    {
        // chmod follows a symbolic link: the file is opened without following one (O_PATH), and
        // its descriptor's link in /proc names the file itself.
        var e = Parent(path, out int dirfd, out var name);
        if (e == WasiErrno.Busy)
        {
            dirfd = _root;
            name = ".";
        }
        else if (e != WasiErrno.Success)
        {
            return e;
        }
        try
        {
            int fd = Open(dirfd, name, O_PATH | O_NOFOLLOW | O_CLOEXEC, 0);
            if (fd < 0) return LastErrno();
            try
            {
                if (PosixStatAt(fd, "", AT_EMPTY_PATH, out var st) == WasiErrno.Success && (st.Mode & WasiPosixStat.TypeMask) == WasiPosixStat.TypeLink)
                    return WasiErrno.NotSup;
                int r;
                fixed (byte* p = Z($"/proc/self/fd/{fd}")) r = chmod(p, mode & 0xFFF);
                return r < 0 ? LastErrno() : WasiErrno.Success;
            }
            finally
            {
                close(fd);
            }
        }
        finally
        {
            Release(dirfd);
        }
    }

    public WasiErrno SetOwner(string path, int uid, int gid)
    {
        var e = Parent(path, out int dirfd, out var name);
        if (e == WasiErrno.Busy) return fchown(_root, uid, gid) < 0 ? LastErrno() : WasiErrno.Success;
        if (e != WasiErrno.Success) return e;
        try
        {
            int r;
            fixed (byte* p = Z(name)) r = fchownat(dirfd, p, uid, gid, AT_SYMLINK_NOFOLLOW);
            return r < 0 ? LastErrno() : WasiErrno.Success;
        }
        finally
        {
            Release(dirfd);
        }
    }

    public WasiErrno RemoveDirectory(string path) =>
        At(path, (dirfd, name) => { fixed (byte* p = name) return unlinkat(dirfd, p, AT_REMOVEDIR); }, WasiErrno.Busy);

    public WasiErrno Unlink(string path) =>
        At(path, (dirfd, name) => { fixed (byte* p = name) return unlinkat(dirfd, p, 0); }, WasiErrno.IsDir);

    public WasiErrno Symlink(string target, string path)
    {
        var t = Z(target);
        return At(path, (dirfd, name) =>
        {
            fixed (byte* tp = t)
            fixed (byte* p = name)
                return symlinkat(tp, dirfd, p);
        }, WasiErrno.Exist);
    }

    /// <summary>Runs a call that names two paths, each by its parent descriptor and name.</summary>
    private WasiErrno Two(string a, string b, Func<int, byte[], int, byte[], int> op)
    {
        var e = Parent(a, out int da, out var na);
        if (e == WasiErrno.Busy) return WasiErrno.Busy;
        if (e != WasiErrno.Success) return e;
        try
        {
            e = Parent(b, out int db, out var nb);
            if (e == WasiErrno.Busy) return WasiErrno.Busy;
            if (e != WasiErrno.Success) return e;
            try
            {
                return op(da, Z(na), db, Z(nb)) < 0 ? LastErrno() : WasiErrno.Success;
            }
            finally
            {
                Release(db);
            }
        }
        finally
        {
            Release(da);
        }
    }

    public WasiErrno Rename(string from, string to) => Two(from, to, (da, na, db, nb) =>
    {
        fixed (byte* pa = na)
        fixed (byte* pb = nb)
            return renameat(da, pa, db, pb);
    });

    public WasiErrno Link(string existing, string path) => Two(existing, path, (da, na, db, nb) =>
    {
        fixed (byte* pa = na)
        fixed (byte* pb = nb)
            return linkat(da, pa, db, pb, 0);
    });

    private static void Times(long* ts, ulong? atime, ulong? mtime)
    {
        ts[0] = atime is { } a ? (long)(a / 1_000_000_000) : 0;
        ts[1] = atime is { } a2 ? (long)(a2 % 1_000_000_000) : UTIME_OMIT;
        ts[2] = mtime is { } m ? (long)(m / 1_000_000_000) : 0;
        ts[3] = mtime is { } m2 ? (long)(m2 % 1_000_000_000) : UTIME_OMIT;
    }

    public WasiErrno SetTimes(string path, ulong? accessTime, ulong? modifyTime)
    {
        long* ts = stackalloc long[4];
        Times(ts, accessTime, modifyTime);
        var e = Parent(path, out int dirfd, out var name);
        if (e == WasiErrno.Busy) return utimensat(_root, null, ts, 0) < 0 ? LastErrno() : WasiErrno.Success;
        if (e != WasiErrno.Success) return e;
        try
        {
            int r;
            fixed (byte* p = Z(name)) r = utimensat(dirfd, p, ts, AT_SYMLINK_NOFOLLOW);
            return r < 0 ? LastErrno() : WasiErrno.Success;
        }
        finally
        {
            Release(dirfd);
        }
    }

    /// <summary>An open file: a regular one, read and written at offsets, or a FIFO (<paramref name="stream"/>), which has none.</summary>
    private sealed class AtFile(LinuxAtFileSystem fs, SafeFileHandle handle, bool stream) : IWasiPosixFile, IWasiHostHandle
    {
        public SafeFileHandle Handle => handle;

        private int Fd => (int)handle.DangerousGetHandle();

        public WasiErrno Read(Span<byte> buffer, ulong offset, out int read)
        {
            read = 0;
            if (stream)
            {
                nint n;
                fixed (byte* p = buffer) n = LinuxAtFileSystem.read(Fd, p, (nuint)buffer.Length);
                if (n < 0) return LastErrno();
                read = (int)n;
                return WasiErrno.Success;
            }
            try
            {
                if (offset > long.MaxValue) return WasiErrno.Inval;
                read = RandomAccess.Read(handle, buffer, (long)offset);
                return WasiErrno.Success;
            }
            catch (Exception ex) { return fs.Fail(ex); }
        }

        public WasiErrno Write(ReadOnlySpan<byte> data, ulong offset, out int written)
        {
            written = 0;
            if (stream)
            {
                while (written < data.Length)
                {
                    nint n;
                    fixed (byte* p = data[written..]) n = LinuxAtFileSystem.write(Fd, p, (nuint)(data.Length - written));
                    if (n < 0) return written > 0 ? WasiErrno.Success : LastErrno();
                    written += (int)n;
                }
                return WasiErrno.Success;
            }
            try
            {
                if (offset > long.MaxValue) return WasiErrno.Inval;
                RandomAccess.Write(handle, data, (long)offset);
                written = data.Length;
                return WasiErrno.Success;
            }
            catch (Exception ex) { return fs.Fail(ex); }
        }

        public WasiErrno GetSize(out ulong size)
        {
            var e = Stat(out var st);
            size = st.Size;
            return e;
        }

        public WasiErrno SetSize(ulong size)
        {
            try
            {
                if (size > long.MaxValue) return WasiErrno.Fbig;
                RandomAccess.SetLength(handle, (long)size);
                return WasiErrno.Success;
            }
            catch (Exception ex) { return fs.Fail(ex); }
        }

        public WasiErrno Stat(out WasiFileStat stat) => fs.StatAt(Fd, "", AT_EMPTY_PATH, out stat);

        public WasiErrno SetTimes(ulong? accessTime, ulong? modifyTime)
        {
            long* ts = stackalloc long[4];
            Times(ts, accessTime, modifyTime);
            return futimens(Fd, ts) < 0 ? LastErrno() : WasiErrno.Success;
        }

        public WasiErrno Sync()
        {
            try
            {
                RandomAccess.FlushToDisk(handle);
                return WasiErrno.Success;
            }
            catch (Exception ex) { return fs.Fail(ex); }
        }

        public WasiErrno PosixStat(out WasiPosixStat stat) => PosixStatAt(Fd, "", AT_EMPTY_PATH, out stat);

        public WasiErrno SetMode(uint mode) => fchmod(Fd, mode & 0xFFF) < 0 ? LastErrno() : WasiErrno.Success;

        public WasiErrno SetOwner(int uid, int gid) => fchown(Fd, uid, gid) < 0 ? LastErrno() : WasiErrno.Success;

        public void Dispose() => handle.Dispose();
    }
}

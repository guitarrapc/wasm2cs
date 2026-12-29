using System.Text;
using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

public partial class WasiPreview1
{
    private const int LookupSymlinkFollow = 1;
    private const int OflagCreat = 1, OflagDirectory = 2, OflagExcl = 4, OflagTrunc = 8;
    private const int MaxSymlinks = 40;

    /// <summary>
    /// Resolves a guest path relative to a directory descriptor into a path of its file system:
    /// <c>.</c>, <c>..</c> and symbolic links (the last component's only when
    /// <paramref name="follow"/>) are resolved here, and a path that leads out of the file
    /// system's root is refused with <see cref="WasiErrno.NotCapable"/>. A link's absolute
    /// target is a path of the guest: it is followed when it is inside the directory's own
    /// preopen (its name is the guest's path of the file system's root), and refused otherwise.
    /// </summary>
    private static WasiErrno Resolve(DirectoryDescriptor dir, string guestPath, bool follow, out string path)
    {
        path = "";
        if (guestPath.Length == 0) return WasiErrno.NoEnt;
        if (guestPath.Contains('\0')) return WasiErrno.Inval;
        if (guestPath[0] == '/') return WasiErrno.NotCapable;
        bool trailing = guestPath[^1] == '/';
        if (trailing) follow = true;

        var stack = new List<string>(dir.Path.Split('/', StringSplitOptions.RemoveEmptyEntries));
        var todo = new Stack<string>();
        var parts = guestPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = parts.Length - 1; i >= 0; i--) todo.Push(parts[i]);
        int links = 0;
        while (todo.Count > 0)
        {
            string c = todo.Pop();
            if (c == ".") continue;
            if (c == "..")
            {
                if (stack.Count == 0) return WasiErrno.NotCapable;
                stack.RemoveAt(stack.Count - 1);
                continue;
            }
            stack.Add(c);
            bool last = todo.Count == 0;
            if (last && !follow) break;
            string cur = string.Join('/', stack);
            var e = dir.Fs.Stat(cur, out var st);
            if (e != WasiErrno.Success)
            {
                if (last && e == WasiErrno.NoEnt) break;
                return e;
            }
            if (st.Type == WasiFileType.SymbolicLink)
            {
                if (++links > MaxSymlinks) return WasiErrno.Loop;
                e = dir.Fs.ReadLink(cur, out var target);
                if (e != WasiErrno.Success) return e;
                if (target.Length == 0) return WasiErrno.NoEnt;
                if (target[0] == '/')
                {
                    if (dir.Root is not { } root) return WasiErrno.NotCapable;
                    if (root.Length != 0)
                    {
                        if (!target.StartsWith(root, StringComparison.Ordinal) || (target.Length > root.Length && target[root.Length] != '/'))
                            return WasiErrno.NotCapable;
                        target = target[root.Length..];
                    }
                    // From the file system's root; the cleared stack takes the link itself out too.
                    stack.Clear();
                    stack.Add("");
                }
                stack.RemoveAt(stack.Count - 1);
                if (target.Length != 0 && target[^1] == '/' && last) trailing = true;
                var tparts = target.Split('/', StringSplitOptions.RemoveEmptyEntries);
                for (int i = tparts.Length - 1; i >= 0; i--) todo.Push(tparts[i]);
            }
            else if (!last && st.Type != WasiFileType.Directory)
            {
                return WasiErrno.NotDir;
            }
        }
        path = string.Join('/', stack);
        if (trailing && dir.Fs.Stat(path, out var fin) == WasiErrno.Success && fin.Type != WasiFileType.Directory)
            return WasiErrno.NotDir;
        return WasiErrno.Success;
    }

    /// <summary>The directory descriptor and the resolved path of a path argument.</summary>
    private int PathArg(LinearMemory memory, int fd, ulong path, ulong pathLen, bool follow, out DirectoryDescriptor dir, out string resolved)
    {
        dir = null!;
        resolved = "";
        var d = Get(fd);
        if (d is not DirectoryDescriptor dd) return d == null ? Badf : E(WasiErrno.NotDir);
        dir = dd;
        if (!TryReadString(memory, path, pathLen, out var guest)) return Fault;
        return E(Resolve(dd, guest, follow, out resolved));
    }

    private int Do_path_create_directory(LinearMemory memory, Abi abi, int fd, ulong path, ulong pathLen)
    {
        int r = PathArg(memory, fd, path, pathLen, false, out var dir, out var p);
        return r != Success ? r : E(dir.Fs.CreateDirectory(p));
    }

    private int Do_path_filestat_get(LinearMemory memory, Abi abi, int fd, int flags, ulong path, ulong pathLen, ulong buf)
    {
        int r = PathArg(memory, fd, path, pathLen, (flags & LookupSymlinkFollow) != 0, out var dir, out var p);
        if (r != Success) return r;
        if (!TryBytes(memory, buf, 64, out var b)) return Fault;
        var e = dir.Fs.Stat(p, out var st);
        if (e != WasiErrno.Success) return E(e);
        WriteFileStat(b, st);
        return Success;
    }

    private int Do_path_filestat_set_times(LinearMemory memory, Abi abi, int fd, int flags, ulong path, ulong pathLen, long atim, long mtim, int fstflags)
    {
        int r = PathArg(memory, fd, path, pathLen, (flags & LookupSymlinkFollow) != 0, out var dir, out var p);
        if (r != Success) return r;
        if (!Times(fstflags, atim, mtim, out var a, out var m)) return Inval;
        return E(dir.Fs.SetTimes(p, a, m));
    }

    private int Do_path_link(LinearMemory memory, Abi abi, int oldFd, int oldFlags, ulong oldPath, ulong oldPathLen, int newFd, ulong newPath, ulong newPathLen)
    {
        int r = PathArg(memory, oldFd, oldPath, oldPathLen, (oldFlags & LookupSymlinkFollow) != 0, out var od, out var op);
        if (r != Success) return r;
        r = PathArg(memory, newFd, newPath, newPathLen, false, out var nd, out var np);
        if (r != Success) return r;
        if (!ReferenceEquals(od.Fs, nd.Fs)) return E(WasiErrno.Xdev);
        return E(od.Fs.Link(op, np));
    }

    private int Do_path_open(LinearMemory memory, Abi abi, int fd, int dirflags, ulong path, ulong pathLen, int oflags, long rightsBase, long rightsInheriting, int fdflags, ulong opened)
    {
        int r = PathArg(memory, fd, path, pathLen, (dirflags & LookupSymlinkFollow) != 0, out var dir, out var p);
        if (r != Success) return r;
        if (!TryBytes(memory, opened, 4, out _)) return Fault;
        r = OpenAt(dir, p, oflags, rightsBase, rightsInheriting, fdflags, null, EndsInSlash(memory, path, pathLen), out int nfd);
        if (r == Success) WriteU32(memory, opened, (uint)nfd);
        return r;
    }

    /// <summary>
    /// path_open on a resolved path: opens it and enters the descriptor. A file it creates gets
    /// the permission bits of <paramref name="mode"/> where the file system keeps them, or the
    /// file system's default for null.
    /// </summary>
    /// <summary>Whether a path argument ends in a slash, which names a directory.</summary>
    private static bool EndsInSlash(LinearMemory memory, ulong path, ulong pathLen) =>
        pathLen != 0 && TryBytes(memory, path + pathLen - 1, 1, out var last) && last[0] == (byte)'/';

    private int OpenAt(DirectoryDescriptor dir, string p, int oflags, long rightsBase, long rightsInheriting, int fdflags, uint? mode, bool trailingSlash, out int opened)
    {
        opened = -1;
        if ((oflags & ~0xF) != 0 || (uint)fdflags > 0x1F) return Inval;
        ulong rb = (ulong)rightsBase & RightsAll, ri = (ulong)rightsInheriting & RightsAll;
        bool create = (oflags & OflagCreat) != 0, excl = (oflags & OflagExcl) != 0;
        bool trunc = (oflags & OflagTrunc) != 0, wantDir = (oflags & OflagDirectory) != 0;
        bool write = (rb & RightFdWrite) != 0;
        bool read = (rb & RightFdRead) != 0;

        var e = dir.Fs.Stat(p, out var st);
        if (e == WasiErrno.Success)
        {
            if (create && excl) return E(WasiErrno.Exist);
            if (st.Type == WasiFileType.SymbolicLink) return E(WasiErrno.Loop);
            if (st.Type == WasiFileType.Directory)
            {
                if (write || trunc) return E(WasiErrno.IsDir);
                var dd = new DirectoryDescriptor(dir.Fs, p, null, dir.Root) { RightsBase = rb, RightsInheriting = ri, Flags = (ushort)fdflags };
                opened = Add(dd);
                return Success;
            }
            if (wantDir) return E(WasiErrno.NotDir);
        }
        else if (e == WasiErrno.NoEnt)
        {
            if (!create || wantDir) return E(WasiErrno.NoEnt);
            // A name that ends in a slash is a directory's, and open creates no directory
            // (EISDIR on Linux).
            if (trailingSlash) return E(WasiErrno.IsDir);
        }
        else
        {
            return E(e);
        }

        var flags = WasiOpenFlags.None;
        if (read || !write) flags |= WasiOpenFlags.Read;
        if (write) flags |= WasiOpenFlags.Write;
        if (create) flags |= WasiOpenFlags.Create;
        if (excl) flags |= WasiOpenFlags.Exclusive;
        if (trunc) flags |= WasiOpenFlags.Truncate;
        IWasiFile? file;
        e = mode is { } m && dir.Fs is IWasiPosixFileSystem px ? px.OpenFile(p, flags, m, out file) : dir.Fs.OpenFile(p, flags, out file);
        if (e != WasiErrno.Success) return E(e);
        var fdesc = new FileDescriptor(file!, (flags & WasiOpenFlags.Read) != 0, write) { RightsBase = rb, RightsInheriting = ri, Flags = (ushort)fdflags };
        if (file!.Stat(out var opened0) == WasiErrno.Success && opened0.Type == WasiFileType.CharacterDevice)
        {
            // A device has no offsets: wasi-libc's isatty asks for a character device that
            // cannot seek.
            fdesc.Kind = WasiFileType.CharacterDevice;
            fdesc.RightsBase &= ~NoSeekRights;
        }
        opened = Add(fdesc);
        return Success;
    }

    private int Do_path_readlink(LinearMemory memory, Abi abi, int fd, ulong path, ulong pathLen, ulong buf, ulong bufLen, ulong bufUsed)
    {
        int r = PathArg(memory, fd, path, pathLen, false, out var dir, out var p);
        if (r != Success) return r;
        if (!TryBytes(memory, buf, bufLen, out var o) || !HasWord(memory, abi, bufUsed)) return Fault;
        var e = dir.Fs.ReadLink(p, out var target);
        if (e != WasiErrno.Success) return E(e);
        var bytes = Encoding.UTF8.GetBytes(target);
        int n = Math.Min(bytes.Length, o.Length);
        bytes.AsSpan(0, n).CopyTo(o);
        WriteWord(memory, abi, bufUsed, (ulong)n);
        return Success;
    }

    private int Do_path_remove_directory(LinearMemory memory, Abi abi, int fd, ulong path, ulong pathLen)
    {
        int r = PathArg(memory, fd, path, pathLen, false, out var dir, out var p);
        if (r != Success) return r;
        if (p.Length == 0) return E(WasiErrno.Busy);
        return E(dir.Fs.RemoveDirectory(p));
    }

    private int Do_path_rename(LinearMemory memory, Abi abi, int fd, ulong oldPath, ulong oldPathLen, int newFd, ulong newPath, ulong newPathLen)
    {
        int r = PathArg(memory, fd, oldPath, oldPathLen, false, out var od, out var op);
        if (r != Success) return r;
        r = PathArg(memory, newFd, newPath, newPathLen, false, out var nd, out var np);
        if (r != Success) return r;
        if (!ReferenceEquals(od.Fs, nd.Fs)) return E(WasiErrno.Xdev);
        if (op.Length == 0 || np.Length == 0) return E(WasiErrno.Busy);
        return E(od.Fs.Rename(op, np));
    }

    private int Do_path_symlink(LinearMemory memory, Abi abi, ulong oldPath, ulong oldPathLen, int fd, ulong newPath, ulong newPathLen)
    {
        if (!TryReadString(memory, oldPath, oldPathLen, out var target)) return Fault;
        if (target.Contains('\0')) return Inval;
        int r = PathArg(memory, fd, newPath, newPathLen, false, out var dir, out var p);
        if (r != Success) return r;
        return E(dir.Fs.Symlink(target, p));
    }

    private int Do_path_unlink_file(LinearMemory memory, Abi abi, int fd, ulong path, ulong pathLen)
    {
        int r = PathArg(memory, fd, path, pathLen, false, out var dir, out var p);
        if (r != Success) return r;
        return E(dir.Fs.Unlink(p));
    }
}

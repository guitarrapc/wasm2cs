using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Wasm2Cs.Wasi;

/// <summary>
/// <see cref="HostFileSystem"/> by full paths of the host, where descriptors relative to the root
/// are not available: <see cref="WasiPreview1"/> resolves links before each call, but a directory
/// under the root replaced with a link between that and the call can lead the call out.
/// </summary>
internal sealed class PathHostFileSystem : IWasiFileSystem
{
    private readonly string Root;

    public PathHostFileSystem(string root) => Root = root;

    /// <summary>Told of an error that has no errno of its own (the call fails with EIO).</summary>
    internal Action<string, Exception>? Errors;

    /// <summary>The errno of <paramref name="ex"/>, telling <see cref="Errors"/> of one that has none (EIO).</summary>
    internal WasiErrno Fail(Exception ex, [System.Runtime.CompilerServices.CallerMemberName] string op = "")
    {
        var e = Errno(ex);
        if (e == WasiErrno.Io && ex is not IOException { HResult: 5 }) Errors?.Invoke(op, ex);
        return e;
    }

    private WasiErrno Full(string path, out string full)
    {
        full = Root;
        if (path.Length == 0) return WasiErrno.Success;
        // A name with a separator of the host's own (or a drive) would be split by the host.
        if (path.Contains('\0') || (OperatingSystem.IsWindows() && (path.Contains('\\') || path.Contains(':'))))
            return WasiErrno.NotCapable;
        full = Path.Join(Root, path.Replace('/', Path.DirectorySeparatorChar));
        return WasiErrno.Success;
    }

    private static ulong Ns(DateTime utc) => utc.Ticks < DateTime.UnixEpoch.Ticks ? 0 : (ulong)(utc - DateTime.UnixEpoch).Ticks * 100;

    private static DateTime Time(ulong ns) => DateTime.UnixEpoch.AddTicks((long)(ns / 100));

    /// <summary>A number for the file that stays the same for its path; .NET does not give the inode.</summary>
    private static ulong Inode(string full)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(full), hash);
        return BitConverter.ToUInt64(hash);
    }

    internal static WasiErrno Errno(Exception e) => e switch
    {
        FileNotFoundException or DirectoryNotFoundException => WasiErrno.NoEnt,
        UnauthorizedAccessException => WasiErrno.Acces,
        PathTooLongException => WasiErrno.NameTooLong,
        IOException io when io.HResult == 17 || io.HResult == unchecked((int)0x80070050) || io.HResult == unchecked((int)0x800700B7) => WasiErrno.Exist,
        IOException io when io.HResult == 39 || io.HResult == unchecked((int)0x80070091) => WasiErrno.NotEmpty,
        IOException io when io.HResult == 28 || io.HResult == unchecked((int)0x80070070) => WasiErrno.NoSpc,
        IOException => WasiErrno.Io,
        ArgumentException => WasiErrno.Inval,
        NotSupportedException => WasiErrno.NotSup,
        _ => WasiErrno.Io,
    };

    private static bool TryStat(string full, out WasiFileStat stat)
    {
        stat = default;
        FileSystemInfo info = new FileInfo(full);
        if (!info.Exists && info.LinkTarget == null)
        {
            info = new DirectoryInfo(full);
            if (!info.Exists) return false;
        }
        WasiFileType type;
        ulong size = 0;
        if (info.LinkTarget is { } target)
        {
            type = WasiFileType.SymbolicLink;
            size = (ulong)Encoding.UTF8.GetByteCount(target);
        }
        else if (info is DirectoryInfo || (info.Attributes & FileAttributes.Directory) != 0)
        {
            type = WasiFileType.Directory;
        }
        else
        {
            type = WasiFileType.RegularFile;
            size = (ulong)((FileInfo)info).Length;
        }
        stat = new WasiFileStat(0, Inode(info.FullName), type, 1, size,
            Ns(info.LastAccessTimeUtc), Ns(info.LastWriteTimeUtc), Ns(info.LastWriteTimeUtc));
        return true;
    }

    public WasiErrno Stat(string path, out WasiFileStat stat)
    {
        stat = default;
        var e = Full(path, out var full);
        if (e != WasiErrno.Success) return e;
        try
        {
            return TryStat(full, out stat) ? WasiErrno.Success : WasiErrno.NoEnt;
        }
        catch (Exception ex) { return Fail(ex); }
    }

    public WasiErrno ReadLink(string path, out string target)
    {
        target = "";
        var e = Full(path, out var full);
        if (e != WasiErrno.Success) return e;
        try
        {
            var t = new FileInfo(full).LinkTarget;
            if (t == null) return File.Exists(full) || Directory.Exists(full) ? WasiErrno.Inval : WasiErrno.NoEnt;
            target = OperatingSystem.IsWindows() ? t.Replace('\\', '/') : t;
            return WasiErrno.Success;
        }
        catch (Exception ex) { return Fail(ex); }
    }

    public WasiErrno OpenFile(string path, WasiOpenFlags flags, out IWasiFile? file)
    {
        file = null;
        var e = Full(path, out var full);
        if (e != WasiErrno.Success) return e;
        try
        {
            if (Directory.Exists(full)) return WasiErrno.IsDir;
            bool create = (flags & WasiOpenFlags.Create) != 0;
            var mode = create && (flags & WasiOpenFlags.Exclusive) != 0 ? FileMode.CreateNew
                : create ? FileMode.OpenOrCreate
                : FileMode.Open;
            if (mode == FileMode.CreateNew && (File.Exists(full) || new FileInfo(full).LinkTarget != null)) return WasiErrno.Exist;
            var access = (flags & WasiOpenFlags.Write) != 0 || (flags & WasiOpenFlags.Truncate) != 0
                ? ((flags & WasiOpenFlags.Read) != 0 ? FileAccess.ReadWrite : FileAccess.Write)
                : FileAccess.Read;
            var handle = File.OpenHandle(full, mode, access, FileShare.ReadWrite | FileShare.Delete);
            if ((flags & WasiOpenFlags.Truncate) != 0) RandomAccess.SetLength(handle, 0);
            file = new HostFile(this, handle, full);
            return WasiErrno.Success;
        }
        catch (Exception ex) { return Fail(ex); }
    }

    public WasiErrno ReadDirectory(string path, out IReadOnlyList<WasiDirEntry> entries)
    {
        entries = [];
        var e = Full(path, out var full);
        if (e != WasiErrno.Success) return e;
        try
        {
            if (!Directory.Exists(full)) return File.Exists(full) ? WasiErrno.NotDir : WasiErrno.NoEnt;
            var list = new List<WasiDirEntry>();
            foreach (var info in new DirectoryInfo(full).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true }))
            {
                var type = info.LinkTarget != null ? WasiFileType.SymbolicLink
                    : info is DirectoryInfo ? WasiFileType.Directory
                    : WasiFileType.RegularFile;
                list.Add(new WasiDirEntry(info.Name, type, Inode(info.FullName)));
            }
            list.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            entries = list;
            return WasiErrno.Success;
        }
        catch (Exception ex) { return Fail(ex); }
    }

    private static bool Exists(string full) => File.Exists(full) || Directory.Exists(full) || new FileInfo(full).LinkTarget != null;

    public WasiErrno CreateDirectory(string path)
    {
        var e = Full(path, out var full);
        if (e != WasiErrno.Success) return e;
        try
        {
            if (Exists(full)) return WasiErrno.Exist;
            var parent = Path.GetDirectoryName(full);
            if (parent != null && !Directory.Exists(parent)) return File.Exists(parent) ? WasiErrno.NotDir : WasiErrno.NoEnt;
            Directory.CreateDirectory(full);
            return WasiErrno.Success;
        }
        catch (Exception ex) { return Fail(ex); }
    }

    public WasiErrno RemoveDirectory(string path)
    {
        var e = Full(path, out var full);
        if (e != WasiErrno.Success) return e;
        if (path.Length == 0) return WasiErrno.Busy;
        try
        {
            if (new FileInfo(full).LinkTarget != null || File.Exists(full)) return WasiErrno.NotDir;
            if (!Directory.Exists(full)) return WasiErrno.NoEnt;
            if (Directory.EnumerateFileSystemEntries(full).Any()) return WasiErrno.NotEmpty;
            Directory.Delete(full);
            return WasiErrno.Success;
        }
        catch (Exception ex) { return Fail(ex); }
    }

    public WasiErrno Unlink(string path)
    {
        var e = Full(path, out var full);
        if (e != WasiErrno.Success) return e;
        try
        {
            var info = new FileInfo(full);
            if (info.LinkTarget != null)
            {
                // A link to a directory is a directory to Windows.
                if ((info.Attributes & FileAttributes.Directory) != 0) Directory.Delete(full);
                else File.Delete(full);
                return WasiErrno.Success;
            }
            if (Directory.Exists(full)) return WasiErrno.IsDir;
            if (!File.Exists(full)) return WasiErrno.NoEnt;
            File.Delete(full);
            return WasiErrno.Success;
        }
        catch (Exception ex) { return Fail(ex); }
    }

    public WasiErrno Rename(string from, string to)
    {
        var e = Full(from, out var src);
        if (e != WasiErrno.Success) return e;
        e = Full(to, out var dst);
        if (e != WasiErrno.Success) return e;
        try
        {
            bool srcLink = new FileInfo(src).LinkTarget != null;
            bool srcDir = !srcLink && Directory.Exists(src);
            if (!srcDir && !srcLink && !File.Exists(src)) return WasiErrno.NoEnt;
            if (src == dst) return WasiErrno.Success;
            bool dstLink = new FileInfo(dst).LinkTarget != null;
            bool dstDir = !dstLink && Directory.Exists(dst);
            if (srcDir)
            {
                if (dst.StartsWith(src + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return WasiErrno.Inval;
                if (dstLink || File.Exists(dst)) return WasiErrno.NotDir;
                if (dstDir)
                {
                    if (Directory.EnumerateFileSystemEntries(dst).Any()) return WasiErrno.NotEmpty;
                    Directory.Delete(dst);
                }
                Directory.Move(src, dst);
            }
            else
            {
                if (dstDir) return WasiErrno.IsDir;
                if (srcLink)
                {
                    if (dstLink || File.Exists(dst)) File.Delete(dst);
                    File.Move(src, dst);
                }
                else
                {
                    File.Move(src, dst, overwrite: true);
                }
            }
            return WasiErrno.Success;
        }
        catch (Exception ex) { return Fail(ex); }
    }

    public WasiErrno Symlink(string target, string path)
    {
        var e = Full(path, out var full);
        if (e != WasiErrno.Success) return e;
        try
        {
            if (Exists(full)) return WasiErrno.Exist;
            File.CreateSymbolicLink(full, OperatingSystem.IsWindows() ? target.Replace('/', '\\') : target);
            return WasiErrno.Success;
        }
        catch (Exception ex) { return Fail(ex); }
    }

    public WasiErrno Link(string existing, string path)
    {
#if NET11_0_OR_GREATER
        // File.CreateHardLink (.NET 11) takes paths, as the rest of this class does: the checks
        // of Full apply, with the same limits (see HostFileSystem). The source is linked as it is;
        // a symbolic link there is not followed where the host's link(2) does not follow it.
        var e = Full(existing, out var src);
        if (e != WasiErrno.Success) return e;
        e = Full(path, out var dst);
        if (e != WasiErrno.Success) return e;
        try
        {
            bool srcLink = new FileInfo(src).LinkTarget != null;
            if (!srcLink && Directory.Exists(src)) return WasiErrno.Perm;
            if (!srcLink && !File.Exists(src)) return WasiErrno.NoEnt;
            if (Exists(dst)) return WasiErrno.Exist;
            File.CreateHardLink(dst, src);
            return WasiErrno.Success;
        }
        catch (Exception ex) { return Fail(ex); }
#else
        return WasiErrno.NotSup;
#endif
    }

    public WasiErrno SetTimes(string path, ulong? accessTime, ulong? modifyTime)
    {
        var e = Full(path, out var full);
        if (e != WasiErrno.Success) return e;
        try
        {
            if (!Exists(full)) return WasiErrno.NoEnt;
            bool dir = Directory.Exists(full);
            if (accessTime is { } a)
            {
                if (dir) Directory.SetLastAccessTimeUtc(full, Time(a)); else File.SetLastAccessTimeUtc(full, Time(a));
            }
            if (modifyTime is { } m)
            {
                if (dir) Directory.SetLastWriteTimeUtc(full, Time(m)); else File.SetLastWriteTimeUtc(full, Time(m));
            }
            return WasiErrno.Success;
        }
        catch (Exception ex) { return Fail(ex); }
    }

    private sealed class HostFile(PathHostFileSystem fs, SafeFileHandle handle, string full) : IWasiFile, IWasiHostHandle
    {
        public SafeFileHandle Handle => handle;

        public WasiErrno Read(Span<byte> buffer, ulong offset, out int read)
        {
            read = 0;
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
            size = 0;
            try
            {
                size = (ulong)RandomAccess.GetLength(handle);
                return WasiErrno.Success;
            }
            catch (Exception ex) { return fs.Fail(ex); }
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

        public WasiErrno Stat(out WasiFileStat stat)
        {
            stat = default;
            try
            {
                var info = new FileInfo(full);
                ulong size = (ulong)RandomAccess.GetLength(handle);
                stat = new WasiFileStat(0, Inode(full), WasiFileType.RegularFile, 1, size,
                    info.Exists ? Ns(info.LastAccessTimeUtc) : 0, info.Exists ? Ns(info.LastWriteTimeUtc) : 0, info.Exists ? Ns(info.LastWriteTimeUtc) : 0);
                return WasiErrno.Success;
            }
            catch (Exception ex) { return fs.Fail(ex); }
        }

        public WasiErrno SetTimes(ulong? accessTime, ulong? modifyTime)
        {
            try
            {
                if (accessTime is { } a) File.SetLastAccessTimeUtc(handle, Time(a));
                if (modifyTime is { } m) File.SetLastWriteTimeUtc(handle, Time(m));
                return WasiErrno.Success;
            }
            catch (Exception ex) { return fs.Fail(ex); }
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

        public void Dispose() => handle.Dispose();
    }
}

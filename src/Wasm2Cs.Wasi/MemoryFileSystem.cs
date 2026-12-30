namespace Wasm2Cs.Wasi;

/// <summary>
/// A file system held in memory: nothing of the host. Files keep their data while they are open,
/// also after they are removed, as on POSIX.
/// </summary>
public sealed class MemoryFileSystem : IWasiPosixFileSystem
{
    private abstract class Node(ulong inode, ulong now)
    {
        public ulong Inode { get; } = inode;
        public ulong Links = 1;
        public ulong Atime = now, Mtime = now, Ctime = now;
        /// <summary>The twelve permission bits.</summary>
        public uint Mode = 0x1A4; // 0644
        public uint Uid, Gid;
        public abstract WasiFileType Type { get; }
        public abstract ulong Size { get; }
    }

    private sealed class DirNode : Node
    {
        public DirNode(ulong inode, ulong now) : base(inode, now) => Mode = 0x1ED; // 0755

        public readonly SortedDictionary<string, Node> Entries = new(StringComparer.Ordinal);
        public override WasiFileType Type => WasiFileType.Directory;
        public override ulong Size => 0;
    }

    private sealed class FileNode(ulong inode, ulong now) : Node(inode, now)
    {
        public byte[] Data = [];
        public ulong Length;
        /// <summary>Whether <see cref="Data"/> is a caller's array (AddSharedFile): copied before the first write.</summary>
        public bool Shared;
        public override WasiFileType Type => WasiFileType.RegularFile;
        public override ulong Size => Length;
    }

    private sealed class LinkNode : Node
    {
        public LinkNode(ulong inode, ulong now, string target) : base(inode, now)
        {
            Target = target;
            Mode = 0x1FF; // 0777
        }

        public readonly string Target;
        public override WasiFileType Type => WasiFileType.SymbolicLink;
        public override ulong Size => (ulong)System.Text.Encoding.UTF8.GetByteCount(Target);
    }

    private readonly object _lock = new();
    private readonly DirNode _root;
    private readonly TimeProvider _time;
    private ulong _nextInode = 1;

    /// <param name="timeProvider">The clock for the times of files; the system's by default.</param>
    public MemoryFileSystem(TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _root = new DirNode(_nextInode++, Now());
        _root.Links = 2;
    }

    private ulong Now() => (ulong)(_time.GetUtcNow() - DateTimeOffset.UnixEpoch).Ticks * 100;

    /// <summary>Writes a file, creating the directories on its path. For setting up a guest's files.</summary>
    public void AddFile(string path, ReadOnlySpan<byte> data) => Add(path, data.ToArray(), false, null);

    /// <summary>
    /// <see cref="AddFile"/> without the copy: the file's content is <paramref name="data"/>
    /// itself until the guest first writes to the file, which copies it. For the same large set
    /// of files given to many file systems (a language's standard library to each instance).
    /// The array is never written through this file system; the caller must not change it either.
    /// </summary>
    /// <param name="modified">
    /// The file's times, for the same file to have the same times in every file system it is
    /// given to (what a cache keyed on a modification time needs); now when null.
    /// </param>
    public void AddSharedFile(string path, byte[] data, DateTimeOffset? modified = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        Add(path, data, true, modified);
    }

    private void Add(string path, byte[] data, bool shared, DateTimeOffset? modified)
    {
        lock (_lock)
        {
            var parts = Split(path);
            var dir = _root;
            for (int i = 0; i < parts.Length - 1; i++)
            {
                if (!dir.Entries.TryGetValue(parts[i], out var n))
                {
                    var d = new DirNode(_nextInode++, Now()) { Links = 2 };
                    dir.Entries[parts[i]] = d;
                    dir.Links++;
                    n = d;
                }
                dir = n as DirNode ?? throw new IOException($"{parts[i]} is not a directory");
            }
            ulong time = modified is { } t ? (ulong)(t - DateTimeOffset.UnixEpoch).Ticks * 100 : Now();
            var f = new FileNode(_nextInode++, time) { Data = data, Length = (ulong)data.Length, Shared = shared };
            dir.Entries[parts[^1]] = f;
        }
    }

    /// <summary>Creates a directory and its parents. For setting up a guest's files.</summary>
    public void AddDirectory(string path)
    {
        lock (_lock)
        {
            var dir = _root;
            foreach (var p in Split(path))
            {
                if (!dir.Entries.TryGetValue(p, out var n))
                {
                    var d = new DirNode(_nextInode++, Now()) { Links = 2 };
                    dir.Entries[p] = d;
                    dir.Links++;
                    n = d;
                }
                dir = n as DirNode ?? throw new IOException($"{p} is not a directory");
            }
        }
    }

    /// <summary>The contents of a file, or null. For reading what a guest wrote.</summary>
    public byte[]? ReadFile(string path)
    {
        lock (_lock)
        {
            return Find(path, out var n) == WasiErrno.Success && n is FileNode f ? f.Data.AsSpan(0, (int)f.Length).ToArray() : null;
        }
    }

    private static string[] Split(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries);

    private WasiErrno Find(string path, out Node node)
    {
        node = _root;
        foreach (var p in Split(path))
        {
            if (node is not DirNode d) return WasiErrno.NotDir;
            if (!d.Entries.TryGetValue(p, out node!)) return WasiErrno.NoEnt;
        }
        return WasiErrno.Success;
    }

    /// <summary>The directory that holds <paramref name="path"/>, and the last component.</summary>
    private WasiErrno FindParent(string path, out DirNode parent, out string name)
    {
        var parts = Split(path);
        parent = _root;
        name = "";
        if (parts.Length == 0) return WasiErrno.Busy; // the root itself
        Node n = _root;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (n is not DirNode d) return WasiErrno.NotDir;
            if (!d.Entries.TryGetValue(parts[i], out n!)) return WasiErrno.NoEnt;
        }
        if (n is not DirNode pd) return WasiErrno.NotDir;
        parent = pd;
        name = parts[^1];
        return WasiErrno.Success;
    }

    private static WasiFileStat StatOf(Node n) => new(0, n.Inode, n.Type, n.Links, n.Size, n.Atime, n.Mtime, n.Ctime);

    private static WasiPosixStat PosixStatOf(Node n) =>
        new(WasiPosixStat.TypeBits(n.Type) | n.Mode, n.Uid, n.Gid, 4096, 0, (n.Size + 511) / 512);

    public WasiErrno PosixStat(string path, out WasiPosixStat stat)
    {
        lock (_lock)
        {
            var e = Find(path, out var n);
            stat = e == WasiErrno.Success ? PosixStatOf(n) : default;
            return e;
        }
    }

    public WasiErrno SetMode(string path, uint mode)
    {
        lock (_lock)
        {
            var e = Find(path, out var n);
            if (e != WasiErrno.Success) return e;
            if (n is LinkNode) return WasiErrno.NotSup;
            SetMode(n, mode);
            return WasiErrno.Success;
        }
    }

    private void SetMode(Node n, uint mode)
    {
        n.Mode = mode & 0xFFF;
        n.Ctime = Now();
    }

    public WasiErrno SetOwner(string path, int uid, int gid)
    {
        lock (_lock)
        {
            var e = Find(path, out var n);
            if (e != WasiErrno.Success) return e;
            SetOwner(n, uid, gid);
            return WasiErrno.Success;
        }
    }

    private void SetOwner(Node n, int uid, int gid)
    {
        if (uid != -1) n.Uid = (uint)uid;
        if (gid != -1) n.Gid = (uint)gid;
        n.Ctime = Now();
    }

    public WasiErrno Stat(string path, out WasiFileStat stat)
    {
        lock (_lock)
        {
            var e = Find(path, out var n);
            stat = e == WasiErrno.Success ? StatOf(n) : default;
            return e;
        }
    }

    public WasiErrno ReadLink(string path, out string target)
    {
        lock (_lock)
        {
            target = "";
            var e = Find(path, out var n);
            if (e != WasiErrno.Success) return e;
            if (n is not LinkNode l) return WasiErrno.Inval;
            target = l.Target;
            return WasiErrno.Success;
        }
    }

    public WasiErrno OpenFile(string path, WasiOpenFlags flags, out IWasiFile? file) => OpenFile(path, flags, 0x1A4, out file);

    public WasiErrno OpenFile(string path, WasiOpenFlags flags, uint mode, out IWasiFile? file)
    {
        lock (_lock)
        {
            file = null;
            var e = FindParent(path, out var parent, out var name);
            if (e == WasiErrno.Busy) return WasiErrno.IsDir;
            if (e != WasiErrno.Success) return e;
            if (parent.Entries.TryGetValue(name, out var n))
            {
                if ((flags & (WasiOpenFlags.Create | WasiOpenFlags.Exclusive)) == (WasiOpenFlags.Create | WasiOpenFlags.Exclusive)) return WasiErrno.Exist;
                if (n is DirNode) return WasiErrno.IsDir;
                if (n is not FileNode) return WasiErrno.Loop;
            }
            else
            {
                if ((flags & WasiOpenFlags.Create) == 0) return WasiErrno.NoEnt;
                n = new FileNode(_nextInode++, Now()) { Mode = mode & 0xFFF };
                parent.Entries[name] = n;
                parent.Mtime = parent.Ctime = Now();
            }
            var f = (FileNode)n;
            if ((flags & WasiOpenFlags.Truncate) != 0 && f.Length != 0)
            {
                f.Length = 0;
                f.Mtime = f.Ctime = Now();
            }
            file = new MemoryFile(this, f);
            return WasiErrno.Success;
        }
    }

    public WasiErrno ReadDirectory(string path, out IReadOnlyList<WasiDirEntry> entries)
    {
        lock (_lock)
        {
            entries = [];
            var e = Find(path, out var n);
            if (e != WasiErrno.Success) return e;
            if (n is not DirNode d) return WasiErrno.NotDir;
            entries = [.. d.Entries.Select(x => new WasiDirEntry(x.Key, x.Value.Type, x.Value.Inode))];
            d.Atime = Now();
            return WasiErrno.Success;
        }
    }

    public WasiErrno CreateDirectory(string path) => CreateDirectory(path, 0x1ED);

    public WasiErrno CreateDirectory(string path, uint mode)
    {
        lock (_lock)
        {
            var e = FindParent(path, out var parent, out var name);
            if (e == WasiErrno.Busy) return WasiErrno.Exist;
            if (e != WasiErrno.Success) return e;
            if (parent.Entries.ContainsKey(name)) return WasiErrno.Exist;
            parent.Entries[name] = new DirNode(_nextInode++, Now()) { Links = 2, Mode = mode & 0xFFF };
            parent.Links++;
            parent.Mtime = parent.Ctime = Now();
            return WasiErrno.Success;
        }
    }

    public WasiErrno RemoveDirectory(string path)
    {
        lock (_lock)
        {
            var e = FindParent(path, out var parent, out var name);
            if (e != WasiErrno.Success) return e;
            if (!parent.Entries.TryGetValue(name, out var n)) return WasiErrno.NoEnt;
            if (n is not DirNode d) return WasiErrno.NotDir;
            if (d.Entries.Count != 0) return WasiErrno.NotEmpty;
            parent.Entries.Remove(name);
            parent.Links--;
            d.Links = 0;
            parent.Mtime = parent.Ctime = Now();
            return WasiErrno.Success;
        }
    }

    public WasiErrno Unlink(string path)
    {
        lock (_lock)
        {
            var e = FindParent(path, out var parent, out var name);
            if (e == WasiErrno.Busy) return WasiErrno.IsDir;
            if (e != WasiErrno.Success) return e;
            if (!parent.Entries.TryGetValue(name, out var n)) return WasiErrno.NoEnt;
            if (n is DirNode) return WasiErrno.IsDir;
            parent.Entries.Remove(name);
            n.Links--;
            n.Ctime = parent.Mtime = parent.Ctime = Now();
            return WasiErrno.Success;
        }
    }

    public WasiErrno Rename(string from, string to)
    {
        lock (_lock)
        {
            var e = FindParent(from, out var fp, out var fname);
            if (e != WasiErrno.Success) return e;
            if (!fp.Entries.TryGetValue(fname, out var n)) return WasiErrno.NoEnt;
            e = FindParent(to, out var tp, out var tname);
            if (e != WasiErrno.Success) return e;
            if (ReferenceEquals(fp, tp) && fname == tname) return WasiErrno.Success;
            if (n is DirNode moving)
            {
                // A directory cannot move into itself.
                if (IsInside(tp, moving)) return WasiErrno.Inval;
            }
            if (tp.Entries.TryGetValue(tname, out var old))
            {
                if (ReferenceEquals(old, n)) return WasiErrno.Success;
                if (n is DirNode)
                {
                    if (old is not DirNode od) return WasiErrno.NotDir;
                    if (od.Entries.Count != 0) return WasiErrno.NotEmpty;
                    tp.Links--;
                }
                else if (old is DirNode) return WasiErrno.IsDir;
                old.Links--;
            }
            fp.Entries.Remove(fname);
            tp.Entries[tname] = n;
            if (n is DirNode) { fp.Links--; tp.Links++; }
            ulong now = Now();
            fp.Mtime = fp.Ctime = tp.Mtime = tp.Ctime = n.Ctime = now;
            return WasiErrno.Success;
        }
    }

    private bool IsInside(DirNode dir, DirNode ancestor)
    {
        if (ReferenceEquals(dir, ancestor)) return true;
        return Contains(ancestor, dir);

        static bool Contains(DirNode d, DirNode target)
        {
            foreach (var c in d.Entries.Values)
                if (c is DirNode cd && (ReferenceEquals(cd, target) || Contains(cd, target))) return true;
            return false;
        }
    }

    public WasiErrno Symlink(string target, string path)
    {
        lock (_lock)
        {
            var e = FindParent(path, out var parent, out var name);
            if (e == WasiErrno.Busy) return WasiErrno.Exist;
            if (e != WasiErrno.Success) return e;
            if (parent.Entries.ContainsKey(name)) return WasiErrno.Exist;
            parent.Entries[name] = new LinkNode(_nextInode++, Now(), target);
            parent.Mtime = parent.Ctime = Now();
            return WasiErrno.Success;
        }
    }

    public WasiErrno Link(string existing, string path)
    {
        lock (_lock)
        {
            var e = Find(existing, out var n);
            if (e != WasiErrno.Success) return e;
            if (n is DirNode) return WasiErrno.Perm;
            e = FindParent(path, out var parent, out var name);
            if (e == WasiErrno.Busy) return WasiErrno.Exist;
            if (e != WasiErrno.Success) return e;
            if (parent.Entries.ContainsKey(name)) return WasiErrno.Exist;
            parent.Entries[name] = n;
            n.Links++;
            n.Ctime = parent.Mtime = parent.Ctime = Now();
            return WasiErrno.Success;
        }
    }

    public WasiErrno SetTimes(string path, ulong? accessTime, ulong? modifyTime)
    {
        lock (_lock)
        {
            var e = Find(path, out var n);
            if (e != WasiErrno.Success) return e;
            SetTimes(n, accessTime, modifyTime);
            return WasiErrno.Success;
        }
    }

    private void SetTimes(Node n, ulong? atime, ulong? mtime)
    {
        if (atime is { } a) n.Atime = a;
        if (mtime is { } m) n.Mtime = m;
        n.Ctime = Now();
    }

    private sealed class MemoryFile(MemoryFileSystem fs, FileNode node) : IWasiPosixFile
    {
        public WasiErrno Read(Span<byte> buffer, ulong offset, out int read)
        {
            lock (fs._lock)
            {
                read = offset >= node.Length ? 0 : (int)Math.Min((ulong)buffer.Length, node.Length - offset);
                if (read > 0) node.Data.AsSpan((int)offset, read).CopyTo(buffer);
                node.Atime = fs.Now();
                return WasiErrno.Success;
            }
        }

        public WasiErrno Write(ReadOnlySpan<byte> data, ulong offset, out int written)
        {
            lock (fs._lock)
            {
                written = 0;
                ulong end = offset + (ulong)data.Length;
                if (end > int.MaxValue) return WasiErrno.Fbig;
                Reserve(end);
                if (offset > node.Length) node.Data.AsSpan((int)node.Length, (int)(offset - node.Length)).Clear();
                data.CopyTo(node.Data.AsSpan((int)offset));
                if (end > node.Length) node.Length = end;
                node.Mtime = node.Ctime = fs.Now();
                written = data.Length;
                return WasiErrno.Success;
            }
        }

        private void Reserve(ulong size)
        {
            // Every write comes through here first: a shared array is left as it is and copied.
            if ((ulong)node.Data.Length >= size && !node.Shared) return;
            node.Shared = false;
            var n = new byte[Math.Max(Math.Max((int)size, (int)node.Length), Math.Min(int.MaxValue, node.Data.Length * 2))];
            node.Data.AsSpan(0, (int)node.Length).CopyTo(n);
            node.Data = n;
        }

        public WasiErrno GetSize(out ulong size)
        {
            lock (fs._lock) size = node.Length;
            return WasiErrno.Success;
        }

        public WasiErrno SetSize(ulong size)
        {
            lock (fs._lock)
            {
                if (size > int.MaxValue) return WasiErrno.Fbig;
                Reserve(size);
                if (size > node.Length) node.Data.AsSpan((int)node.Length, (int)(size - node.Length)).Clear();
                node.Length = size;
                node.Mtime = node.Ctime = fs.Now();
                return WasiErrno.Success;
            }
        }

        public WasiErrno Stat(out WasiFileStat stat)
        {
            lock (fs._lock) stat = StatOf(node);
            return WasiErrno.Success;
        }

        public WasiErrno SetTimes(ulong? accessTime, ulong? modifyTime)
        {
            lock (fs._lock) fs.SetTimes(node, accessTime, modifyTime);
            return WasiErrno.Success;
        }

        public WasiErrno Sync() => WasiErrno.Success;

        public WasiErrno PosixStat(out WasiPosixStat stat)
        {
            lock (fs._lock) stat = PosixStatOf(node);
            return WasiErrno.Success;
        }

        public WasiErrno SetMode(uint mode)
        {
            lock (fs._lock) fs.SetMode(node, mode);
            return WasiErrno.Success;
        }

        public WasiErrno SetOwner(int uid, int gid)
        {
            lock (fs._lock) fs.SetOwner(node, uid, gid);
            return WasiErrno.Success;
        }

        public void Dispose() { }
    }
}

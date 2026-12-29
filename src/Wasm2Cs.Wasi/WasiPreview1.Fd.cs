using System.Buffers.Binary;
using System.Text;
using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

public partial class WasiPreview1
{
    private static int E(WasiErrno e) => (int)e;

    private static void WriteFileStat(Span<byte> b, in WasiFileStat s)
    {
        b[..64].Clear();
        U64(b, 0, s.Device);
        U64(b, 8, s.Inode);
        b[16] = (byte)s.Type;
        U64(b, 24, s.LinkCount);
        U64(b, 32, s.Size);
        U64(b, 40, s.AccessTime);
        U64(b, 48, s.ModifyTime);
        U64(b, 56, s.ChangeTime);
    }

    private int Do_fd_advise(LinearMemory memory, Abi abi, int fd, long offset, long len, int advice)
    {
        if ((uint)advice > 5) return Inval;
        return Get(fd) switch
        {
            null => Badf,
            FileDescriptor => Success,
            DirectoryDescriptor => E(WasiErrno.IsDir),
            _ => E(WasiErrno.Spipe),
        };
    }

    private int Do_fd_allocate(LinearMemory memory, Abi abi, int fd, long offset, long len)
    {
        var d = Get(fd);
        if (d is not FileDescriptor f) return d == null ? Badf : d is DirectoryDescriptor ? E(WasiErrno.IsDir) : E(WasiErrno.Spipe);
        if (!f.CanWrite) return Badf;
        if (offset < 0 || len <= 0) return Inval;
        ulong end = (ulong)offset + (ulong)len;
        var e = f.File.GetSize(out var size);
        if (e != WasiErrno.Success) return E(e);
        return end > size ? E(f.File.SetSize(end)) : Success;
    }

    private int Do_fd_close(LinearMemory memory, Abi abi, int fd)
    {
        Descriptor? d;
        lock (_lock)
        {
            if ((uint)fd >= (uint)_fds.Count || _fds[fd] == null) return Badf;
            d = _fds[fd];
            _fds[fd] = null;
            _cloexec.Remove(fd);
            while (_fds.Count > 0 && _fds[^1] == null) _fds.RemoveAt(_fds.Count - 1);
        }
        Drop(d);
        return Success;
    }

    private int SyncFd(int fd)
    {
        switch (Get(fd))
        {
            case null: return Badf;
            case FileDescriptor f: return E(f.File.Sync());
            case StreamDescriptor s:
                s.Output?.Flush();
                return Success;
            default: return Success;
        }
    }

    private int Do_fd_datasync(LinearMemory memory, Abi abi, int fd) => SyncFd(fd);

    private int Do_fd_sync(LinearMemory memory, Abi abi, int fd) => SyncFd(fd);

    private int Do_fd_fdstat_get(LinearMemory memory, Abi abi, int fd, ulong stat)
    {
        var d = Get(fd);
        if (d == null) return Badf;
        if (!TryBytes(memory, stat, 24, out var b)) return Fault;
        b.Clear();
        b[0] = (byte)d.Type;
        BinaryPrimitives.WriteUInt16LittleEndian(b[2..], d.Flags);
        U64(b, 8, d.RightsBase);
        U64(b, 16, d.RightsInheriting);
        return Success;
    }

    private int Do_fd_fdstat_set_flags(LinearMemory memory, Abi abi, int fd, int flags)
    {
        var d = Get(fd);
        if (d == null) return Badf;
        if ((uint)flags > 0x1F) return Inval;
        d.Flags = (ushort)flags;
        return Success;
    }

    private int Do_fd_fdstat_set_rights(LinearMemory memory, Abi abi, int fd, long rightsBase, long rightsInheriting)
    {
        var d = Get(fd);
        if (d == null) return Badf;
        ulong rb = (ulong)rightsBase, ri = (ulong)rightsInheriting;
        if ((rb & ~d.RightsBase) != 0 || (ri & ~d.RightsInheriting) != 0) return E(WasiErrno.NotCapable);
        d.RightsBase = rb;
        d.RightsInheriting = ri;
        return Success;
    }

    private int Do_fd_filestat_get(LinearMemory memory, Abi abi, int fd, ulong buf)
    {
        var d = Get(fd);
        if (d == null) return Badf;
        if (!TryBytes(memory, buf, 64, out var b)) return Fault;
        WasiFileStat st;
        WasiErrno e;
        switch (d)
        {
            case FileDescriptor f: e = f.File.Stat(out st); break;
            case DirectoryDescriptor dir: e = dir.Fs.Stat(dir.Path, out st); break;
            default: st = new WasiFileStat(0, 0, d.Type, 1, 0, 0, 0, 0); e = WasiErrno.Success; break;
        }
        if (e != WasiErrno.Success) return E(e);
        WriteFileStat(b, st);
        return Success;
    }

    private int Do_fd_filestat_set_size(LinearMemory memory, Abi abi, int fd, long size)
    {
        var d = Get(fd);
        if (d is not FileDescriptor f) return d == null ? Badf : d is DirectoryDescriptor ? E(WasiErrno.IsDir) : Inval;
        if (!f.CanWrite) return Badf;
        if (size < 0) return Inval;
        return E(f.File.SetSize((ulong)size));
    }

    private const int FstAtim = 1, FstAtimNow = 2, FstMtim = 4, FstMtimNow = 8;

    private bool Times(int fstflags, long atim, long mtim, out ulong? a, out ulong? m)
    {
        a = m = null;
        if ((fstflags & ~0xF) != 0 || (fstflags & (FstAtim | FstAtimNow)) == (FstAtim | FstAtimNow) || (fstflags & (FstMtim | FstMtimNow)) == (FstMtim | FstMtimNow))
            return false;
        ulong now = ClockNow(ClockRealtime)!.Value;
        if ((fstflags & FstAtim) != 0) a = (ulong)atim;
        if ((fstflags & FstAtimNow) != 0) a = now;
        if ((fstflags & FstMtim) != 0) m = (ulong)mtim;
        if ((fstflags & FstMtimNow) != 0) m = now;
        return true;
    }

    private int Do_fd_filestat_set_times(LinearMemory memory, Abi abi, int fd, long atim, long mtim, int fstflags)
    {
        var d = Get(fd);
        if (d == null) return Badf;
        if (!Times(fstflags, atim, mtim, out var a, out var m)) return Inval;
        return d switch
        {
            FileDescriptor f => E(f.File.SetTimes(a, m)),
            DirectoryDescriptor dir => E(dir.Fs.SetTimes(dir.Path, a, m)),
            _ => Success,
        };
    }

    // ------------------------------------------------------------------ read, write

    private int ReadInto(FileDescriptor f, LinearMemory memory, List<(ulong Addr, ulong Len)> bufs, ulong offset, out ulong total)
    {
        total = 0;
        foreach (var (addr, len) in bufs)
        {
            TryBytes(memory, addr, len, out var b);
            var e = f.File.Read(b, offset + total, out int got);
            if (e != WasiErrno.Success) return total > 0 ? Success : E(e);
            total += (ulong)got;
            if (got < b.Length) break;
        }
        return Success;
    }

    private int WriteFrom(FileDescriptor f, LinearMemory memory, List<(ulong Addr, ulong Len)> bufs, ulong offset, out ulong total)
    {
        total = 0;
        foreach (var (addr, len) in bufs)
        {
            TryBytes(memory, addr, len, out var b);
            var e = f.File.Write(b, offset + total, out int put);
            if (e != WasiErrno.Success) return total > 0 ? Success : E(e);
            total += (ulong)put;
            if (put < b.Length) break;
        }
        return Success;
    }

    private int Do_fd_read(LinearMemory memory, Abi abi, int fd, ulong iovs, ulong iovsLen, ulong nread)
    {
        var d = Get(fd);
        if (d == null) return Badf;
        if (!TryIovecs(memory, abi, iovs, iovsLen, out var bufs) || !HasWord(memory, abi, nread)) return Fault;
        ulong total = 0;
        switch (d)
        {
            case StreamDescriptor { Input: not null } sd:
                // O_NONBLOCK: a read that would wait fails with EAGAIN instead. A stream cannot
                // tell whether a read would wait, so such a descriptor is read through its pump.
                if ((sd.Flags & FdflagNonblock) != 0 && bufs.Any(b => b.Item2 != 0) && !sd.Ready(out _)) return E(WasiErrno.Again);
                foreach (var (addr, len) in bufs)
                {
                    if (len == 0) continue;
                    TryBytes(memory, addr, len, out var b);
                    int got = sd.Read(b);
                    total += (uint)got;
                    // One read: what is there now, so that a reader of a terminal is not kept waiting.
                    break;
                }
                break;
            case FileDescriptor f:
                {
                    if (!f.CanRead) return Badf;
                    lock (f)
                    {
                        int r = ReadInto(f, memory, bufs, f.Position, out total);
                        if (r != Success) return r;
                        f.Position += total;
                    }
                    break;
                }
            case SocketDescriptor sock:
                {
                    int r = SocketRead(sock, memory, bufs, false, false, out total, out _);
                    if (r != Success) return r;
                    break;
                }
            case DirectoryDescriptor: return E(WasiErrno.IsDir);
            default: return Badf;
        }
        WriteWord(memory, abi, nread, (ulong)total);
        return Success;
    }

    private int Do_fd_pread(LinearMemory memory, Abi abi, int fd, ulong iovs, ulong iovsLen, long offset, ulong nread)
    {
        var d = Get(fd);
        if (d is not FileDescriptor f) return d == null ? Badf : d is DirectoryDescriptor ? E(WasiErrno.IsDir) : E(WasiErrno.Spipe);
        if (!f.CanRead) return Badf;
        if (offset < 0) return Inval;
        if (!TryIovecs(memory, abi, iovs, iovsLen, out var bufs) || !HasWord(memory, abi, nread)) return Fault;
        int r = ReadInto(f, memory, bufs, (ulong)offset, out var total);
        if (r != Success) return r;
        WriteWord(memory, abi, nread, (ulong)total);
        return Success;
    }

    private int Do_fd_write(LinearMemory memory, Abi abi, int fd, ulong iovs, ulong iovsLen, ulong nwritten)
    {
        var d = Get(fd);
        if (d == null) return Badf;
        if (!TryIovecs(memory, abi, iovs, iovsLen, out var bufs) || !HasWord(memory, abi, nwritten)) return Fault;
        ulong total = 0;
        switch (d)
        {
            case StreamDescriptor { Output: { } output } sd:
                // O_NONBLOCK on the write end of a pipe: a write takes what the pipe has room
                // for, and fails with EAGAIN when it has none.
                long room = long.MaxValue;
                if ((sd.Flags & FdflagNonblock) != 0 && sd.Pipe is { } full && bufs.Any(b => b.Item2 != 0))
                {
                    room = full.Room;
                    if (room <= 0) return E(WasiErrno.Again);
                    full.Reader?.StartPump();
                }
                foreach (var (addr, len) in bufs)
                {
                    TryBytes(memory, addr, len, out var b);
                    if (b.Length > room) b = b[..(int)room];
                    if (b.Length == 0 && len != 0) break;
                    try
                    {
                        output.Write(b);
                        if (sd.Pipe is { } traffic) Interlocked.Add(ref traffic.Written, b.Length);
                        room -= b.Length;
                    }
                    catch (IOException e)
                    {
                        Report("fd_write", e);
                        if (total > 0) break;
                        return E(WasiErrno.Io);
                    }
                    total += (ulong)b.Length;
                }
                output.Flush();
                break;
            case FileDescriptor f:
                {
                    if (!f.CanWrite) return Badf;
                    lock (f)
                    {
                        ulong at = f.Position;
                        if ((f.Flags & FdflagAppend) != 0)
                        {
                            var e = f.File.GetSize(out at);
                            if (e != WasiErrno.Success) return E(e);
                        }
                        int r = WriteFrom(f, memory, bufs, at, out total);
                        if (r != Success) return r;
                        f.Position = at + total;
                    }
                    break;
                }
            case SocketDescriptor sock:
                {
                    int r = SocketWrite(sock, memory, bufs, out total);
                    if (r != Success) return r;
                    break;
                }
            case DirectoryDescriptor: return E(WasiErrno.IsDir);
            default: return Badf;
        }
        WriteWord(memory, abi, nwritten, (ulong)total);
        return Success;
    }

    private int Do_fd_pwrite(LinearMemory memory, Abi abi, int fd, ulong iovs, ulong iovsLen, long offset, ulong nwritten)
    {
        var d = Get(fd);
        if (d is not FileDescriptor f) return d == null ? Badf : d is DirectoryDescriptor ? E(WasiErrno.IsDir) : E(WasiErrno.Spipe);
        if (!f.CanWrite) return Badf;
        if (offset < 0) return Inval;
        if (!TryIovecs(memory, abi, iovs, iovsLen, out var bufs) || !HasWord(memory, abi, nwritten)) return Fault;
        int r = WriteFrom(f, memory, bufs, (ulong)offset, out var total);
        if (r != Success) return r;
        WriteWord(memory, abi, nwritten, (ulong)total);
        return Success;
    }

    private int Do_fd_seek(LinearMemory memory, Abi abi, int fd, long offset, int whence, ulong newOffset)
    {
        var d = Get(fd);
        if (d is not FileDescriptor f) return d == null ? Badf : d is DirectoryDescriptor ? E(WasiErrno.IsDir) : E(WasiErrno.Spipe);
        if (!TryBytes(memory, newOffset, 8, out _)) return Fault;
        lock (f)
        {
            long basePos;
            switch (whence)
            {
                case 0: basePos = 0; break;
                case 1: basePos = (long)f.Position; break;
                case 2:
                    {
                        var e = f.File.GetSize(out var size);
                        if (e != WasiErrno.Success) return E(e);
                        basePos = (long)size;
                        break;
                    }
                default: return Inval;
            }
            long pos;
            try
            {
                pos = checked(basePos + offset);
            }
            catch (OverflowException)
            {
                return E(WasiErrno.Overflow);
            }
            if (pos < 0) return Inval;
            f.Position = (ulong)pos;
            WriteU64(memory, newOffset, (ulong)pos);
        }
        return Success;
    }

    private int Do_fd_tell(LinearMemory memory, Abi abi, int fd, ulong offset)
    {
        var d = Get(fd);
        if (d is not FileDescriptor f) return d == null ? Badf : d is DirectoryDescriptor ? E(WasiErrno.IsDir) : E(WasiErrno.Spipe);
        return WriteU64(memory, offset, f.Position) ? Success : Fault;
    }

    // ------------------------------------------------------------------ preopens, directories

    private int Do_fd_prestat_get(LinearMemory memory, Abi abi, int fd, ulong buf)
    {
        if (Get(fd) is not DirectoryDescriptor { Preopen: { } name }) return Badf;
        // prestat: the tag (0, a directory), then the length of its name as a word.
        if (!TryBytes(memory, buf, 2 * (ulong)abi.Word, out var b)) return Fault;
        b.Clear();
        abi.Put(b[abi.Word..], (ulong)Encoding.UTF8.GetByteCount(name));
        return Success;
    }

    private int Do_fd_prestat_dir_name(LinearMemory memory, Abi abi, int fd, ulong path, ulong pathLen)
    {
        if (Get(fd) is not DirectoryDescriptor { Preopen: { } name }) return Badf;
        var bytes = Encoding.UTF8.GetBytes(name);
        if (pathLen < (ulong)bytes.Length) return E(WasiErrno.NameTooLong);
        if (!TryBytes(memory, path, (ulong)bytes.Length, out var b)) return Fault;
        bytes.CopyTo(b);
        return Success;
    }

    private int Do_fd_readdir(LinearMemory memory, Abi abi, int fd, ulong buf, ulong bufLen, long cookie, ulong bufUsed)
    {
        var d = Get(fd);
        if (d is not DirectoryDescriptor dir) return d == null ? Badf : E(WasiErrno.NotDir);
        if (!TryBytes(memory, buf, bufLen, out var o) || !HasWord(memory, abi, bufUsed)) return Fault;
        var e = dir.Fs.ReadDirectory(dir.Path, out var entries);
        if (e != WasiErrno.Success) return E(e);
        dir.Fs.Stat(dir.Path, out var self);
        var all = new List<WasiDirEntry>(entries.Count + 2)
        {
            new(".", WasiFileType.Directory, self.Inode),
            new("..", WasiFileType.Directory, 0),
        };
        all.AddRange(entries);

        int used = 0;
        Span<byte> head = stackalloc byte[24];
        for (long i = Math.Max(0, cookie); i < all.Count && used < o.Length; i++)
        {
            var name = Encoding.UTF8.GetBytes(all[(int)i].Name);
            U64(head, 0, (ulong)(i + 1));
            U64(head, 8, all[(int)i].Inode);
            U32(head, 16, (uint)name.Length);
            head[20] = (byte)all[(int)i].Type;
            head[21] = head[22] = head[23] = 0;
            // A record that does not fit is cut at the end of the buffer: the guest sees the
            // buffer full and asks again with a larger one.
            int n = Math.Min(24, o.Length - used);
            head[..n].CopyTo(o[used..]);
            used += n;
            n = Math.Min(name.Length, o.Length - used);
            name.AsSpan(0, n).CopyTo(o[used..]);
            used += n;
        }
        WriteWord(memory, abi, bufUsed, (ulong)used);
        return Success;
    }

    private int Do_fd_renumber(LinearMemory memory, Abi abi, int fd, int to)
    {
        Descriptor? old;
        lock (_lock)
        {
            if ((uint)fd >= (uint)_fds.Count || _fds[fd] == null) return Badf;
            if ((uint)to >= (uint)_fds.Count || _fds[to] == null) return Badf;
            if (fd == to) return Success;
            old = _fds[to];
            _fds[to] = _fds[fd];
            _fds[fd] = null;
            _cloexec.Remove(to);
            if (_cloexec.Remove(fd)) _cloexec.Add(to);
            while (_fds.Count > 0 && _fds[^1] == null) _fds.RemoveAt(_fds.Count - 1);
        }
        Drop(old);
        return Success;
    }
}

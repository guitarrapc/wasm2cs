using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

// fcntl's record locks (fd_lock: F_GETLK, F_SETLK, F_SETLKW). The locks are the instance's, as
// fcntl's are a process's: its threads share them, and the instances of a fork family (each a
// process of its own) exclude each other through a table the family shares. A file is known by
// its device and inode. Closing any descriptor of a file removes the instance's locks of it. A
// wait (F_SETLKW) ends with EINTR when a signal the guest handles arrives.
//
// On Linux, a file of a host directory is also locked at the host, so that other processes of
// the host are excluded: the family opens the file once more for its locks, and the open file
// description's locks (F_OFD_SETLK) of that one hold, at each byte, the strongest lock any
// process of the family holds there. The family's own processes cannot exclude each other
// through one description, which is what the table is for.
public partial class WasiPreview1
{
    private const int RecordGet = 0, RecordSet = 1, RecordWait = 2;
    private const int RecordRead = 0, RecordWrite = 1, RecordUnlock = 2;

    private sealed class RecordLock
    {
        public required WasiPreview1 Owner;
        public required bool Write;
        /// <summary>[Start, End); End is long.MaxValue for a lock to the end of the file, however long it grows.</summary>
        public long Start, End;
    }

    /// <summary>A file's record locks in the family, and the family's description of it at the host.</summary>
    private sealed class RecordFile
    {
        public List<RecordLock> Locks = [];
        /// <summary>The description whose locks stand for the family's at the host; null for a file that has none.</summary>
        public SafeFileHandle? Host;
    }

    /// <summary>The record locks of the fork family, by file; guarded by itself.</summary>
    private readonly Dictionary<(ulong Device, ulong Inode), RecordFile> _records;

    private const int F_OFD_GETLK = 36, F_OFD_SETLK = 37;

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern unsafe int HostFcntl(int fd, int cmd, void* arg);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern unsafe int HostOpen(byte* path, int flags, uint mode);

    /// <summary>Linux's struct flock on x64 and arm64 (and fcntl's lock types, which are WASI's too).</summary>
    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct HostFlock
    {
        [FieldOffset(0)] public short Type;
        [FieldOffset(2)] public short Whence;
        [FieldOffset(8)] public long Start;
        [FieldOffset(16)] public long Len;
        [FieldOffset(24)] public int Pid;
    }

    private static readonly bool s_hostRecordLocks = OperatingSystem.IsLinux()
        && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    /// <summary>
    /// Opens the family's description of the file of <paramref name="f"/> at the host, the first
    /// time: the file again, through the descriptor's link in /proc, for reading and writing
    /// when it may be, otherwise as the descriptor is open. Null for a file with no host
    /// descriptor. Called with <see cref="_records"/> held.
    /// </summary>
    private unsafe SafeFileHandle? HostRecordFile(FileDescriptor f, RecordFile file)
    {
        if (file.Host != null || !s_hostRecordLocks || f.File is not IWasiHostHandle h) return file.Host;
        bool added = false;
        try
        {
            h.Handle.DangerousAddRef(ref added);
            var path = Encoding.ASCII.GetBytes($"/proc/self/fd/{(int)h.Handle.DangerousGetHandle()}\0");
            const int O_RDONLY = 0, O_WRONLY = 1, O_RDWR = 2, O_NOCTTY = 0x100, O_CLOEXEC = 0x80000;
            int fd;
            fixed (byte* p = path)
            {
                fd = HostOpen(p, O_RDWR | O_NOCTTY | O_CLOEXEC, 0);
                if (fd < 0) fd = HostOpen(p, (f.CanWrite ? (f.CanRead ? O_RDWR : O_WRONLY) : O_RDONLY) | O_NOCTTY | O_CLOEXEC, 0);
            }
            if (fd < 0)
            {
                Report("fd_lock", new IOException($"reopening the file for its host locks failed: errno {Marshal.GetLastPInvokeError()}"));
                return null;
            }
            return file.Host = new SafeFileHandle(fd, ownsHandle: true);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        finally
        {
            if (added) h.Handle.DangerousRelease();
        }
    }

    /// <summary>fcntl <paramref name="cmd"/> (an OFD one) of <paramref name="lk"/> on the family's description; the WASI errno.</summary>
    private static unsafe WasiErrno HostRecordLock(SafeFileHandle host, int cmd, ref HostFlock lk)
    {
        int r;
        fixed (HostFlock* p = &lk) r = HostFcntl((int)host.DangerousGetHandle(), cmd, p);
        return r < 0 ? LinuxAtFileSystem.Errno(Marshal.GetLastPInvokeError()) : WasiErrno.Success;
    }

    private static HostFlock Flock(int type, long start, long end) =>
        new() { Type = (short)type, Whence = 0, Start = start, Len = end == long.MaxValue ? 0 : end - start };

    /// <summary>
    /// Sets the host's locks of the family's description in [<paramref name="s"/>,
    /// <paramref name="e"/>) to the strongest lock of the family at each byte: a lower one never
    /// fails. Called with <see cref="_records"/> held.
    /// </summary>
    private void ResyncHostRecordLocks(RecordFile file, long s, long e)
    {
        if (file.Host is not { } host) return;
        var cuts = new SortedSet<long> { s, e };
        foreach (var l in file.Locks)
        {
            if (s < l.Start && l.Start < e) cuts.Add(l.Start);
            if (s < l.End && l.End < e) cuts.Add(l.End);
        }
        long? from = null;
        int type = RecordUnlock;
        foreach (var at in cuts)
        {
            if (from is { } a && at > a)
            {
                bool any = false, write = false;
                foreach (var l in file.Locks)
                    if (l.Start <= a && at <= l.End) { any = true; write |= l.Write; }
                type = !any ? RecordUnlock : write ? RecordWrite : RecordRead;
                var lk = Flock(type, a, at);
                var err = HostRecordLock(host, F_OFD_SETLK, ref lk);
                if (err != WasiErrno.Success) Report("fd_lock", new IOException($"setting the host's lock of [{a}, {at}) failed: {err}"));
            }
            from = at;
        }
    }

    private int Px_fd_lock(LinearMemory memory, Abi abi, int fd, int cmd, ulong lockPtr)
    {
        if (!TryBytes(memory, lockPtr, 32, out var b)) return Neg(WasiErrno.Fault);
        int type = BinaryPrimitives.ReadInt32LittleEndian(b), whence = BinaryPrimitives.ReadInt32LittleEndian(b[4..]);
        long start = BinaryPrimitives.ReadInt64LittleEndian(b[8..]), len = BinaryPrimitives.ReadInt64LittleEndian(b[16..]);
        if (cmd is < RecordGet or > RecordWait || type is < RecordRead or > RecordUnlock || whence is < 0 or > 2 || cmd == RecordGet && type == RecordUnlock)
            return Neg(WasiErrno.Inval);
        var d = Get(fd);
        if (d == null) return Neg(WasiErrno.Badf);
        if (d is not FileDescriptor f) return Neg(d is DirectoryDescriptor ? WasiErrno.Badf : WasiErrno.Inval);
        if (cmd != RecordGet && (type == RecordRead && !f.CanRead || type == RecordWrite && !f.CanWrite)) return Neg(WasiErrno.Badf);
        if (f.File.Stat(out var st) != WasiErrno.Success) return Neg(WasiErrno.Io);

        // The absolute range.
        long origin = whence switch { 0 => 0, 1 => (long)f.Position, _ => (long)st.Size };
        long s, e;
        try
        {
            s = checked(origin + start);
            if (len > 0) { e = checked(s + len); }
            else if (len == 0) { e = long.MaxValue; }
            else { e = s; s = checked(s + len); }
        }
        catch (OverflowException) { return Neg(WasiErrno.Overflow); }
        if (s < 0) return Neg(WasiErrno.Inval);

        var key = (st.Device, st.Inode);
        bool hostFile = st.Type == WasiFileType.RegularFile;
        lock (_records)
        {
            if (!_records.TryGetValue(key, out var file)) _records[key] = file = new RecordFile();
            try
            {
                var host = hostFile ? HostRecordFile(f, file) : null;
                if (cmd == RecordGet)
                {
                    var other = file.Locks.FirstOrDefault(l => l.Owner != this && l.Start < e && s < l.End && (type == RecordWrite || l.Write));
                    HostFlock lk;
                    if (other != null)
                    {
                        lk = Flock(other.Write ? RecordWrite : RecordRead, other.Start, other.End);
                        lk.Pid = other.Owner._pid;
                    }
                    else
                    {
                        // Another process of the host's: the family's own description does not
                        // conflict with itself.
                        lk = Flock(type, s, e);
                        if (host != null && HostRecordLock(host, F_OFD_GETLK, ref lk) is var err && err != WasiErrno.Success) return Neg(err);
                        if (host == null) lk.Type = RecordUnlock;
                    }
                    BinaryPrimitives.WriteInt32LittleEndian(b, lk.Type);
                    if (lk.Type == RecordUnlock) return Success; // as fcntl(2) has it, only the type changes
                    BinaryPrimitives.WriteInt32LittleEndian(b[4..], 0);
                    BinaryPrimitives.WriteInt64LittleEndian(b[8..], lk.Start);
                    BinaryPrimitives.WriteInt64LittleEndian(b[16..], lk.Len);
                    BinaryPrimitives.WriteInt32LittleEndian(b[24..], lk.Pid);
                    return Success;
                }
                if (type != RecordUnlock)
                {
                    bool write = type == RecordWrite;
                    while (true)
                    {
                        WasiErrno err = WasiErrno.Success;
                        bool conflict = file.Locks.Any(l => l.Owner != this && l.Start < e && s < l.End && (write || l.Write));
                        if (!conflict && host != null)
                        {
                            // No lock of the family is in the way, so the host's lock of the range
                            // is the new one's.
                            var lk = Flock(type, s, e);
                            err = HostRecordLock(host, F_OFD_SETLK, ref lk);
                            if (err is not (WasiErrno.Success or WasiErrno.Again or WasiErrno.Acces)) return Neg(err);
                        }
                        if (!conflict && err == WasiErrno.Success) break;
                        if (cmd == RecordSet) return Neg(WasiErrno.Again);
                        if (Interrupted()) return Neg(WasiErrno.Intr);
                        // In slices: a signal does not pulse the table, nor does another process
                        // of the host.
                        Monitor.Wait(_records, 20);
                        ThrowIfEnded();
                        if (Get(fd) != d) return Neg(WasiErrno.Badf); // closed while waiting
                    }
                }
                // The instance's own locks in the range give way to the new one (or to none).
                var kept = new List<RecordLock>();
                foreach (var l in file.Locks)
                {
                    if (l.Owner != this || l.End <= s || e <= l.Start) { kept.Add(l); continue; }
                    if (l.Start < s) kept.Add(new RecordLock { Owner = this, Write = l.Write, Start = l.Start, End = s });
                    if (e < l.End) kept.Add(new RecordLock { Owner = this, Write = l.Write, Start = e, End = l.End });
                }
                if (type != RecordUnlock) kept.Add(new RecordLock { Owner = this, Write = type == RecordWrite, Start = s, End = e });
                file.Locks = kept;
                if (type == RecordUnlock) ResyncHostRecordLocks(file, s, e);
                Monitor.PulseAll(_records);
                return Success;
            }
            finally
            {
                Forget(key, file);
            }
        }
    }

    /// <summary>Drops the entry of a file the family holds no lock of, and closes its description at the host (which lets go of the host's locks).</summary>
    private void Forget((ulong, ulong) key, RecordFile file)
    {
        if (file.Locks.Count != 0) return;
        _records.Remove(key);
        file.Host?.Dispose();
    }

    /// <summary>Removes the instance's record locks of the file of a descriptor that closes (any descriptor of it, as POSIX has it).</summary>
    private void ReleaseRecordLocks(Descriptor d)
    {
        if (d is not FileDescriptor f) return;
        lock (_records)
        {
            if (!_records.Values.Any(file => file.Locks.Any(l => l.Owner == this))) return;
        }
        if (f.File.Stat(out var st) != WasiErrno.Success) return;
        ReleaseRecordLocks((st.Device, st.Inode));
    }

    private void ReleaseRecordLocks((ulong, ulong) key)
    {
        lock (_records)
        {
            if (!_records.TryGetValue(key, out var file)) return;
            if (file.Locks.RemoveAll(l => l.Owner == this) > 0) ResyncHostRecordLocks(file, 0, long.MaxValue);
            Forget(key, file);
            Monitor.PulseAll(_records);
        }
    }

    /// <summary>Removes every record lock of the instance (when it ends).</summary>
    private void ReleaseAllRecordLocks()
    {
        lock (_records)
        {
            foreach (var (key, file) in _records.ToList())
            {
                if (file.Locks.RemoveAll(l => l.Owner == this) > 0) ResyncHostRecordLocks(file, 0, long.MaxValue);
                Forget(key, file);
            }
            Monitor.PulseAll(_records);
        }
    }
}

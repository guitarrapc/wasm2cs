using System.Buffers.Binary;
using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

// fcntl's record locks (fd_lock: F_GETLK, F_SETLK, F_SETLKW). The locks are the instance's, as
// fcntl's are a process's: its threads share them, and the instances of a fork family (each a
// process of its own) exclude each other through a table the family shares. A file is known by
// its device and inode. Closing any descriptor of a file removes the instance's locks of it. A
// wait (F_SETLKW) ends with EINTR when a signal the guest handles arrives. Other processes of the
// host are not excluded.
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

    /// <summary>The record locks of the fork family, by file; guarded by itself.</summary>
    private readonly Dictionary<(ulong Device, ulong Inode), List<RecordLock>> _records;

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
        lock (_records)
        {
            _records.TryGetValue(key, out var list);
            if (cmd == RecordGet)
            {
                var other = list?.FirstOrDefault(l => l.Owner != this && l.Start < e && s < l.End && (type == RecordWrite || l.Write));
                if (other == null)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(b, RecordUnlock);
                    return Success;
                }
                BinaryPrimitives.WriteInt32LittleEndian(b, other.Write ? RecordWrite : RecordRead);
                BinaryPrimitives.WriteInt32LittleEndian(b[4..], 0);
                BinaryPrimitives.WriteInt64LittleEndian(b[8..], other.Start);
                BinaryPrimitives.WriteInt64LittleEndian(b[16..], other.End == long.MaxValue ? 0 : other.End - other.Start);
                BinaryPrimitives.WriteInt32LittleEndian(b[24..], other.Owner._pid);
                return Success;
            }
            if (type != RecordUnlock)
            {
                bool write = type == RecordWrite;
                while (_records.TryGetValue(key, out list) && list.Any(l => l.Owner != this && l.Start < e && s < l.End && (write || l.Write)))
                {
                    if (cmd == RecordSet) return Neg(WasiErrno.Again);
                    if (Interrupted()) return Neg(WasiErrno.Intr);
                    // In slices: a signal does not pulse the table.
                    Monitor.Wait(_records, 20);
                    ThrowIfEnded();
                    if (Get(fd) != d) return Neg(WasiErrno.Badf); // closed while waiting
                }
            }
            if (!_records.TryGetValue(key, out list)) _records[key] = list = [];
            // The instance's own locks in the range give way to the new one (or to none).
            var kept = new List<RecordLock>();
            foreach (var l in list)
            {
                if (l.Owner != this || l.End <= s || e <= l.Start) { kept.Add(l); continue; }
                if (l.Start < s) kept.Add(new RecordLock { Owner = this, Write = l.Write, Start = l.Start, End = s });
                if (e < l.End) kept.Add(new RecordLock { Owner = this, Write = l.Write, Start = e, End = l.End });
            }
            if (type != RecordUnlock) kept.Add(new RecordLock { Owner = this, Write = type == RecordWrite, Start = s, End = e });
            if (kept.Count == 0) _records.Remove(key);
            else _records[key] = kept;
            Monitor.PulseAll(_records);
        }
        return Success;
    }

    /// <summary>Removes the instance's record locks of the file of a descriptor that closes (any descriptor of it, as POSIX has it).</summary>
    private void ReleaseRecordLocks(Descriptor d)
    {
        if (d is not FileDescriptor f) return;
        lock (_records)
        {
            if (!_records.Values.Any(list => list.Any(l => l.Owner == this))) return;
        }
        if (f.File.Stat(out var st) != WasiErrno.Success) return;
        ReleaseRecordLocks((st.Device, st.Inode));
    }

    private void ReleaseRecordLocks((ulong, ulong) key)
    {
        lock (_records)
        {
            if (!_records.TryGetValue(key, out var list)) return;
            list.RemoveAll(l => l.Owner == this);
            if (list.Count == 0) _records.Remove(key);
            Monitor.PulseAll(_records);
        }
    }

    /// <summary>Removes every record lock of the instance (when it ends).</summary>
    private void ReleaseAllRecordLocks()
    {
        lock (_records)
        {
            foreach (var (key, list) in _records.ToList())
            {
                list.RemoveAll(l => l.Owner == this);
                if (list.Count == 0) _records.Remove(key);
            }
            Monitor.PulseAll(_records);
        }
    }
}

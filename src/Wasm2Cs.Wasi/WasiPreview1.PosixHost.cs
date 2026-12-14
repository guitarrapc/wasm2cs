using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

// The POSIX extension's views of the host: uname, the user and group database, the system
// logger, time zones, flock, terminals, host names. Each is what WasiConfig gives (nothing by
// default) rather than the host's own.
public partial class WasiPreview1
{
    private static void AppendString(List<byte> rec, string s)
    {
        var b = Encoding.UTF8.GetBytes(s);
        Span<byte> n = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(n, (uint)b.Length);
        rec.AddRange(n.ToArray());
        rec.AddRange(b);
    }

    private static void AppendU32(List<byte> rec, uint v)
    {
        Span<byte> n = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(n, v);
        rec.AddRange(n.ToArray());
    }

    // ------------------------------------------------------------------ uname

    private int Px_proc_uname(LinearMemory memory, Abi abi, ulong bufPtr, int bufLen, ulong neededPtr)
    {
        if (Config.System is not { } s) return Neg(WasiErrno.NoSys);
        var rec = new List<byte>();
        foreach (var x in new[] { s.SysName, s.NodeName, s.Release, s.Version, s.Machine }) AppendString(rec, x);
        return WriteRecord(memory, rec.ToArray(), bufPtr, bufLen, neededPtr);
    }

    // ------------------------------------------------------------------ users and groups

    private static int WriteUser(LinearMemory memory, WasiUser? u, ulong bufPtr, int bufLen, ulong neededPtr)
    {
        if (u == null) return Neg(WasiErrno.NoEnt);
        var rec = new List<byte>();
        AppendU32(rec, u.Uid);
        AppendU32(rec, u.Gid);
        AppendString(rec, u.Name);
        AppendString(rec, u.RealName);
        AppendString(rec, u.Home);
        AppendString(rec, u.Shell);
        return WriteRecord(memory, rec.ToArray(), bufPtr, bufLen, neededPtr);
    }

    private static int WriteGroup(LinearMemory memory, WasiGroup? g, ulong bufPtr, int bufLen, ulong neededPtr)
    {
        if (g == null) return Neg(WasiErrno.NoEnt);
        var rec = new List<byte>();
        AppendU32(rec, g.Gid);
        AppendString(rec, g.Name);
        return WriteRecord(memory, rec.ToArray(), bufPtr, bufLen, neededPtr);
    }

    private int Px_proc_user_by_id(LinearMemory memory, Abi abi, int uid, ulong bufPtr, int bufLen, ulong neededPtr) =>
        WriteUser(memory, Config.Users?.UserById((uint)uid), bufPtr, bufLen, neededPtr);

    private int Px_proc_user_by_name(LinearMemory memory, Abi abi, ulong namePtr, int nameLen, ulong bufPtr, int bufLen, ulong neededPtr)
    {
        if (nameLen < 0 || !TryReadString(memory, namePtr, (ulong)nameLen, out var name)) return Neg(WasiErrno.Fault);
        return WriteUser(memory, Config.Users?.UserByName(name), bufPtr, bufLen, neededPtr);
    }

    private int Px_proc_user_at(LinearMemory memory, Abi abi, int index, ulong bufPtr, int bufLen, ulong neededPtr)
    {
        var users = Config.Users?.Users ?? [];
        return WriteUser(memory, (uint)index < (uint)users.Count ? users[index] : null, bufPtr, bufLen, neededPtr);
    }

    private int Px_proc_group_by_id(LinearMemory memory, Abi abi, int gid, ulong bufPtr, int bufLen, ulong neededPtr) =>
        WriteGroup(memory, Config.Users?.GroupById((uint)gid), bufPtr, bufLen, neededPtr);

    private int Px_proc_group_by_name(LinearMemory memory, Abi abi, ulong namePtr, int nameLen, ulong bufPtr, int bufLen, ulong neededPtr)
    {
        if (nameLen < 0 || !TryReadString(memory, namePtr, (ulong)nameLen, out var name)) return Neg(WasiErrno.Fault);
        return WriteGroup(memory, Config.Users?.GroupByName(name), bufPtr, bufLen, neededPtr);
    }

    private int Px_proc_group_at(LinearMemory memory, Abi abi, int index, ulong bufPtr, int bufLen, ulong neededPtr)
    {
        var groups = Config.Users?.Groups ?? [];
        return WriteGroup(memory, (uint)index < (uint)groups.Count ? groups[index] : null, bufPtr, bufLen, neededPtr);
    }

    // ------------------------------------------------------------------ syslog

    private string _syslogIdent = "";
    private int _syslogOptions, _syslogFacility = 1; // LOG_USER

    private int Px_proc_syslog_open(LinearMemory memory, Abi abi, ulong identPtr, int identLen, int options, int facility)
    {
        if (identLen < 0 || !TryReadString(memory, identPtr, (ulong)identLen, out var ident)) return Neg(WasiErrno.Fault);
        if (facility is < 0 or > 23) return Neg(WasiErrno.Inval);
        if (Config.Syslog == null) return Neg(WasiErrno.NoSys);
        lock (_lock) (_syslogIdent, _syslogOptions, _syslogFacility) = (ident, options, facility);
        return Success;
    }

    private int Px_proc_syslog(LinearMemory memory, Abi abi, int severity, int facility, int options, ulong identPtr, int identLen, ulong msgPtr, int msgLen)
    {
        if (identLen < 0 || msgLen < 0 || !TryReadString(memory, identPtr, (ulong)identLen, out var ident) || !TryReadString(memory, msgPtr, (ulong)msgLen, out var msg))
            return Neg(WasiErrno.Fault);
        if (severity is < 0 or > 7 || facility is < 0 or > 23) return Neg(WasiErrno.Inval);
        if (Config.Syslog is not { } log) return Neg(WasiErrno.NoSys);
        try
        {
            log(new WasiSyslogMessage(severity, facility, options, ident, msg));
            return Success;
        }
        catch (Exception e)
        {
            Report("proc_syslog", e);
            return Neg(WasiErrno.Io);
        }
    }

    private int Px_proc_syslog_close(LinearMemory memory, Abi abi) => Config.Syslog == null ? Neg(WasiErrno.NoSys) : Success;

    // ------------------------------------------------------------------ time zones

    private const int ZoneNameSize = 16;

    private TimeZoneInfo ZoneNamed(string tz)
    {
        if (tz.StartsWith(':')) tz = tz[1..];
        if (tz is "" or "UTC" or "UTC0" or "GMT" or "GMT0" or "Etc/UTC") return TimeZoneInfo.Utc;
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(tz);
        }
        catch (Exception)
        {
            return TimeZoneInfo.Utc; // a zone the host does not know (or a POSIX TZ rule): UTC, as a C library does
        }
    }

    /// <summary>The abbreviation of an offset: UTC, or the numeric form tzdata gives zones without one (+09, -0330).</summary>
    private static string ZoneAbbrev(TimeZoneInfo zone, int offset)
    {
        if (offset == 0 && zone == TimeZoneInfo.Utc) return "UTC";
        int a = Math.Abs(offset);
        string s = (offset < 0 ? "-" : "+") + (a / 3600).ToString("00");
        if (a % 3600 != 0) s += (a % 3600 / 60).ToString("00");
        return s;
    }

    private int Px_clock_zone(LinearMemory memory, Abi abi, ulong tzPtr, int tzLen, int hasTZ, long t, int local, ulong outPtr)
    {
        if (!TryBytes(memory, outPtr, 64, out var o)) return Neg(WasiErrno.Fault);
        string tz = "";
        if (hasTZ != 0 && (tzLen < 0 || !TryReadString(memory, tzPtr, (ulong)tzLen, out tz))) return Neg(WasiErrno.Fault);
        var zone = hasTZ != 0 ? ZoneNamed(tz) : Config.TimeZone;
        int offset, std = (int)zone.BaseUtcOffset.TotalSeconds, other;
        bool dst;
        try
        {
            var at = DateTime.UnixEpoch.AddSeconds(t);
            DateTimeOffset instant;
            if (local != 0)
            {
                var wall = DateTime.SpecifyKind(at, DateTimeKind.Unspecified);
                var off = zone.GetUtcOffset(wall);
                instant = new DateTimeOffset(wall, off);
            }
            else
            {
                instant = new DateTimeOffset(at, TimeSpan.Zero);
            }
            offset = (int)zone.GetUtcOffset(instant).TotalSeconds;
            dst = zone.IsDaylightSavingTime(instant);
            var rule = zone.GetAdjustmentRules().FirstOrDefault(r => r.DateStart <= instant.UtcDateTime && instant.UtcDateTime <= r.DateEnd);
            int delta = rule != null ? (int)rule.DaylightDelta.TotalSeconds : 0;
            other = dst ? offset - delta : delta != 0 ? offset + delta : offset;
            if (dst) std = offset - delta;
        }
        catch (ArgumentOutOfRangeException)
        {
            offset = std;
            other = std;
            dst = false;
        }
        o.Clear();
        U32(o, 0, (uint)offset);
        U32(o, 4, dst ? 1u : 0u);
        U32(o, 8, (uint)other);
        U32(o, 12, (uint)std);
        ZoneName(o[16..], ZoneAbbrev(zone, offset));
        ZoneName(o[32..], ZoneAbbrev(zone, std));
        if (zone.SupportsDaylightSavingTime) ZoneName(o[48..], ZoneAbbrev(zone, dst ? offset : other));
        return Success;
    }

    private static void ZoneName(Span<byte> to, string s)
    {
        var b = Encoding.ASCII.GetBytes(s);
        b.AsSpan(0, Math.Min(b.Length, ZoneNameSize - 1)).CopyTo(to);
    }

    // ------------------------------------------------------------------ flock

    private sealed class FileLocks
    {
        public readonly Dictionary<Descriptor, bool> Holders = new(ReferenceEqualityComparer.Instance); // exclusive?
    }

    private readonly Dictionary<(ulong, ulong), FileLocks> _flocks = [];

    private int Px_fd_flock(LinearMemory memory, Abi abi, int fd, int @lock, int wait)
    {
        var d = Get(fd);
        if (d == null) return Neg(WasiErrno.Badf);
        if (@lock is < 0 or > 2) return Neg(WasiErrno.Inval);
        WasiFileStat st;
        switch (d)
        {
            case FileDescriptor f when f.File.Stat(out st) == WasiErrno.Success:
                break;
            case DirectoryDescriptor dd when dd.Fs.Stat(dd.Path, out st) == WasiErrno.Success:
                break;
            case SocketDescriptor:
                return Neg(WasiErrno.Inval);
            case StreamDescriptor:
                return Success; // no other opener to exclude
            default:
                return Neg(WasiErrno.Io);
        }
        var key = (st.Device, st.Inode);
        lock (_flocks)
        {
            if (!_flocks.TryGetValue(key, out var fl)) _flocks[key] = fl = new FileLocks();
            if (@lock == 0)
            {
                fl.Holders.Remove(d);
                if (fl.Holders.Count == 0) _flocks.Remove(key);
                Monitor.PulseAll(_flocks);
                return Success;
            }
            bool exclusive = @lock == 2;
            while (fl.Holders.Any(h => !ReferenceEquals(h.Key, d) && (exclusive || h.Value)))
            {
                if (wait == 0) return Neg(WasiErrno.Again);
                if (Interrupted()) return Neg(WasiErrno.Intr);
                // In slices: a signal does not pulse the lock table.
                Monitor.Wait(_flocks, 20);
                ThrowIfEnded();
            }
            fl.Holders[d] = exclusive;
            _flocks[key] = fl;
            return Success;
        }
    }

    /// <summary>Releases the flocks of a descriptor that closes.</summary>
    private void ReleaseFlocks(Descriptor d)
    {
        lock (_flocks)
        {
            if (_flocks.Count == 0) return;
            foreach (var (key, fl) in _flocks.ToList())
            {
                if (fl.Holders.Remove(d) && fl.Holders.Count == 0) _flocks.Remove(key);
            }
            Monitor.PulseAll(_flocks);
        }
    }

    // A descriptor of the guest is no terminal.
    private int Px_fd_ioctl(LinearMemory memory, Abi abi, int fd, int request, ulong arg) =>
        Get(fd) == null ? Neg(WasiErrno.Badf) : Neg(WasiErrno.NoTty);

    // The guest keeps the numbers of its own C library.
    private int Px_host_numbering(LinearMemory memory, Abi abi) => 0;

    private int Px_host_number_at(LinearMemory memory, Abi abi, int family, int index, ulong namePtr, int nameCap, ulong nameLenPtr, ulong valuePtr) =>
        Neg(WasiErrno.NoEnt);

    // ------------------------------------------------------------------ host names

    private int Px_sock_host_by_name(LinearMemory memory, Abi abi, ulong nodePtr, int nodeLen, ulong bufPtr, int bufLen, ulong neededPtr)
    {
        if (nodeLen < 0 || !TryReadString(memory, nodePtr, (ulong)nodeLen, out var node)) return Neg(WasiErrno.Fault);
        int r = Lookup(node, FamilyIPv4, out var addrs);
        if (r != Success) return r;
        var rec = new List<byte>();
        AppendU32(rec, (uint)addrs.Count);
        foreach (var a in addrs) rec.AddRange(a.GetAddressBytes());
        rec.AddRange(Encoding.UTF8.GetBytes(node));
        return WriteRecord(memory, rec.ToArray(), bufPtr, bufLen, neededPtr);
    }

    private int Px_sock_reverse_addr(LinearMemory memory, Abi abi, ulong addrPtr, ulong bufPtr, int bufLen, ulong neededPtr)
    {
        int r = ReadAddr(memory, addrPtr, out var a);
        if (r != Success) return r;
        if (a.Ip == null) return Neg(WasiErrno.AfNoSupport);
        if (Config.AllowResolve?.Invoke(a.Ip.ToString()) != true) return Neg(WasiErrno.Acces);
        string name;
        try
        {
            name = Dns.GetHostEntry(a.Ip).HostName;
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.TryAgain) { return Neg(WasiErrno.Again); }
        catch (SocketException) { return Neg(WasiErrno.NoEnt); }
        if (name.Length == 0) return Neg(WasiErrno.NoEnt);
        return WriteRecord(memory, Encoding.UTF8.GetBytes(name), bufPtr, bufLen, neededPtr);
    }

    // The services database: none.
    // getservbyname and getservbyport: the record is the port (u32), the name, the protocol,
    // the number of aliases (u32) and the aliases.
    private int Px_sock_service(LinearMemory memory, Abi abi, ulong namePtr, int nameLen, int port, int byPort, ulong protoPtr, int protoLen, ulong bufPtr, int bufLen, ulong neededPtr)
    {
        if (nameLen < 0 || protoLen < 0
            || !TryReadString(memory, namePtr, (ulong)nameLen, out var name)
            || !TryReadString(memory, protoPtr, (ulong)protoLen, out var proto))
            return Neg(WasiErrno.Fault);
        if (Config.Services is not { } services) return Neg(WasiErrno.NoEnt);
        WasiService? entry;
        try
        {
            entry = byPort != 0 ? services.ServiceByPort(port, proto) : services.ServiceByName(name, proto);
        }
        catch (Exception e)
        {
            var errno = PathHostFileSystem.Errno(e);
            if (errno == WasiErrno.Io) Report("sock_service", e);
            return Neg(errno);
        }
        if (entry == null) return Neg(WasiErrno.NoEnt);
        var rec = new List<byte>();
        AppendU32(rec, (uint)entry.Port);
        AppendString(rec, entry.Name);
        AppendString(rec, entry.Proto);
        AppendU32(rec, (uint)entry.Aliases.Count);
        foreach (var alias in entry.Aliases) AppendString(rec, alias);
        return WriteRecord(memory, rec.ToArray(), bufPtr, bufLen, neededPtr);
    }
}

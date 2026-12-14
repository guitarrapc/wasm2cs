using System.Buffers.Binary;
using System.Text;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasi;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>The POSIX extension's views of the host (uname, users, syslog, time zones, flock) of <see cref="WasiPreview1"/>.</summary>
public sealed unsafe class WasiPosixHostTests : IDisposable
{
    private readonly LinearMemory _mem = new(1);

    public void Dispose() => _mem.Dispose();

    private static int Neg(WasiErrno e) => -(int)e;
    private Span<byte> Mem(int addr, int len) => new(_mem.Base + addr, len);
    private uint U32(int addr) => BinaryPrimitives.ReadUInt32LittleEndian(Mem(addr, 4));
    private int I32(int addr) => BinaryPrimitives.ReadInt32LittleEndian(Mem(addr, 4));

    private int Str(int addr, string s)
    {
        var b = Encoding.UTF8.GetBytes(s);
        b.CopyTo(Mem(addr, b.Length));
        return b.Length;
    }

    /// <summary>The strings of a record: each a u32 length and its bytes.</summary>
    private List<string> Strings(int addr, int count)
    {
        var list = new List<string>();
        for (int i = 0; i < count; i++)
        {
            int n = (int)U32(addr);
            list.Add(Encoding.UTF8.GetString(Mem(addr + 4, n)));
            addr += 4 + n;
        }
        return list;
    }

    [Fact]
    public void NothingOfTheHostByDefault()
    {
        using var w = new WasiPreview1();
        Assert.Equal(Neg(WasiErrno.NoSys), w.proc_uname(_mem, 0, 100, 200));
        Assert.Equal(Neg(WasiErrno.NoEnt), w.proc_user_by_id(_mem, 0, 0, 100, 200));
        Assert.Equal(Neg(WasiErrno.NoSys), w.proc_syslog_open(_mem, 0, 0, 0, 1));
        Assert.Equal(0, w.host_numbering(_mem));
        Assert.Equal(Neg(WasiErrno.NoTty), w.fd_ioctl(_mem, 1, 0x5401, 0));
        Assert.Equal(Neg(WasiErrno.NoSys), w.proc_fork(_mem, 0));
        Assert.Equal(Neg(WasiErrno.NoEnt), w.sock_service(_mem, 0, Str(0, "http"), 0, 0, 100, Str(100, "tcp"), 1000, 512, 200));
    }

    [Fact]
    public void ServicesByNameAliasAndPort()
    {
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, """
                # comment
                http		80/tcp		www www-http  # WorldWideWeb HTTP
                bogus
                domain		53/udp
                domain		53/tcp
                """);
            var skipped = new List<(string, Exception)>();
            using var w = new WasiPreview1(new WasiConfig { Services = WasiServices.File(file, (op, e) => skipped.Add((op, e))) });

            Assert.Equal(Neg(WasiErrno.Range), w.sock_service(_mem, 0, Str(0, "www"), 0, 0, 100, 0, 1000, 8, 200));
            int needed = (int)U32(200);
            Assert.Equal(0, w.sock_service(_mem, 0, Str(0, "www"), 0, 0, 100, 0, 1000, needed, 200));
            Assert.Equal(80u, U32(1000));
            Assert.Equal(["http", "tcp"], Strings(1004, 2));
            int at = 1004 + 4 + 4 + 4 + 3;
            Assert.Equal(2u, U32(at));
            Assert.Equal(["www", "www-http"], Strings(at + 4, 2));
            Assert.Empty(skipped); // found before the bad line

            Assert.Equal(0, w.sock_service(_mem, 0, 0, 53, 1, 100, Str(100, "tcp"), 1000, 512, 200));
            Assert.Equal(53u, U32(1000));
            Assert.Equal(["domain", "tcp"], Strings(1004, 2));
            Assert.Equal(0u, U32(1004 + 4 + 6 + 4 + 3));
            Assert.Equal("ServiceByPort", Assert.Single(skipped).Item1);
            Assert.Equal(0, w.sock_service(_mem, 0, 0, 53, 1, 100, 0, 1000, 512, 200));
            Assert.Equal(["domain", "udp"], Strings(1004, 2));
            Assert.Equal(Neg(WasiErrno.NoEnt), w.sock_service(_mem, 0, 0, 53, 1, 100, Str(100, "sctp"), 1000, 512, 200));
            Assert.Equal(Neg(WasiErrno.NoEnt), w.sock_service(_mem, 0, Str(0, "gopher"), 0, 0, 100, 0, 1000, 512, 200));
        }
        finally { File.Delete(file); }

        using var gone = new WasiPreview1(new WasiConfig { Services = WasiServices.File(file) });
        Assert.Equal(Neg(WasiErrno.NoEnt), gone.sock_service(_mem, 0, Str(0, "http"), 0, 0, 100, 0, 1000, 512, 200));
    }

    [Fact]
    public void UnameUsersAndSyslog()
    {
        var logged = new List<WasiSyslogMessage>();
        using var w = new WasiPreview1(new WasiConfig
        {
            System = new WasiSystem("Linux", "box", "6.1", "#1", "x86_64"),
            Users = new WasiUserDatabase([new WasiUser(1000, 100, "alice", "Alice", "/home/alice", "/bin/bash")], [new WasiGroup(100, "users")]),
            Syslog = logged.Add,
        });
        Assert.Equal(Neg(WasiErrno.Range), w.proc_uname(_mem, 1000, 4, 200));
        int needed = (int)U32(200);
        Assert.Equal(0, w.proc_uname(_mem, 1000, needed, 200));
        Assert.Equal(["Linux", "box", "6.1", "#1", "x86_64"], Strings(1000, 5));

        Assert.Equal(0, w.proc_user_by_name(_mem, 0, Str(0, "alice"), 1000, 512, 200));
        Assert.Equal(1000u, U32(1000));
        Assert.Equal(100u, U32(1004));
        Assert.Equal(["alice", "Alice", "/home/alice", "/bin/bash"], Strings(1008, 4));
        Assert.Equal(0, w.proc_user_at(_mem, 0, 1000, 512, 200));
        Assert.Equal(Neg(WasiErrno.NoEnt), w.proc_user_at(_mem, 1, 1000, 512, 200));
        Assert.Equal(0, w.proc_group_by_id(_mem, 100, 1000, 512, 200));
        Assert.Equal(["users"], Strings(1004, 1));

        Assert.Equal(0, w.proc_syslog_open(_mem, 0, Str(0, "app"), 1, 3));
        Assert.Equal(0, w.proc_syslog(_mem, 6, 3, 1, 0, Str(0, "app"), 100, Str(100, "hello")));
        Assert.Equal(Neg(WasiErrno.Inval), w.proc_syslog(_mem, 9, 3, 1, 0, 3, 100, 5));
        Assert.Equal(new WasiSyslogMessage(6, 3, 1, "app", "hello"), logged.Single());
    }

    [Fact]
    public void TimeZones()
    {
        using var w = new WasiPreview1();
        // No TZ: the configured zone, UTC by default.
        Assert.Equal(0, w.clock_zone(_mem, 0, 0, 0, 1_700_000_000, 0, 100));
        Assert.Equal(0, I32(100));
        Assert.Equal("UTC", Encoding.ASCII.GetString(Mem(116, 3)));

        TimeZoneInfo tokyo;
        try
        {
            tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");
        }
        catch (TimeZoneNotFoundException)
        {
            return; // a host without the zone database
        }
        Assert.Equal(0, w.clock_zone(_mem, 0, Str(0, "Asia/Tokyo"), 1, 1_700_000_000, 0, 100));
        Assert.Equal(9 * 3600, I32(100));
        Assert.Equal(0, I32(104));
        Assert.Equal("+09", Encoding.ASCII.GetString(Mem(116, 3)));

        // A zone with daylight saving time, in summer.
        using var ny = new WasiPreview1(new WasiConfig { TimeZone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York") });
        Assert.Equal(0, ny.clock_zone(_mem, 0, 0, 0, 1_689_000_000, 0, 100)); // July 2023
        Assert.Equal(-4 * 3600, I32(100));
        Assert.Equal(1, I32(104));
        Assert.Equal(-5 * 3600, I32(108));
        Assert.Equal(-5 * 3600, I32(112));
        _ = tokyo;
    }

    [Fact]
    public void Flock()
    {
        var fs = new MemoryFileSystem();
        fs.AddFile("f", "x"u8);
        using var w = new WasiPreview1(new WasiConfig { Preopens = [new("/", fs)] });
        int Open()
        {
            Assert.Equal(0, w.path_open(_mem, 3, 0, 0, Str(0, "f"), 0, 2, 0, 0, 100));
            return (int)U32(100);
        }
        int a = Open(), b = Open();
        Assert.Equal(0, w.fd_flock(_mem, a, 1, 0));
        Assert.Equal(0, w.fd_flock(_mem, b, 1, 0)); // shared with shared
        Assert.Equal(Neg(WasiErrno.Again), w.fd_flock(_mem, b, 2, 0));
        Assert.Equal(0, w.fd_dup(_mem, a, 200));
        Assert.Equal(0, w.fd_close(_mem, a)); // the duplicate keeps the lock
        Assert.Equal(Neg(WasiErrno.Again), w.fd_flock(_mem, b, 2, 0));
        Assert.Equal(0, w.fd_close(_mem, (int)U32(200)));
        Assert.Equal(0, w.fd_flock(_mem, b, 2, 0));
        Assert.Equal(0, w.fd_flock(_mem, b, 0, 0));
    }
}

using System.Buffers.Binary;
using System.Net;
using System.Text;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasi;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>The POSIX extension's sockets of <see cref="WasiPreview1"/>, called as a translated module calls them.</summary>
public sealed unsafe class WasiPosixSocketTests : IDisposable
{
    private readonly LinearMemory _mem = new(1);

    public void Dispose() => _mem.Dispose();

    private const int IPv4 = 1, Unix = 2, Stream = 1, Dgram = 2;
    private static int Neg(WasiErrno e) => -(int)e;

    private Span<byte> Mem(int addr, int len) => new(_mem.Base + addr, len);
    private uint U32(int addr) => BinaryPrimitives.ReadUInt32LittleEndian(Mem(addr, 4));

    private int Str(int addr, string s)
    {
        var b = Encoding.UTF8.GetBytes(s);
        b.CopyTo(Mem(addr, b.Length));
        return b.Length;
    }

    /// <summary>Puts an IPv4 address record at <paramref name="addr"/>.</summary>
    private void Addr4(int addr, IPAddress ip, int port)
    {
        var r = Mem(addr, 140);
        r.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(r, IPv4);
        BinaryPrimitives.WriteUInt32LittleEndian(r[4..], (uint)port);
        ip.TryWriteBytes(r[8..], out _);
    }

    private static bool Loopback(EndPoint ep) => ep is IPEndPoint ip && IPAddress.IsLoopback(ip.Address);

    [Fact]
    public void TheNetworkIsDeniedByDefault()
    {
        using var w = new WasiPreview1();
        int fd = w.sock_open(_mem, IPv4, Stream);
        Assert.Equal(3, fd);
        Addr4(0, IPAddress.Loopback, 0);
        Assert.Equal(Neg(WasiErrno.Acces), w.sock_bind_addr(_mem, fd, 0, 0, 0));
        Assert.Equal(Neg(WasiErrno.Acces), w.sock_listen(_mem, fd, 1));
        Assert.Equal(Neg(WasiErrno.Acces), w.sock_connect_addr(_mem, fd, 0, 0, 0));
        Assert.Equal(Neg(WasiErrno.Acces), w.sock_connect(_mem, fd, 0x0100007F, 80));
        Assert.Equal(Neg(WasiErrno.Acces), w.sock_getaddrinfo(_mem, 200, Str(200, "localhost"), 300));
        // An address in numbers needs no lookup.
        Assert.Equal(0, w.sock_getaddrinfo(_mem, 200, Str(200, "10.1.2.3"), 300));
        Assert.Equal(new byte[] { 10, 1, 2, 3 }, Mem(300, 4).ToArray());
        Assert.Equal(Neg(WasiErrno.AfNoSupport), w.sock_open(_mem, 9, Stream));
        Assert.Equal(Neg(WasiErrno.NotSock), w.sock_listen(_mem, 1, 1));
    }

    [Fact]
    public void StreamSockets()
    {
        using var w = new WasiPreview1(new WasiConfig { AllowListen = Loopback, AllowConnect = Loopback });
        int server = w.sock_open(_mem, IPv4, Stream);
        Addr4(0, IPAddress.Loopback, 0);
        Assert.Equal(0, w.sock_bind_addr(_mem, server, 0, 0, 0));
        Assert.Equal(0, w.sock_listen(_mem, server, 4));
        Assert.Equal(0, w.sock_name(_mem, server, 0, 200));
        Assert.Equal((uint)IPv4, U32(200));
        int port = (int)U32(204);
        Assert.NotEqual(0, port);
        Assert.Equal(new byte[] { 127, 0, 0, 1 }, Mem(208, 4).ToArray());

        // sock_connect takes the address as it sits in sin_addr: the first octet is the low byte.
        int client = w.sock_socket(_mem, 1, 6);
        Assert.Equal(0, w.sock_connect(_mem, client, 0x0100007F, port));
        Assert.Equal(0, w.sock_accept(_mem, server, 0, 400));
        int conn = (int)U32(400);
        Assert.Equal(0, w.sock_name(_mem, conn, 1, 600));
        Assert.Equal((uint)IPv4, U32(600));

        Assert.Equal(0, w.sock_sendto_addr(_mem, client, 1000, Str(1000, "ping"), 0, 0, 0, 0, 1100));
        Assert.Equal(4u, U32(1100));
        Assert.Equal(0, w.sock_recvfrom_addr(_mem, conn, 2000, 64, 0, 2200, 1100));
        Assert.Equal("ping", Encoding.UTF8.GetString(Mem(2000, (int)U32(1100))));
        Assert.Equal(0u, U32(2200)); // a stream socket's sender: no address

        Assert.Equal(0, w.sock_getopt(_mem, conn, 9 /* SO_TYPE */, 1200));
        Assert.Equal((uint)Stream, U32(1200));
        Assert.Equal(0, w.sock_setopt(_mem, conn, 4 /* TCP_NODELAY */, 1));
        Assert.Equal(0, w.sock_getopt(_mem, conn, 4, 1200));
        Assert.NotEqual(0u, U32(1200));
        Assert.Equal(Neg(WasiErrno.NoProtoOpt), w.sock_setopt(_mem, conn, 99, 1));

        // A receive that has waited the timeout the guest set gives up.
        Assert.Equal(0, w.sock_timeout(_mem, conn, 1, 1, 50_000_000, 1300));
        Assert.Equal(0, w.sock_timeout(_mem, conn, 1, 0, 0, 1300));
        Assert.Equal(50_000_000UL, BinaryPrimitives.ReadUInt64LittleEndian(Mem(1300, 8)));
        Assert.Equal(Neg(WasiErrno.Again), w.sock_recvfrom_addr(_mem, conn, 2000, 64, 0, 0, 1100));
        // MSG_DONTWAIT does not wait.
        Assert.Equal(Neg(WasiErrno.Again), w.sock_recvfrom_addr(_mem, client, 2000, 64, 4, 0, 1100));
    }

    [Fact]
    public void DatagramSockets()
    {
        using var w = new WasiPreview1(new WasiConfig { AllowListen = Loopback, AllowConnect = Loopback });
        int a = w.sock_open(_mem, IPv4, Dgram), b = w.sock_open(_mem, IPv4, Dgram);
        Addr4(0, IPAddress.Loopback, 0);
        Assert.Equal(0, w.sock_bind_addr(_mem, a, 0, 0, 0));
        Assert.Equal(0, w.sock_bind_addr(_mem, b, 0, 0, 0));
        Assert.Equal(0, w.sock_name(_mem, b, 0, 200));
        Assert.Equal(0, w.sock_name(_mem, a, 0, 400));
        Assert.Equal(0, w.sock_sendto_addr(_mem, a, 1000, Str(1000, "datagram"), 0, 200, 0, 0, 1100));
        Assert.Equal(0, w.sock_recvfrom_addr(_mem, b, 2000, 64, 0, 600, 1100));
        Assert.Equal("datagram", Encoding.UTF8.GetString(Mem(2000, (int)U32(1100))));
        Assert.Equal(Mem(400, 12).ToArray(), Mem(600, 12).ToArray()); // the sender: a's family, port and address
    }

    [Fact]
    public void SocketPairs()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        using var w = new WasiPreview1();
        Assert.Equal(Neg(WasiErrno.NotSup), w.sock_socketpair(_mem, IPv4, Stream, 0));
        Assert.Equal(0, w.sock_socketpair(_mem, Unix, Stream, 0));
        int x = (int)U32(0), y = (int)U32(4);
        BinaryPrimitives.WriteUInt32LittleEndian(Mem(100, 4), 1000);
        BinaryPrimitives.WriteUInt32LittleEndian(Mem(104, 4), (uint)Str(1000, "pair"));
        Assert.Equal(0, w.fd_write(_mem, x, 100, 1, 108));
        Assert.Equal(0, w.sock_recvfrom_addr(_mem, y, 2000, 64, 0, 0, 1100));
        Assert.Equal("pair", Encoding.UTF8.GetString(Mem(2000, (int)U32(1100))));
        Assert.Equal(0, w.sock_name(_mem, y, 0, 200));
        Assert.Equal((uint)Unix, U32(200));
    }

    [Fact]
    public void UnixDomainSocketsUnderAHostDirectory()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateTempSubdirectory("wasisock").FullName;
        try
        {
            using var host = new HostFileSystem(dir);
            using var w = new WasiPreview1(new WasiConfig { Preopens = [new("/", host)], AllowListen = _ => true, AllowConnect = _ => true });
            int server = w.sock_open(_mem, Unix, Stream), client = w.sock_open(_mem, Unix, Stream);
            var r = Mem(0, 140);
            r.Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(r, Unix);
            BinaryPrimitives.WriteUInt32LittleEndian(r[28..], (uint)Str(32, "s.sock"));
            int pathLen = Str(200, "/s.sock");
            Assert.Equal(0, w.sock_bind_addr(_mem, server, 0, 200, pathLen));
            Assert.True(File.Exists(Path.Combine(dir, "s.sock")));
            Assert.Equal(0, w.sock_listen(_mem, server, 1));
            Assert.Equal(0, w.sock_connect_addr(_mem, client, 0, 200, pathLen));
            Assert.Equal(0, w.sock_accept(_mem, server, 0, 400));
            Assert.Equal(0, w.sock_name(_mem, server, 0, 600));
            Assert.Equal("s.sock", Encoding.UTF8.GetString(Mem(632, (int)U32(628))));
            Assert.Equal(0, w.sock_name(_mem, client, 1, 600));
            Assert.Equal("s.sock", Encoding.UTF8.GetString(Mem(632, (int)U32(628))));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ResolveWritesRecords()
    {
        using var w = new WasiPreview1(new WasiConfig { AllowResolve = _ => true });
        Assert.Equal(0, w.sock_resolve(_mem, 0, Str(0, "127.0.0.1"), 0, 1000, 4, 100));
        Assert.Equal(1u, U32(100));
        Assert.Equal((uint)IPv4, U32(1000));
        Assert.Equal(new byte[] { 127, 0, 0, 1 }, Mem(1008, 4).ToArray());
        Assert.Equal(Neg(WasiErrno.NoEnt), w.sock_resolve(_mem, 0, Str(0, "127.0.0.1"), 3, 1000, 4, 100));
    }
}

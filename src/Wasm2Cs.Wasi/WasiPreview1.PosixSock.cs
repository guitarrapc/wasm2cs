using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

// The POSIX extension's sockets: sockets the guest makes itself, of IPv4, IPv6 and the Unix
// domain, stream and datagram. What they may reach is the host's to say: WasiConfig.AllowConnect,
// AllowListen and AllowResolve, which refuse everything by default.
//
// An address is a record of 140 bytes in the guest's memory, little-endian:
//   0 u32 family (1 IPv4, 2 Unix, 3 IPv6; 0 for none)   4 u32 port (host order)
//   8 [16] address (4 bytes for IPv4)   24 u32 scope id (IPv6)
//   28 u32 length of the name (Unix)   32 [108] name, as the guest gave it (Unix)
// The name of a Unix-domain socket is the guest's; the call also takes its path, which is looked
// up as the other path functions look theirs up, and only a host directory has a socket file.
public partial class WasiPreview1
{
    private const int SockAddrSize = 140, SockNameMax = 108;
    private const int FamilyIPv4 = 1, FamilyUnix = 2, FamilyIPv6 = 3;
    private const int SockStream = 1, SockDgram = 2;
    private const int MsgPeek = 1, MsgWaitAll = 2, MsgDontWait = 4, MsgNoSignal = 8;

    private readonly record struct GuestAddr(int Family, IPAddress? Ip, int Port, string? Name);

    private static int ReadAddr(LinearMemory memory, ulong ptr, out GuestAddr addr)
    {
        addr = default;
        if (!TryBytes(memory, ptr, SockAddrSize, out var r)) return Neg(WasiErrno.Fault);
        int family = (int)BinaryPrimitives.ReadUInt32LittleEndian(r);
        int port = (ushort)BinaryPrimitives.ReadUInt32LittleEndian(r[4..]);
        switch (family)
        {
            case FamilyIPv4:
                addr = new(family, new IPAddress(r.Slice(8, 4)), port, null);
                return Success;
            case FamilyIPv6:
                addr = new(family, new IPAddress(r.Slice(8, 16), BinaryPrimitives.ReadUInt32LittleEndian(r[24..])), port, null);
                return Success;
            case FamilyUnix:
                uint n = BinaryPrimitives.ReadUInt32LittleEndian(r[28..]);
                if (n > SockNameMax) return Neg(WasiErrno.Inval);
                addr = new(family, null, 0, Encoding.UTF8.GetString(r.Slice(32, (int)n)));
                return Success;
            case 0:
                return Success;
            default:
                return Neg(WasiErrno.AfNoSupport);
        }
    }

    private static int WriteAddr(LinearMemory memory, ulong ptr, EndPoint? ep, string? unixName)
    {
        if (!TryBytes(memory, ptr, SockAddrSize, out var r)) return Neg(WasiErrno.Fault);
        r.Clear();
        switch (ep)
        {
            case IPEndPoint ip when ip.AddressFamily == AddressFamily.InterNetwork:
                U32(r, 0, FamilyIPv4);
                U32(r, 4, (uint)ip.Port);
                ip.Address.TryWriteBytes(r.Slice(8, 4), out _);
                break;
            case IPEndPoint ip:
                U32(r, 0, FamilyIPv6);
                U32(r, 4, (uint)ip.Port);
                ip.Address.TryWriteBytes(r.Slice(8, 16), out _);
                U32(r, 24, (uint)ip.Address.ScopeId);
                break;
            case UnixDomainSocketEndPoint:
            case null when unixName != null:
                var name = Encoding.UTF8.GetBytes(unixName ?? "");
                if (name.Length > SockNameMax) return Neg(WasiErrno.NameTooLong);
                U32(r, 0, FamilyUnix);
                U32(r, 28, (uint)name.Length);
                name.CopyTo(r[32..]);
                break;
        }
        return Success;
    }

    /// <summary>The host's endpoint of a guest address: for a Unix-domain one, the host path of the socket file.</summary>
    private int HostEndPoint(LinearMemory memory, in GuestAddr a, ulong pathPtr, int pathLen, out EndPoint? ep)
    {
        ep = null;
        switch (a.Family)
        {
            case FamilyIPv4:
            case FamilyIPv6:
                ep = new IPEndPoint(a.Ip!, a.Port);
                return Success;
            case FamilyUnix:
                if (a.Name is { Length: > 0 } n && n[0] == '\0')
                {
                    if (!OperatingSystem.IsLinux()) return Neg(WasiErrno.NoEnt);
                    ep = new UnixDomainSocketEndPoint(n); // an abstract name: no file
                    return Success;
                }
                int r = GuestPathArg(memory, pathPtr, pathLen, false, out var dir, out var p);
                if (r != Success) return r;
                if (dir.Fs is not HostFileSystem host) return Neg(WasiErrno.NotSup);
                ep = new UnixDomainSocketEndPoint(Path.Combine(host.Root, p));
                return Success;
            default:
                return Neg(WasiErrno.AfNoSupport);
        }
    }

    private static int SockErr(SocketException e) => Neg(e.SocketErrorCode switch
    {
        SocketError.AddressAlreadyInUse => WasiErrno.AddrInUse,
        SocketError.AddressNotAvailable => WasiErrno.AddrNotAvail,
        SocketError.AddressFamilyNotSupported => WasiErrno.AfNoSupport,
        SocketError.IsConnected => WasiErrno.IsConn,
        SocketError.AlreadyInProgress => WasiErrno.Already,
        SocketError.InProgress => WasiErrno.InProgress,
        SocketError.HostNotFound or SocketError.NoData => WasiErrno.NoEnt,
        SocketError.DestinationAddressRequired => WasiErrno.DestAddrReq,
        SocketError.ProtocolOption => WasiErrno.NoProtoOpt,
        SocketError.TimedOut => WasiErrno.Again, // a timeout the guest set (sock_timeout)
        var x => SocketErrno(x),
    });

    private int AddSocket(Socket s) => AddFrom(new SocketDescriptor(s) { RightsBase = SocketRights, RightsInheriting = SocketRights }, 0);

    private int Px_sock_open(LinearMemory memory, Abi abi, int family, int typ)
    {
        var af = family switch
        {
            FamilyIPv4 => AddressFamily.InterNetwork,
            FamilyIPv6 => AddressFamily.InterNetworkV6,
            FamilyUnix => AddressFamily.Unix,
            _ => AddressFamily.Unknown,
        };
        if (af == AddressFamily.Unknown) return Neg(WasiErrno.AfNoSupport);
        if (typ is not (SockStream or SockDgram)) return Neg(WasiErrno.Inval);
        var st = typ == SockStream ? SocketType.Stream : SocketType.Dgram;
        var proto = af == AddressFamily.Unix ? ProtocolType.Unspecified : typ == SockStream ? ProtocolType.Tcp : ProtocolType.Udp;
        try
        {
            int fd = AddSocket(new Socket(af, st, proto));
            return fd < 0 ? Neg(WasiErrno.Mfile) : fd;
        }
        catch (SocketException e) { return SockErr(e); }
    }

    // sock_socket: a guest that calls it asks for AF_INET / SOCK_STREAM, in its own numbers.
    private int Px_sock_socket(LinearMemory memory, Abi abi, int domain, int typ) => Px_sock_open(memory, abi, FamilyIPv4, SockStream);

    private int Px_sock_connect(LinearMemory memory, Abi abi, int fd, int ipBE, int port)
    {
        Span<byte> ip = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(ip, ipBE); // as it sat in sin_addr: the first octet is the low byte
        return Connect(fd, new IPEndPoint(new IPAddress(ip), (ushort)port), null);
    }

    private int Px_sock_connect_addr(LinearMemory memory, Abi abi, int fd, ulong addrPtr, ulong pathPtr, int pathLen)
    {
        if (Get(fd) is not SocketDescriptor) return Neg(Get(fd) == null ? WasiErrno.Badf : WasiErrno.NotSock);
        int r = ReadAddr(memory, addrPtr, out var a);
        if (r != Success) return r;
        if (a.Family == 0) return Success; // AF_UNSPEC: a datagram socket's peer is dissolved where the host allows it
        r = HostEndPoint(memory, a, pathPtr, pathLen, out var ep);
        return r != Success ? r : Connect(fd, ep!, a.Name);
    }

    private int Connect(int fd, EndPoint ep, string? unixName)
    {
        if (Get(fd) is not SocketDescriptor s) return Neg(Get(fd) == null ? WasiErrno.Badf : WasiErrno.NotSock);
        if (Config.AllowConnect?.Invoke(ep) != true) return Neg(WasiErrno.Acces);
        try
        {
            if (s.NonBlocking)
            {
                s.Socket.Blocking = false;
                try
                {
                    s.Socket.Connect(ep);
                }
                catch (SocketException e) when (e.SocketErrorCode is SocketError.WouldBlock or SocketError.InProgress)
                {
                    return Neg(WasiErrno.InProgress);
                }
                finally
                {
                    s.Socket.Blocking = true;
                }
            }
            else
            {
                s.Socket.Connect(ep);
            }
            if (unixName != null) s.UnixPeer = unixName;
            return Success;
        }
        catch (SocketException e) { return SockErr(e); }
        catch (ObjectDisposedException) { return Neg(WasiErrno.Badf); }
        catch (InvalidOperationException) { return Neg(WasiErrno.IsConn); }
    }

    private int Px_sock_bind_addr(LinearMemory memory, Abi abi, int fd, ulong addrPtr, ulong pathPtr, int pathLen)
    {
        if (Get(fd) is not SocketDescriptor s) return Neg(Get(fd) == null ? WasiErrno.Badf : WasiErrno.NotSock);
        int r = ReadAddr(memory, addrPtr, out var a);
        if (r != Success) return r;
        if (a.Family == 0) return Neg(WasiErrno.AfNoSupport);
        r = HostEndPoint(memory, a, pathPtr, pathLen, out var ep);
        if (r != Success) return r;
        if (Config.AllowListen?.Invoke(ep!) != true) return Neg(WasiErrno.Acces);
        try
        {
            s.Socket.Bind(ep!);
            if (a.Family == FamilyUnix) s.UnixLocal = a.Name;
            return Success;
        }
        catch (SocketException e) { return SockErr(e); }
        catch (ObjectDisposedException) { return Neg(WasiErrno.Badf); }
    }

    private int Px_sock_listen(LinearMemory memory, Abi abi, int fd, int backlog)
    {
        if (Get(fd) is not SocketDescriptor s) return Neg(Get(fd) == null ? WasiErrno.Badf : WasiErrno.NotSock);
        try
        {
            if (s.Socket.LocalEndPoint == null && s.Socket.AddressFamily != AddressFamily.Unix)
            {
                // The host binds a socket that was not bound, to a port of its choice.
                var any = new IPEndPoint(s.Socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
                if (Config.AllowListen?.Invoke(any) != true) return Neg(WasiErrno.Acces);
                s.Socket.Bind(any);
            }
            s.Socket.Listen(Math.Max(backlog, 0));
            return Success;
        }
        catch (SocketException e) { return SockErr(e); }
        catch (ObjectDisposedException) { return Neg(WasiErrno.Badf); }
    }

    private int Px_sock_name(LinearMemory memory, Abi abi, int fd, int peer, ulong addrPtr)
    {
        if (Get(fd) is not SocketDescriptor s) return Neg(Get(fd) == null ? WasiErrno.Badf : WasiErrno.NotSock);
        try
        {
            if (s.Socket.AddressFamily == AddressFamily.Unix)
            {
                if (peer != 0 && !s.Socket.Connected) return Neg(WasiErrno.NotConn);
                return WriteAddr(memory, addrPtr, null, (peer != 0 ? s.UnixPeer : s.UnixLocal) ?? "");
            }
            var ep = peer != 0 ? s.Socket.RemoteEndPoint : s.Socket.LocalEndPoint;
            if (ep == null && peer != 0) return Neg(WasiErrno.NotConn);
            ep ??= new IPEndPoint(s.Socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
            return WriteAddr(memory, addrPtr, ep, null);
        }
        catch (SocketException e) { return SockErr(e); }
        catch (ObjectDisposedException) { return Neg(WasiErrno.Badf); }
    }

    private int Px_sock_sendto_addr(LinearMemory memory, Abi abi, int fd, ulong bufPtr, int bufLen, int flags, ulong addrPtr, ulong pathPtr, int pathLen, ulong sentPtr)
    {
        if (Get(fd) is not SocketDescriptor s) return Neg(Get(fd) == null ? WasiErrno.Badf : WasiErrno.NotSock);
        if (bufLen < 0 || !TryBytes(memory, bufPtr, (ulong)bufLen, out var data) || !TryBytes(memory, sentPtr, 4, out _)) return Neg(WasiErrno.Fault);
        EndPoint? to = null;
        if (addrPtr != 0)
        {
            int r = ReadAddr(memory, addrPtr, out var a);
            if (r != Success) return r;
            if (a.Family != 0)
            {
                r = HostEndPoint(memory, a, pathPtr, pathLen, out to);
                if (r != Success) return r;
                if (Config.AllowConnect?.Invoke(to!) != true) return Neg(WasiErrno.Acces);
            }
        }
        try
        {
            if ((s.NonBlocking || (flags & MsgDontWait) != 0) && !s.Socket.Poll(0, SelectMode.SelectWrite)) return Neg(WasiErrno.Again);
            var copy = data.ToArray();
            int sent = to != null && s.Socket.SocketType == SocketType.Dgram ? s.Socket.SendTo(copy, to) : s.Socket.Send(copy);
            WriteU32(memory, sentPtr, (uint)sent);
            return Success;
        }
        catch (SocketException e) { return SockErr(e); }
        catch (ObjectDisposedException) { return Neg(WasiErrno.Badf); }
    }

    private int Px_sock_recvfrom_addr(LinearMemory memory, Abi abi, int fd, ulong bufPtr, int bufLen, int flags, ulong addrPtr, ulong receivedPtr)
    {
        if (Get(fd) is not SocketDescriptor s) return Neg(Get(fd) == null ? WasiErrno.Badf : WasiErrno.NotSock);
        if (bufLen < 0 || !TryBytes(memory, bufPtr, (ulong)bufLen, out _) || !TryBytes(memory, receivedPtr, 4, out _)) return Neg(WasiErrno.Fault);
        if (addrPtr != 0 && !TryBytes(memory, addrPtr, SockAddrSize, out _)) return Neg(WasiErrno.Fault);
        try
        {
            if ((s.NonBlocking || (flags & MsgDontWait) != 0) && s.Socket.Available == 0 && !s.Socket.Poll(0, SelectMode.SelectRead))
                return Neg(WasiErrno.Again);
            bool blocking = !s.NonBlocking && (flags & MsgDontWait) == 0;
            if (blocking && WaitReadable(s) is var w && w != WasiErrno.Success) return Neg(w);
            var sf = (flags & MsgPeek) != 0 ? SocketFlags.Peek : SocketFlags.None;
            var tmp = new byte[bufLen];
            int got;
            EndPoint? from = null;
            if (s.Socket.SocketType == SocketType.Dgram && s.Socket.AddressFamily != AddressFamily.Unix)
            {
                EndPoint any = new IPEndPoint(s.Socket.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
                got = s.Socket.ReceiveFrom(tmp, sf, ref any);
                from = any;
            }
            else
            {
                got = s.Socket.Receive(tmp, sf);
                while ((flags & MsgWaitAll) != 0 && sf == SocketFlags.None && s.Socket.SocketType == SocketType.Stream && got > 0 && got < tmp.Length)
                {
                    // A signal ends the wait with what has come so far.
                    if (blocking && WaitReadable(s) != WasiErrno.Success) break;
                    int more = s.Socket.Receive(tmp.AsSpan(got), SocketFlags.None);
                    if (more == 0) break;
                    got += more;
                }
            }
            TryBytes(memory, bufPtr, (ulong)got, out var o);
            tmp.AsSpan(0, got).CopyTo(o);
            WriteU32(memory, receivedPtr, (uint)got);
            // A stream socket's sender is of family 0: the host gives none.
            if (addrPtr != 0) WriteAddr(memory, addrPtr, from, null);
            return Success;
        }
        catch (SocketException e) { return SockErr(e); }
        catch (ObjectDisposedException) { return Neg(WasiErrno.Badf); }
    }

    private const int OptReuseAddr = 1, OptReusePort = 2, OptKeepAlive = 3, OptNoDelay = 4, OptRcvBuf = 5, OptSndBuf = 6,
        OptLinger = 7, OptError = 8, OptType = 9, OptAccepting = 10, OptV6Only = 11, OptBroadcast = 12;

    private static (SocketOptionLevel, SocketOptionName)? OptionOf(int option) => option switch
    {
        OptReuseAddr => (SocketOptionLevel.Socket, SocketOptionName.ReuseAddress),
        OptKeepAlive => (SocketOptionLevel.Socket, SocketOptionName.KeepAlive),
        OptNoDelay => (SocketOptionLevel.Tcp, SocketOptionName.NoDelay),
        OptRcvBuf => (SocketOptionLevel.Socket, SocketOptionName.ReceiveBuffer),
        OptSndBuf => (SocketOptionLevel.Socket, SocketOptionName.SendBuffer),
        OptAccepting => (SocketOptionLevel.Socket, SocketOptionName.AcceptConnection),
        OptV6Only => (SocketOptionLevel.IPv6, SocketOptionName.IPv6Only),
        OptBroadcast => (SocketOptionLevel.Socket, SocketOptionName.Broadcast),
        _ => null,
    };

    private int Px_sock_setopt(LinearMemory memory, Abi abi, int fd, int option, int value)
    {
        if (Get(fd) is not SocketDescriptor s) return Neg(Get(fd) == null ? WasiErrno.Badf : WasiErrno.NotSock);
        try
        {
            switch (option)
            {
                case OptLinger:
                    s.Socket.LingerState = new LingerOption(value >= 0, Math.Max(value, 0));
                    return Success;
                case OptError or OptType or OptAccepting:
                    return Neg(WasiErrno.NoProtoOpt); // read only
            }
            if (OptionOf(option) is not var (level, name)) return Neg(WasiErrno.NoProtoOpt);
            s.Socket.SetSocketOption(level, name, value);
            return Success;
        }
        catch (SocketException e) { return SockErr(e); }
        catch (ObjectDisposedException) { return Neg(WasiErrno.Badf); }
    }

    private int Px_sock_getopt(LinearMemory memory, Abi abi, int fd, int option, ulong valuePtr)
    {
        if (Get(fd) is not SocketDescriptor s) return Neg(Get(fd) == null ? WasiErrno.Badf : WasiErrno.NotSock);
        if (!TryBytes(memory, valuePtr, 4, out _)) return Neg(WasiErrno.Fault);
        try
        {
            int v;
            switch (option)
            {
                case OptLinger:
                    var l = s.Socket.LingerState;
                    v = l is { Enabled: true } ? l.LingerTime : -1;
                    break;
                case OptType:
                    v = s.Socket.SocketType == SocketType.Dgram ? SockDgram : SockStream;
                    break;
                case OptError:
                    var err = (SocketError)(int)s.Socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error)!;
                    v = err == SocketError.Success ? 0 : -SockErr(new SocketException((int)err));
                    break;
                default:
                    if (OptionOf(option) is not var (level, name)) return Neg(WasiErrno.NoProtoOpt);
                    v = (int)s.Socket.GetSocketOption(level, name)!;
                    break;
            }
            WriteU32(memory, valuePtr, (uint)v);
            return Success;
        }
        catch (SocketException e) { return SockErr(e); }
        catch (ObjectDisposedException) { return Neg(WasiErrno.Badf); }
    }

    private int Px_sock_timeout(LinearMemory memory, Abi abi, int fd, int which, int set, long nanos, ulong oldPtr)
    {
        if (Get(fd) is not SocketDescriptor s) return Neg(Get(fd) == null ? WasiErrno.Badf : WasiErrno.NotSock);
        if (which is not (1 or 2) || (set != 0 && nanos < 0)) return Neg(WasiErrno.Inval);
        if (!TryBytes(memory, oldPtr, 8, out _)) return Neg(WasiErrno.Fault);
        try
        {
            int ms = which == 1 ? s.Socket.ReceiveTimeout : s.Socket.SendTimeout;
            WriteU64(memory, oldPtr, ms <= 0 ? 0 : (ulong)ms * 1_000_000);
            if (set != 0)
            {
                long v = nanos == 0 ? 0 : Math.Min((nanos + 999_999) / 1_000_000, int.MaxValue);
                if (which == 1) s.Socket.ReceiveTimeout = (int)v;
                else s.Socket.SendTimeout = (int)v;
            }
            return Success;
        }
        catch (SocketException e) { return SockErr(e); }
        catch (ObjectDisposedException) { return Neg(WasiErrno.Badf); }
    }

    [DllImport("libc", EntryPoint = "socketpair", SetLastError = true)]
    private static extern unsafe int SocketPair(int domain, int type, int protocol, int* sv);

    private unsafe int Px_sock_socketpair(LinearMemory memory, Abi abi, int family, int typ, ulong fdsOutPtr)
    {
        if (family is FamilyIPv4 or FamilyIPv6) return Neg(WasiErrno.NotSup);
        if (family != FamilyUnix) return Neg(WasiErrno.AfNoSupport);
        if (typ is not (SockStream or SockDgram)) return Neg(WasiErrno.Inval);
        if (!TryBytes(memory, fdsOutPtr, 8, out _)) return Neg(WasiErrno.Fault);
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return Neg(WasiErrno.NotSup);
        // AF_UNIX is 1, SOCK_STREAM 1 and SOCK_DGRAM 2 on Linux and macOS.
        int* sv = stackalloc int[2];
        int type = typ == SockStream ? 1 : 2;
        if (OperatingSystem.IsLinux()) type |= 0x80000; // SOCK_CLOEXEC
        if (SocketPair(1, type, 0, sv) < 0) return Neg(WasiErrno.Nfile);
        var a = new Socket(new SafeSocketHandle(sv[0], ownsHandle: true));
        var b = new Socket(new SafeSocketHandle(sv[1], ownsHandle: true));
        WriteU32(memory, fdsOutPtr, (uint)AddSocket(a));
        WriteU32(memory, fdsOutPtr + 4, (uint)AddSocket(b));
        return Success;
    }

    /// <summary>The addresses of a host name, after the policy: IPv4 ones first.</summary>
    private int Lookup(string node, int family, out List<IPAddress> addrs)
    {
        addrs = [];
        if (node.Length == 0)
        {
            if (family != FamilyIPv6) addrs.Add(IPAddress.Any);
            if (family != FamilyIPv4) addrs.Add(IPAddress.IPv6Any);
            return Success;
        }
        IPAddress[] found;
        if (IPAddress.TryParse(node, out var lit))
        {
            found = [lit];
        }
        else
        {
            if (Config.AllowResolve?.Invoke(node) != true) return Neg(WasiErrno.Acces);
            try
            {
                found = Dns.GetHostAddresses(node);
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.TryAgain) { return Neg(WasiErrno.Again); }
            catch (SocketException) { return Neg(WasiErrno.NoEnt); }
            catch (ArgumentException) { return Neg(WasiErrno.NoEnt); }
        }
        if (family != FamilyIPv6) addrs.AddRange(found.Where(a => a.AddressFamily == AddressFamily.InterNetwork));
        if (family != FamilyIPv4) addrs.AddRange(found.Where(a => a.AddressFamily == AddressFamily.InterNetworkV6));
        return addrs.Count == 0 ? Neg(WasiErrno.NoEnt) : Success;
    }

    private int Px_sock_getaddrinfo(LinearMemory memory, Abi abi, ulong nodePtr, int nodeLen, ulong outPtr)
    {
        if (nodeLen < 0 || !TryReadString(memory, nodePtr, (ulong)nodeLen, out var node) || !TryBytes(memory, outPtr, 4, out var o)) return Neg(WasiErrno.Fault);
        if (IPAddress.TryParse(node, out var lit) && lit.AddressFamily == AddressFamily.InterNetworkV6) return Neg(WasiErrno.AfNoSupport);
        int r = Lookup(node, FamilyIPv4, out var addrs);
        if (r != Success) return r;
        addrs[0].TryWriteBytes(o, out _);
        return Success;
    }

    private int Px_sock_resolve(LinearMemory memory, Abi abi, ulong nodePtr, int nodeLen, int family, ulong outPtr, int limit, ulong countPtr)
    {
        if (nodeLen < 0 || !TryReadString(memory, nodePtr, (ulong)nodeLen, out var node) || !TryBytes(memory, countPtr, 4, out _)) return Neg(WasiErrno.Fault);
        if (family is not (0 or FamilyIPv4 or FamilyIPv6) || limit < 0) return Neg(WasiErrno.Inval);
        if (!TryBytes(memory, outPtr, (ulong)limit * SockAddrSize, out _)) return Neg(WasiErrno.Fault);
        int r = Lookup(node, family, out var addrs);
        if (r != Success) return r;
        int n = Math.Min(limit, addrs.Count);
        for (int i = 0; i < n; i++) WriteAddr(memory, outPtr + (ulong)(i * SockAddrSize), new IPEndPoint(addrs[i], 0), null);
        WriteU32(memory, countPtr, (uint)n);
        return Success;
    }
}

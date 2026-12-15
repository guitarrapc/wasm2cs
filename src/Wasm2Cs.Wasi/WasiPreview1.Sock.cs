using System.Buffers.Binary;
using System.Net.Sockets;
using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

public partial class WasiPreview1
{
    // preview1 has no call that makes a socket: the guest uses the sockets the host preopens
    // (WasiConfig.Sockets), and the connections it accepts on them. A socket is also read and
    // written with fd_read and fd_write, and polled with poll_oneoff.

    private const ushort FdflagNonblock = 4;

    private sealed class SocketDescriptor(Socket socket) : Descriptor
    {
        public readonly Socket Socket = socket;
        public override WasiFileType Type => Socket.SocketType == SocketType.Dgram ? WasiFileType.SocketDgram : WasiFileType.SocketStream;
        public bool NonBlocking => (Flags & FdflagNonblock) != 0;
        /// <summary>The names of a Unix-domain socket and its peer as the guest gave them.</summary>
        public string? UnixLocal, UnixPeer;
    }

    internal static WasiErrno SocketErrno(SocketError e) => e switch
    {
        SocketError.WouldBlock or SocketError.TryAgain or SocketError.IOPending => WasiErrno.Again,
        SocketError.ConnectionReset => WasiErrno.ConnReset,
        SocketError.ConnectionAborted => WasiErrno.ConnAborted,
        SocketError.ConnectionRefused => WasiErrno.ConnRefused,
        SocketError.NotConnected => WasiErrno.NotConn,
        SocketError.Shutdown => WasiErrno.Pipe,
        SocketError.Interrupted or SocketError.OperationAborted => WasiErrno.Intr,
        SocketError.MessageSize => WasiErrno.MsgSize,
        SocketError.NetworkDown => WasiErrno.NetDown,
        SocketError.NetworkUnreachable => WasiErrno.NetUnreach,
        SocketError.HostUnreachable => WasiErrno.HostUnreach,
        SocketError.TimedOut => WasiErrno.TimedOut,
        SocketError.InvalidArgument => WasiErrno.Inval,
        SocketError.AccessDenied => WasiErrno.Acces,
        SocketError.NoBufferSpaceAvailable => WasiErrno.NoBufs,
        SocketError.NotSocket => WasiErrno.NotSock,
        SocketError.OperationNotSupported => WasiErrno.NotSup,
        _ => WasiErrno.Io,
    };

    private int NotSocket(int fd) => Get(fd) == null ? Badf : E(WasiErrno.NotSock);

    /// <summary>
    /// Waits, for a blocking receive or accept, until the socket has something to read: in slices,
    /// so that a signal the guest handles ends the wait (EINTR), as it ends a blocking call of a
    /// process; and no longer than the socket's receive timeout (EAGAIN).
    /// </summary>
    private WasiErrno WaitReadable(SocketDescriptor s)
    {
        long start = Environment.TickCount64;
        int timeout = s.Socket.ReceiveTimeout;
        while (!s.Socket.Poll(20_000, SelectMode.SelectRead))
        {
            if (Interrupted()) return WasiErrno.Intr;
            ThrowIfEnded();
            if (timeout > 0 && Environment.TickCount64 - start >= timeout) return WasiErrno.Again;
        }
        return WasiErrno.Success;
    }

    private int Do_sock_accept(LinearMemory memory, Abi abi, int fd, int flags, ulong resultFd)
    {
        if (Get(fd) is not SocketDescriptor s) return NotSocket(fd);
        if ((flags & ~FdflagNonblock) != 0) return Inval;
        if (!TryBytes(memory, resultFd, 4, out _)) return Fault;
        try
        {
            if (s.NonBlocking && !s.Socket.Poll(0, SelectMode.SelectRead)) return E(WasiErrno.Again);
            if (!s.NonBlocking && WaitReadable(s) is var w && w != WasiErrno.Success) return E(w);
            var conn = s.Socket.Accept();
            int nfd = Add(new SocketDescriptor(conn) { Flags = (ushort)flags, RightsBase = SocketRights, RightsInheriting = 0 });
            WriteU32(memory, resultFd, (uint)nfd);
            return Success;
        }
        catch (SocketException e) { return E(SocketErrno(e.SocketErrorCode)); }
        catch (ObjectDisposedException) { return Badf; }
        catch (InvalidOperationException) { return Inval; } // not listening
    }

    private const ushort RiRecvPeek = 1, RiRecvWaitall = 2, RoRecvDataTruncated = 1;

    private int Do_sock_recv(LinearMemory memory, Abi abi, int fd, ulong riData, ulong riDataLen, int riFlags, ulong roDataLen, ulong roFlags)
    {
        if (Get(fd) is not SocketDescriptor s) return NotSocket(fd);
        if ((riFlags & ~(RiRecvPeek | RiRecvWaitall)) != 0) return Inval;
        if (!TryIovecs(memory, abi, riData, riDataLen, out var bufs) || !HasWord(memory, abi, roDataLen) || !TryBytes(memory, roFlags, 2, out var rof)) return Fault;
        int r = SocketRead(s, memory, bufs, (riFlags & RiRecvPeek) != 0, (riFlags & RiRecvWaitall) != 0, out var total, out bool truncated);
        if (r != Success) return r;
        WriteWord(memory, abi, roDataLen, (ulong)total);
        BinaryPrimitives.WriteUInt16LittleEndian(rof, truncated ? RoRecvDataTruncated : (ushort)0);
        return Success;
    }

    private int Do_sock_send(LinearMemory memory, Abi abi, int fd, ulong siData, ulong siDataLen, int siFlags, ulong soDataLen)
    {
        if (Get(fd) is not SocketDescriptor s) return NotSocket(fd);
        if (siFlags != 0) return Inval;
        if (!TryIovecs(memory, abi, siData, siDataLen, out var bufs) || !HasWord(memory, abi, soDataLen)) return Fault;
        int r = SocketWrite(s, memory, bufs, out var total);
        if (r != Success) return r;
        WriteWord(memory, abi, soDataLen, (ulong)total);
        return Success;
    }

    private int Do_sock_shutdown(LinearMemory memory, Abi abi, int fd, int how)
    {
        if (Get(fd) is not SocketDescriptor s) return NotSocket(fd);
        var h = how switch
        {
            1 => SocketShutdown.Receive,
            2 => SocketShutdown.Send,
            3 => SocketShutdown.Both,
            _ => (SocketShutdown)(-1),
        };
        if ((int)h < 0) return Inval;
        try
        {
            s.Socket.Shutdown(h);
            return Success;
        }
        catch (SocketException e) { return E(SocketErrno(e.SocketErrorCode)); }
        catch (ObjectDisposedException) { return Badf; }
    }

    /// <summary>Receives into the guest's buffers: what one receive gives, or with <paramref name="waitAll"/> until they are full or the stream ends.</summary>
    private int SocketRead(SocketDescriptor s, LinearMemory memory, List<(ulong Addr, ulong Len)> bufs, bool peek, bool waitAll, out ulong total, out bool truncated)
    {
        total = 0;
        truncated = false;
        long size = bufs.Sum(b => (long)b.Len);
        if (size == 0) return Success;
        try
        {
            if (s.NonBlocking && s.Socket.Available == 0 && !s.Socket.Poll(0, SelectMode.SelectRead)) return E(WasiErrno.Again);
            if (!s.NonBlocking && WaitReadable(s) is var w && w != WasiErrno.Success) return E(w);
            var tmp = new byte[(int)Math.Min(size, 1 << 20)];
            var flags = peek ? SocketFlags.Peek : SocketFlags.None;
            int got;
            if (s.Socket.SocketType == SocketType.Dgram)
            {
                // A datagram larger than the buffers is cut.
                var big = new byte[Math.Max(tmp.Length, 65536)];
                got = s.Socket.Receive(big, flags);
                truncated = got > tmp.Length;
                got = Math.Min(got, tmp.Length);
                big.AsSpan(0, got).CopyTo(tmp);
            }
            else
            {
                got = s.Socket.Receive(tmp, flags);
                while (waitAll && !peek && got > 0 && got < tmp.Length)
                {
                    // A signal ends the wait with what has come so far.
                    if (WaitReadable(s) != WasiErrno.Success) break;
                    int more = s.Socket.Receive(tmp.AsSpan(got), SocketFlags.None);
                    if (more == 0) break;
                    got += more;
                }
            }
            Scatter(memory, bufs, tmp.AsSpan(0, got));
            total = (ulong)got;
            return Success;
        }
        catch (SocketException e) { return E(SocketErrno(e.SocketErrorCode)); }
        catch (ObjectDisposedException) { return Badf; }
    }

    private int SocketWrite(SocketDescriptor s, LinearMemory memory, List<(ulong Addr, ulong Len)> bufs, out ulong total)
    {
        total = 0;
        try
        {
            if (s.NonBlocking && !s.Socket.Poll(0, SelectMode.SelectWrite)) return E(WasiErrno.Again);
            var data = Gather(memory, bufs);
            int sent = 0;
            do
            {
                sent += s.Socket.Send(data.AsSpan(sent), SocketFlags.None);
            }
            while (sent < data.Length && !s.NonBlocking && s.Socket.SocketType == SocketType.Stream);
            total = (ulong)sent;
            return Success;
        }
        catch (SocketException e) { return E(SocketErrno(e.SocketErrorCode)); }
        catch (ObjectDisposedException) { return Badf; }
    }

    private static void Scatter(LinearMemory memory, List<(ulong Addr, ulong Len)> bufs, ReadOnlySpan<byte> data)
    {
        foreach (var (addr, len) in bufs)
        {
            if (data.IsEmpty) break;
            TryBytes(memory, addr, len, out var b);
            int n = Math.Min(b.Length, data.Length);
            data[..n].CopyTo(b);
            data = data[n..];
        }
    }

    private static byte[] Gather(LinearMemory memory, List<(ulong Addr, ulong Len)> bufs)
    {
        var data = new byte[bufs.Sum(b => (long)b.Len)];
        int off = 0;
        foreach (var (addr, len) in bufs)
        {
            TryBytes(memory, addr, len, out var b);
            b.CopyTo(data.AsSpan(off));
            off += b.Length;
        }
        return data;
    }

    /// <summary>The rights of a socket: read, write, fdstat_set_flags, filestat_get, poll, shutdown and accept.</summary>
    private const ulong SocketRights = RightFdRead | RightFdWrite | (1UL << 3) | (1UL << 21) | (1UL << 27) | (1UL << 28) | (1UL << 29);
}

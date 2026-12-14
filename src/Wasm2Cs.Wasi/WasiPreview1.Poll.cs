using System.Buffers.Binary;
using System.Net.Sockets;
using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

public partial class WasiPreview1
{
    private const byte EventClock = 0, EventFdRead = 1, EventFdWrite = 2;
    private const ushort EventFdReadwriteHangup = 1;

    private sealed class Subscription
    {
        public ulong UserData;
        public byte Tag;
        public ushort Errno;
        public ulong Wait;          // clock: ns from the start of the call
        public Descriptor? Fd;      // fd_read, fd_write
    }

    /// <summary>
    /// Waits for the first of the subscriptions: a clock's timeout, or a descriptor that can be
    /// read or written without waiting. Regular files and directories are always ready; stdin is
    /// ready once it has data or is at its end; a socket by what the host's socket says.
    /// </summary>
    private int Do_poll_oneoff(LinearMemory memory, Abi abi, ulong input, ulong output, ulong nsubscriptions, ulong nevents)
    {
        if (nsubscriptions == 0 || nsubscriptions > int.MaxValue / 48) return Inval;
        ulong n = nsubscriptions;
        if (!TryBytes(memory, input, n * 48, out var subsMem)) return Fault;
        if (!TryBytes(memory, output, n * 32, out _)) return Fault;
        if (!HasWord(memory, abi, nevents)) return Fault;

        var subs = new List<Subscription>((int)n);
        for (int i = 0; i < (int)n; i++)
        {
            var s = subsMem.Slice(48 * i, 48);
            var sub = new Subscription { UserData = BinaryPrimitives.ReadUInt64LittleEndian(s), Tag = s[8] };
            switch (sub.Tag)
            {
                case EventClock:
                    {
                        int id = (int)BinaryPrimitives.ReadUInt32LittleEndian(s[16..]);
                        ulong timeout = BinaryPrimitives.ReadUInt64LittleEndian(s[24..]);
                        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(s[40..]);
                        if (ClockNow(id) is not { } now) sub.Errno = (ushort)WasiErrno.Inval;
                        else sub.Wait = (flags & 1) != 0 ? (timeout > now ? timeout - now : 0) : timeout;
                        break;
                    }
                case EventFdRead or EventFdWrite:
                    sub.Fd = Get((int)BinaryPrimitives.ReadUInt32LittleEndian(s[16..]));
                    if (sub.Fd == null) sub.Errno = (ushort)WasiErrno.Badf;
                    break;
                default:
                    return Inval;
            }
            subs.Add(sub);
        }

        var clocks = subs.Where(s => s.Tag == EventClock && s.Errno == 0).ToList();
        var fds = subs.Where(s => s.Tag != EventClock && s.Errno == 0).ToList();
        ulong? min = clocks.Count > 0 ? clocks.Min(c => c.Wait) : null;
        long start = Config.TimeProvider.GetTimestamp();
        var events = new List<(ulong UserData, ushort Errno, byte Type, ulong NBytes, ushort Flags)>();
        foreach (var s in subs.Where(s => s.Errno != 0)) events.Add((s.UserData, s.Errno, s.Tag, 0, 0));

        while (true)
        {
            // A signal the guest handles ends the wait, for the guest to run the handler.
            if (events.Count == 0 && Interrupted()) return E(WasiErrno.Intr);
            foreach (var s in fds)
                if (Ready(s, out var nbytes, out var flags)) events.Add((s.UserData, 0, s.Tag, nbytes, flags));
            ulong elapsed = (ulong)Config.TimeProvider.GetElapsedTime(start).Ticks * 100;
            if (events.Count > 0 || min is { } m0 && m0 <= elapsed)
            {
                foreach (var c in clocks)
                    if (c.Wait <= elapsed) events.Add((c.UserData, 0, EventClock, 0, 0));
                break;
            }
            if (fds.Count == 0)
            {
                // Only clocks: wait by the clock's own timers, and again for what is left if they
                // end early (their resolution is coarser than the clock's), so that a sleep never
                // ends before the clock reads its end.
                if (HandlesSignals) WaitInterruptible([], TimeSpan.FromTicks((long)Math.Min((min!.Value - elapsed) / 100 + 1, (ulong)TimeSpan.FromDays(1).Ticks)));
                else Sleep(min!.Value - elapsed);
                continue;
            }
            WaitForDescriptors(fds, min is { } m ? m - elapsed : null);
        }

        TryBytes(memory, output, (ulong)events.Count * 32, out var o);
        o.Clear();
        for (int i = 0; i < events.Count; i++)
        {
            var e = o.Slice(32 * i, 32);
            U64(e, 0, events[i].UserData);
            BinaryPrimitives.WriteUInt16LittleEndian(e[8..], events[i].Errno);
            e[10] = events[i].Type;
            U64(e, 16, events[i].NBytes);
            BinaryPrimitives.WriteUInt16LittleEndian(e[24..], events[i].Flags);
        }
        WriteWord(memory, abi, nevents, (ulong)events.Count);
        return Success;
    }

    private static bool Ready(Subscription s, out ulong nbytes, out ushort flags)
    {
        nbytes = 0;
        flags = 0;
        bool read = s.Tag == EventFdRead;
        switch (s.Fd)
        {
            case FileDescriptor f:
                if (read && f.File.GetSize(out var size) == WasiErrno.Success) nbytes = size > f.Position ? size - f.Position : 0;
                return true;
            case StreamDescriptor sd when read && sd.Input != null:
                return sd.StartPump().Ready(out nbytes);
            case SocketDescriptor sock:
                try
                {
                    if (!sock.Socket.Poll(0, read ? SelectMode.SelectRead : SelectMode.SelectWrite)) return false;
                    if (read)
                    {
                        nbytes = (ulong)sock.Socket.Available;
                        if (nbytes == 0 && sock.Socket.SocketType == SocketType.Stream && sock.Socket.Connected) flags = EventFdReadwriteHangup;
                    }
                    return true;
                }
                catch (Exception e) when (e is SocketException or ObjectDisposedException)
                {
                    flags = EventFdReadwriteHangup;
                    return true;
                }
            default:
                return true;
        }
    }

    /// <summary>Waits until one of the descriptors may be ready, or <paramref name="ns"/> pass (null: no limit). It may return early.</summary>
    private static void WaitForDescriptors(List<Subscription> fds, ulong? ns)
    {
        // Wait in slices, so that a descriptor of another kind (stdin beside sockets) is seen soon.
        const long sliceUs = 50_000;
        long us = ns is { } v ? (long)Math.Min(v / 1000 + 1, (ulong)sliceUs) : sliceUs;
        var reads = fds.Where(s => s.Tag == EventFdRead && s.Fd is SocketDescriptor).Select(s => ((SocketDescriptor)s.Fd!).Socket).Distinct().ToList();
        var writes = fds.Where(s => s.Tag == EventFdWrite && s.Fd is SocketDescriptor).Select(s => ((SocketDescriptor)s.Fd!).Socket).Distinct().ToList();
        var pumps = fds.Where(s => s.Fd is StreamDescriptor { Pump: not null }).Select(s => ((StreamDescriptor)s.Fd!).Pump!).Distinct().ToList();
        if (reads.Count + writes.Count > 0)
        {
            if (pumps.Count > 0) us = Math.Min(us, 10_000);
            try
            {
                Socket.Select(reads.Count > 0 ? reads : null, writes.Count > 0 ? writes : null, null, (int)us);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
            }
        }
        else if (pumps.Count > 0)
        {
            WaitHandle.WaitAny([.. pumps.Select(p => p.Changed.WaitHandle)], TimeSpan.FromTicks(us * 10));
        }
        else
        {
            Thread.Sleep(TimeSpan.FromTicks(us * 10));
        }
    }
}

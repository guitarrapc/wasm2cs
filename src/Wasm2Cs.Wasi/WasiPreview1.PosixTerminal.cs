using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

/// <summary>A file of the host that has a descriptor of the host's, which a request of a terminal (<c>fd_ioctl</c>) is made of.</summary>
internal interface IWasiHostHandle
{
    SafeFileHandle Handle { get; }
}

// Terminals (fd_ioctl). The guest makes the requests of a terminal as a program of Linux makes
// them on most of its architectures (asm-generic): the numbers of
// include/uapi/asm-generic/ioctls.h, and an int, struct winsize, or the kernel's struct termios
// or termios2 with the layouts of include/uapi/asm-generic/termbits.h. Linux on x64 and arm64
// numbers and lays them out the same, so a request is made of the host's descriptor as it is,
// with the guest's record. Elsewhere no descriptor is a terminal to the guest (ENOTTY).
public partial class WasiPreview1
{
    private const uint TCGETS = 0x5401, TCSETS = 0x5402, TCSETSW = 0x5403, TCSETSF = 0x5404;
    private const uint TCSBRK = 0x5409, TCXONC = 0x540a, TCFLSH = 0x540b;
    private const uint TIOCEXCL = 0x540c, TIOCNXCL = 0x540d, TIOCSCTTY = 0x540e;
    private const uint TIOCGPGRP = 0x540f, TIOCSPGRP = 0x5410, TIOCOUTQ = 0x5411;
    private const uint TIOCGWINSZ = 0x5413, TIOCSWINSZ = 0x5414, TIOCNOTTY = 0x5422;
    private const uint TCGETS2 = 0x802c542a, TCSETS2 = 0x402c542b, TCSETSW2 = 0x402c542c, TCSETSF2 = 0x402c542d;
    private const uint TIOCGSID = 0x5429, TIOCGPTN = 0x80045430, TIOCSPTLCK = 0x40045431;

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern unsafe int HostIoctl(int fd, nuint request, void* arg);

    /// <summary>Whether the host numbers and lays out the requests of a terminal as the guest does.</summary>
    private static readonly bool s_genericTerminal = OperatingSystem.IsLinux()
        && RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64 or Architecture.RiscV64 or Architecture.LoongArch64;

    /// <summary>What a request of a terminal takes: nothing, an int as the argument, or the address of a record of so many bytes.</summary>
    private static bool TerminalRequest(uint request, out bool byValue, out int size)
    {
        byValue = false;
        size = 0;
        switch (request)
        {
            case TIOCEXCL or TIOCNXCL or TIOCNOTTY:
                return true;
            case TCSBRK or TCXONC or TCFLSH or TIOCSCTTY:
                byValue = true;
                return true;
            case TIOCSPGRP or TIOCSPTLCK or TIOCGPGRP or TIOCOUTQ or TIOCGSID or TIOCGPTN:
                size = 4;
                return true;
            case TCGETS or TCSETS or TCSETSW or TCSETSF:
                size = 36;
                return true;
            case TCGETS2 or TCSETS2 or TCSETSW2 or TCSETSF2:
                size = 44;
                return true;
            case TIOCGWINSZ or TIOCSWINSZ:
                size = 8;
                return true;
        }
        return false;
    }

    /// <summary>
    /// The host's descriptor of <paramref name="d"/>: a standard stream of
    /// <see cref="WasiConfig.FromHost"/>, a <see cref="FileStream"/>, or a file of a host
    /// directory. Null for one that has none.
    /// </summary>
    private static SafeHandle? HostHandle(Descriptor d) => d switch
    {
        StreamDescriptor { HostFd: >= 0 } s => new SafeFileHandle(s.HostFd, ownsHandle: false),
        StreamDescriptor { Output: FileStream f } => f.SafeFileHandle,
        StreamDescriptor { Input: FileStream f } => f.SafeFileHandle,
        FileDescriptor { File: IWasiHostHandle h } => h.Handle,
        _ => null,
    };

    /// <summary>The rights of seeking (<c>fd_seek</c>, <c>fd_tell</c>), which a terminal lacks.</summary>
    private const ulong NoSeekRights = (1UL << 2) | (1UL << 5);

    /// <summary>A standard stream, which is a terminal to the guest (no seeking) when the host's descriptor of it is one.</summary>
    private static StreamDescriptor StandardStream(StreamDescriptor d)
    {
        if (HostHandle(d) is { } h && IsHostTerminal(h)) d.RightsBase &= ~NoSeekRights;
        return d;
    }

    /// <summary>isatty(3) of the host's descriptor: a terminal answers the request for its settings.</summary>
    private static unsafe bool IsHostTerminal(SafeHandle handle)
    {
        if (!s_genericTerminal || handle.IsInvalid || handle.IsClosed) return false;
        bool added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            byte* probe = stackalloc byte[44];
            return HostIoctl((int)handle.DangerousGetHandle(), TCGETS, probe) == 0;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            if (added) handle.DangerousRelease();
        }
    }

    private unsafe int Px_fd_ioctl(LinearMemory memory, Abi abi, int fd, int request, ulong arg)
    {
        var d = Get(fd);
        if (d == null) return Neg(WasiErrno.Badf);
        uint req = (uint)request;
        if (!TerminalRequest(req, out var byValue, out var size) || !s_genericTerminal || HostHandle(d) is not { } handle)
            return Neg(WasiErrno.NoTty);
        // Job control is the business of the guest's own sessions, which the host's terminal
        // knows nothing of: the guest has no foreground group or session of the host's.
        if (req is TIOCGPGRP or TIOCSPGRP or TIOCGSID or TIOCSCTTY) return Neg(WasiErrno.NoTty);
        if (req is TIOCNOTTY) return Neg(WasiErrno.NoSys);
        Span<byte> record = default;
        if (size > 0 && !TryBytes(memory, arg, (ulong)size, out record)) return Neg(WasiErrno.Fault);
        bool added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            int hostFd = (int)handle.DangerousGetHandle();
            if (!IsHostTerminal(handle)) return Neg(WasiErrno.NoTty);
            int r;
            fixed (byte* p = record)
                r = HostIoctl(hostFd, req, byValue ? (void*)(nint)(int)arg : size > 0 ? p : null);
            if (r < 0) return Neg(LinuxAtFileSystem.Errno(Marshal.GetLastPInvokeError()));
            return r;
        }
        catch (ObjectDisposedException)
        {
            return Neg(WasiErrno.Badf);
        }
        finally
        {
            if (added) handle.DangerousRelease();
        }
    }
}

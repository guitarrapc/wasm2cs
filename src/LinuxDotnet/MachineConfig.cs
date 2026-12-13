namespace LinuxDotnet;

/// <summary>A block device of the guest (<c>/dev/wda</c> onwards).</summary>
public sealed class Disk
{
    public Disk(Stream stream, bool readOnly = false)
    {
        if (!stream.CanSeek || !stream.CanRead) throw new ArgumentException("a disk needs a readable, seekable stream", nameof(stream));
        if (stream.Length <= 0 || stream.Length % 512 != 0) throw new ArgumentException("a disk's size must be a positive multiple of 512 bytes", nameof(stream));
        Stream = stream;
        ReadOnly = readOnly || !stream.CanWrite;
    }

    public Stream Stream { get; }
    public bool ReadOnly { get; }
    public long Size => Stream.Length;
}

/// <summary>Describes one machine: its memory, command line, initramfs, disks and console.</summary>
public sealed class MachineConfig
{
    /// <summary>Guest RAM in bytes (rounded up to 64 KiB). The kernel image lives in it too.</summary>
    public ulong MemoryBytes { get; set; } = 256UL << 20;

    /// <summary>The kernel command line; null for the one the kernel was built with.</summary>
    public string? Cmdline { get; set; }

    /// <summary>The initramfs (a cpio archive); null for the kernel's base initramfs (busybox).</summary>
    public byte[]? Initrd { get; set; }

    public IList<Disk> Disks { get; } = [];

    /// <summary>Receives everything the guest writes to its console (hvc0).</summary>
    public Stream? Console { get; set; }
}

public enum ExitKind
{
    /// <summary>Power off, halt or restart.</summary>
    Halt,

    /// <summary>A kernel panic; <see cref="MachineExit.Message"/> holds its text.</summary>
    Panic,

    /// <summary>Stopped by the host.</summary>
    Stopped,
}

/// <summary>How a machine's run ended.</summary>
public sealed record MachineExit(ExitKind Kind, int Code = 0, string? Message = null);

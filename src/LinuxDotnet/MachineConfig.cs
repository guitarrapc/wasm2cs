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

    /// <summary>
    /// How long <see cref="Machine.ExecAsync(GuestCommand, CancellationToken)"/> lets a program
    /// run before it kills it; null for no limit.
    /// </summary>
    public TimeSpan? ExecTimeout { get; set; }

    /// <summary>
    /// The most output (stdout and stderr together) <see cref="Machine.ExecAsync(GuestCommand, CancellationToken)"/>
    /// keeps; a program that writes more is killed and the call fails with
    /// <see cref="ExecOutputLimitException"/>. 0 for no limit.
    /// </summary>
    public long MaxExecOutputBytes { get; set; }
}

/// <summary>A program run by ExecAsync wrote more than <see cref="MachineConfig.MaxExecOutputBytes"/>.</summary>
public sealed class ExecOutputLimitException(long limit)
    : IOException($"the program's output exceeds MaxExecOutputBytes ({limit} bytes)");

/// <summary>A guest program the host ran on the caller's behalf (a copy, a file read) failed.</summary>
public sealed class GuestCommandException(string operation, int exitCode, string stderr)
    : IOException($"{operation} failed (exit code {exitCode}){(stderr.Length > 0 ? ": " + stderr : "")}")
{
    public int ExitCode { get; } = exitCode;
    public string Stderr { get; } = stderr;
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

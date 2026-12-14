namespace Wasm2Cs.Wasi;

/// <summary>The error numbers of WASI preview1 (<c>errno</c>).</summary>
public enum WasiErrno : ushort
{
    Success = 0, TooBig = 1, Acces = 2, AddrInUse = 3, AddrNotAvail = 4, AfNoSupport = 5, Again = 6, Already = 7,
    Badf = 8, BadMsg = 9, Busy = 10, Canceled = 11, Child = 12, ConnAborted = 13, ConnRefused = 14, ConnReset = 15,
    Deadlk = 16, DestAddrReq = 17, Dom = 18, Dquot = 19, Exist = 20, Fault = 21, Fbig = 22, HostUnreach = 23,
    Idrm = 24, Ilseq = 25, InProgress = 26, Intr = 27, Inval = 28, Io = 29, IsConn = 30, IsDir = 31,
    Loop = 32, Mfile = 33, Mlink = 34, MsgSize = 35, Multihop = 36, NameTooLong = 37, NetDown = 38, NetReset = 39,
    NetUnreach = 40, Nfile = 41, NoBufs = 42, NoDev = 43, NoEnt = 44, NoExec = 45, NoLck = 46, NoLink = 47,
    NoMem = 48, NoMsg = 49, NoProtoOpt = 50, NoSpc = 51, NoSys = 52, NotConn = 53, NotDir = 54, NotEmpty = 55,
    NotRecoverable = 56, NotSock = 57, NotSup = 58, NoTty = 59, Nxio = 60, Overflow = 61, OwnerDead = 62, Perm = 63,
    Pipe = 64, Proto = 65, ProtoNoSupport = 66, ProtoType = 67, Range = 68, Rofs = 69, Spipe = 70, Srch = 71,
    Stale = 72, TimedOut = 73, TxtBsy = 74, Xdev = 75, NotCapable = 76,
}

/// <summary>The type of a file (<c>filetype</c>).</summary>
public enum WasiFileType : byte
{
    Unknown = 0,
    BlockDevice = 1,
    CharacterDevice = 2,
    Directory = 3,
    RegularFile = 4,
    SocketDgram = 5,
    SocketStream = 6,
    SymbolicLink = 7,
}

/// <summary>The attributes of a file (<c>filestat</c>). Times are nanoseconds since the Unix epoch.</summary>
public readonly record struct WasiFileStat(
    ulong Device, ulong Inode, WasiFileType Type, ulong LinkCount, ulong Size,
    ulong AccessTime, ulong ModifyTime, ulong ChangeTime);

/// <summary>An entry of a directory, without <c>.</c> and <c>..</c>.</summary>
public readonly record struct WasiDirEntry(string Name, WasiFileType Type, ulong Inode);

/// <summary>How <see cref="IWasiFileSystem.OpenFile"/> opens a regular file.</summary>
[Flags]
public enum WasiOpenFlags
{
    None = 0,
    Read = 1,
    Write = 2,
    /// <summary>Create the file if it does not exist.</summary>
    Create = 4,
    /// <summary>With <see cref="Create"/>: fail with <see cref="WasiErrno.Exist"/> if it exists.</summary>
    Exclusive = 8,
    /// <summary>Truncate the file to size 0.</summary>
    Truncate = 16,
}

/// <summary>Thrown by <c>proc_exit</c> to unwind the guest; <see cref="WasiPreview1.Run"/> turns it into the exit code.</summary>
public sealed class WasiExitException(int exitCode) : Exception($"the guest exited with code {exitCode}")
{
    public int ExitCode { get; } = exitCode;
}

/// <summary>
/// Thrown when the guest is ended by a signal (<c>proc_raise</c> of a signal whose default action
/// ends a process); <see cref="WasiPreview1.Run"/> turns it into the exit code 128 + the signal.
/// </summary>
/// <param name="signal">The signal's number in Linux numbering (SIGABRT is 6, SIGTERM 15).</param>
public sealed class WasiSignalException(int signal) : Exception($"the guest was terminated by signal {signal}")
{
    /// <summary>The signal, in Linux numbering.</summary>
    public int Signal { get; } = signal;
}

/// <summary>A directory the guest finds preopened, under the name <see cref="GuestPath"/>.</summary>
/// <param name="GuestPath">The name the guest's C library knows the directory by, such as <c>/</c> or <c>/data</c>.</param>
/// <param name="FileSystem">The files under it.</param>
public sealed record WasiPreopen(string GuestPath, IWasiFileSystem FileSystem)
{
    /// <summary>A directory of the host as <paramref name="guestPath"/>. The guest can change what is in it.</summary>
    public static WasiPreopen HostDirectory(string guestPath, string hostPath) => new(guestPath, new HostFileSystem(hostPath));
}

/// <summary>A command of the host the guest asks to start, as <see cref="WasiConfig.AllowCommand"/> is asked about it.</summary>
/// <param name="Path">The program, as the guest named it: a path of the host, or a name looked up in the host's <c>PATH</c>.</param>
/// <param name="Args">The arguments, the program name first.</param>
/// <param name="Environment">The environment, as <c>NAME=value</c> strings.</param>
/// <param name="WorkingDirectory">The host directory it starts in: the host path of the guest's working directory, where that is a host directory; null for the host process's own.</param>
public sealed record WasiCommand(string Path, IReadOnlyList<string> Args, IReadOnlyList<string> Environment, string? WorkingDirectory);

/// <summary>The ids of the process the guest runs as.</summary>
public sealed record WasiIdentity(int Pid = 1, int ParentPid = 0, uint Uid = 0, uint Gid = 0)
{
    /// <summary>The supplementary groups (<c>getgroups</c>).</summary>
    public IReadOnlyList<uint> Groups { get; init; } = [];
}

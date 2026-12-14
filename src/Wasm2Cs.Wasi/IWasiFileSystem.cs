namespace Wasm2Cs.Wasi;

/// <summary>
/// The files under a preopened directory.
/// </summary>
/// <remarks>
/// <para>
/// A path names a file relative to the root of the file system: components separated by
/// <c>/</c>, without <c>.</c> or <c>..</c> and without a leading <c>/</c>; the empty string is the
/// root. <see cref="WasiPreview1"/> resolves <c>.</c>, <c>..</c> and symbolic links before it calls
/// a file system (it reads links with <see cref="Stat"/> and <see cref="ReadLink"/>), so no
/// component of a path but the last is a symbolic link, and a path never leaves the root.
/// </para>
/// <para>
/// A method reports a failure as the <see cref="WasiErrno"/> the guest sees. A file system may be
/// used by several threads at once.
/// </para>
/// </remarks>
public interface IWasiFileSystem
{
    /// <summary>The attributes of the file at <paramref name="path"/>; of a symbolic link itself, not its target.</summary>
    WasiErrno Stat(string path, out WasiFileStat stat);

    /// <summary>The target of the symbolic link at <paramref name="path"/>.</summary>
    WasiErrno ReadLink(string path, out string target);

    /// <summary>Opens or creates the regular file at <paramref name="path"/>, which is not a symbolic link.</summary>
    WasiErrno OpenFile(string path, WasiOpenFlags flags, out IWasiFile? file);

    /// <summary>The entries of the directory at <paramref name="path"/>, without <c>.</c> and <c>..</c>.</summary>
    WasiErrno ReadDirectory(string path, out IReadOnlyList<WasiDirEntry> entries);

    WasiErrno CreateDirectory(string path);

    /// <summary>Removes the empty directory at <paramref name="path"/>.</summary>
    WasiErrno RemoveDirectory(string path);

    /// <summary>Removes the file or symbolic link at <paramref name="path"/>; not a directory.</summary>
    WasiErrno Unlink(string path);

    /// <summary>Renames a file or directory, replacing what is at <paramref name="to"/> as POSIX <c>rename</c> does.</summary>
    WasiErrno Rename(string from, string to);

    /// <summary>Creates a symbolic link at <paramref name="path"/> that points to <paramref name="target"/>, as given.</summary>
    WasiErrno Symlink(string target, string path);

    /// <summary>Creates a hard link at <paramref name="path"/> to the file at <paramref name="existing"/>.</summary>
    WasiErrno Link(string existing, string path);

    /// <summary>Sets the access and modification times (ns since the Unix epoch) of the file at <paramref name="path"/>; null leaves one as it is.</summary>
    WasiErrno SetTimes(string path, ulong? accessTime, ulong? modifyTime);
}

/// <summary>An open regular file. Reads and writes take the offset; the descriptor keeps the position.</summary>
public interface IWasiFile : IDisposable
{
    WasiErrno Read(Span<byte> buffer, ulong offset, out int read);

    WasiErrno Write(ReadOnlySpan<byte> data, ulong offset, out int written);

    WasiErrno GetSize(out ulong size);

    WasiErrno SetSize(ulong size);

    WasiErrno Stat(out WasiFileStat stat);

    WasiErrno SetTimes(ulong? accessTime, ulong? modifyTime);

    WasiErrno Sync();
}

/// <summary>
/// The POSIX attributes of a file that WASI's <c>filestat</c> lacks, as the POSIX extension's
/// <c>path_filestat_ext</c> and <c>fd_filestat_ext</c> report them.
/// </summary>
/// <param name="Mode">The file type bits (<c>S_IFREG</c>, <c>S_IFDIR</c>, ...) and the twelve permission bits.</param>
/// <param name="Uid">The owner.</param>
/// <param name="Gid">The group.</param>
/// <param name="BlockSize">The preferred block size for I/O.</param>
/// <param name="RDev">The device a special file stands for; 0 for any other.</param>
/// <param name="Blocks">The number of 512-byte blocks the file takes.</param>
public readonly record struct WasiPosixStat(uint Mode, uint Uid, uint Gid, uint BlockSize, ulong RDev, ulong Blocks)
{
    public const uint TypeMask = 0xF000, TypeFifo = 0x1000, TypeChar = 0x2000, TypeDir = 0x4000, TypeBlock = 0x6000,
        TypeRegular = 0x8000, TypeLink = 0xA000, TypeSocket = 0xC000;

    /// <summary>The type bits of a WASI file type.</summary>
    public static uint TypeBits(WasiFileType type) => type switch
    {
        WasiFileType.BlockDevice => TypeBlock,
        WasiFileType.CharacterDevice => TypeChar,
        WasiFileType.Directory => TypeDir,
        WasiFileType.SymbolicLink => TypeLink,
        WasiFileType.SocketDgram or WasiFileType.SocketStream => TypeSocket,
        _ => TypeRegular,
    };

    /// <summary>
    /// What a file system that keeps no POSIX attributes reports: owned by user and group 0, with
    /// the permissions <c>0755</c> for a directory, <c>0777</c> for a symbolic link and <c>0644</c>
    /// for any other file.
    /// </summary>
    public static WasiPosixStat Default(in WasiFileStat stat) => new(
        TypeBits(stat.Type) | stat.Type switch { WasiFileType.Directory => 0x1EDu, WasiFileType.SymbolicLink => 0x1FFu, _ => 0x1A4u },
        0, 0, 4096, 0, (stat.Size + 511) / 512);
}

/// <summary>
/// A file system that keeps POSIX attributes (permissions and owners), for the POSIX extension
/// (<c>chmod</c>, <c>chown</c>, <c>mkdir</c> and <c>open</c> with a mode, <c>stat</c>'s mode).
/// A file system that does not implement it gets <see cref="WasiPosixStat.Default"/>'s attributes,
/// and <c>chmod</c> and <c>chown</c> fail with <see cref="WasiErrno.NoSys"/>.
/// </summary>
/// <remarks>Paths are as for <see cref="IWasiFileSystem"/>; a call never follows a symbolic link at the end of one.</remarks>
public interface IWasiPosixFileSystem : IWasiFileSystem
{
    WasiErrno PosixStat(string path, out WasiPosixStat stat);

    /// <summary>Sets the twelve permission bits of <paramref name="mode"/>.</summary>
    WasiErrno SetMode(string path, uint mode);

    /// <summary>Changes the owner and the group; -1 leaves one as it is.</summary>
    WasiErrno SetOwner(string path, int uid, int gid);

    /// <summary>Creates a directory with the permission bits of <paramref name="mode"/> (the guest's umask already taken out).</summary>
    WasiErrno CreateDirectory(string path, uint mode);

    /// <summary>As <see cref="IWasiFileSystem.OpenFile"/>; a file it creates gets the permission bits of <paramref name="mode"/>.</summary>
    WasiErrno OpenFile(string path, WasiOpenFlags flags, uint mode, out IWasiFile? file);

    /// <summary>
    /// Creates a FIFO (<c>mkfifo</c>) with the permission bits of <paramref name="mode"/>. Opening it
    /// with <see cref="IWasiFileSystem.OpenFile"/> waits for the other end, as on POSIX. Not supported
    /// by default.
    /// </summary>
    WasiErrno MakeFifo(string path, uint mode) => WasiErrno.NotSup;
}

/// <summary>An open file of an <see cref="IWasiPosixFileSystem"/>.</summary>
public interface IWasiPosixFile : IWasiFile
{
    WasiErrno PosixStat(out WasiPosixStat stat);

    WasiErrno SetMode(uint mode);

    WasiErrno SetOwner(int uid, int gid);
}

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

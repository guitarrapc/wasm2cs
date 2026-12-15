namespace Wasm2Cs.Wasi;

/// <summary>
/// A directory of the host as a guest's file system. The guest sees and changes the files under
/// <see cref="Root"/> and nothing else: <see cref="WasiPreview1"/> resolves <c>..</c> and symbolic
/// links itself and refuses a path that leads out of the root (<see cref="WasiErrno.NotCapable"/>).
/// </summary>
/// <remarks>
/// <para>
/// On Linux (x64 and arm64) the root is held open and every call works from descriptors relative
/// to it (<c>openat</c> and the other <c>*at</c> calls, never following a link): a process of the
/// host that replaces a directory under the root with a symbolic link while the guest runs cannot
/// lead a call out of it (<see cref="DescriptorRelative"/>). There hard links work, and the
/// inode numbers are the host's.
/// </para>
/// <para>
/// Elsewhere calls use full paths of the host, checked before each call, so such a replacement
/// can make one call land outside the root: give a guest a directory that only it changes. Hard
/// links there use <c>File.CreateHardLink</c> (.NET 11), a path call as the others are.
/// </para>
/// </remarks>
public sealed class HostFileSystem : IWasiPosixFileSystem, IDisposable
{
    private readonly IWasiFileSystem _impl;

    /// <summary>The full path of the host directory.</summary>
    public string Root { get; }

    /// <summary>Whether calls work from descriptors relative to the root (see remarks).</summary>
    public bool DescriptorRelative => _impl is LinuxAtFileSystem;

    public HostFileSystem(string root)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        Root = Path.GetFullPath(root);
        if (!Directory.Exists(Root)) throw new DirectoryNotFoundException(Root);
        _impl = LinuxAtFileSystem.TryOpen(Root) ?? (IWasiFileSystem)new PathHostFileSystem(Root);
    }

    /// <summary>
    /// Told of an error of the host that has no errno of its own (the guest's call fails with EIO):
    /// the operation and the exception. A <see cref="WasiPreview1"/> whose preopen this is sets it
    /// to its <see cref="WasiConfig.Errors"/> when it is not set.
    /// </summary>
    public Action<string, Exception>? Errors
    {
        get => _impl is LinuxAtFileSystem at ? at.Errors : ((PathHostFileSystem)_impl).Errors;
        set
        {
            if (_impl is LinuxAtFileSystem at) at.Errors = value;
            else ((PathHostFileSystem)_impl).Errors = value;
        }
    }

    /// <summary>Closes the descriptor of the root, where one is held.</summary>
    public void Dispose() => (_impl as IDisposable)?.Dispose();

    public WasiErrno Stat(string path, out WasiFileStat stat) => _impl.Stat(path, out stat);
    public WasiErrno ReadLink(string path, out string target) => _impl.ReadLink(path, out target);
    public WasiErrno OpenFile(string path, WasiOpenFlags flags, out IWasiFile? file) => _impl.OpenFile(path, flags, out file);
    public WasiErrno ReadDirectory(string path, out IReadOnlyList<WasiDirEntry> entries) => _impl.ReadDirectory(path, out entries);
    public WasiErrno CreateDirectory(string path) => _impl.CreateDirectory(path);
    public WasiErrno RemoveDirectory(string path) => _impl.RemoveDirectory(path);
    public WasiErrno Unlink(string path) => _impl.Unlink(path);
    public WasiErrno Rename(string from, string to) => _impl.Rename(from, to);
    public WasiErrno Symlink(string target, string path) => _impl.Symlink(target, path);
    public WasiErrno Link(string existing, string path) => _impl.Link(existing, path);
    public WasiErrno SetTimes(string path, ulong? accessTime, ulong? modifyTime) => _impl.SetTimes(path, accessTime, modifyTime);

    // The POSIX attributes are the host's where calls are descriptor-relative; elsewhere the files
    // report WasiPosixStat.Default's, and chmod and chown are not supported.

    public WasiErrno PosixStat(string path, out WasiPosixStat stat)
    {
        if (_impl is IWasiPosixFileSystem p) return p.PosixStat(path, out stat);
        var e = _impl.Stat(path, out var st);
        stat = e == WasiErrno.Success ? WasiPosixStat.Default(st) : default;
        return e;
    }

    public WasiErrno SetMode(string path, uint mode) => _impl is IWasiPosixFileSystem p ? p.SetMode(path, mode) : WasiErrno.NoSys;
    public WasiErrno SetOwner(string path, int uid, int gid) => _impl is IWasiPosixFileSystem p ? p.SetOwner(path, uid, gid) : WasiErrno.NoSys;
    public WasiErrno CreateDirectory(string path, uint mode) => _impl is IWasiPosixFileSystem p ? p.CreateDirectory(path, mode) : _impl.CreateDirectory(path);

    public WasiErrno MakeFifo(string path, uint mode) => _impl is IWasiPosixFileSystem p ? p.MakeFifo(path, mode) : WasiErrno.NotSup;

    public WasiErrno OpenFile(string path, WasiOpenFlags flags, uint mode, out IWasiFile? file) =>
        _impl is IWasiPosixFileSystem p ? p.OpenFile(path, flags, mode, out file) : _impl.OpenFile(path, flags, out file);
}

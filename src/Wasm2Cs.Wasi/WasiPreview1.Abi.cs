using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

public partial class WasiPreview1
{
    // The functions as a guest imports them: with 32-bit pointers and sizes (memory32), and with
    // every argument widened to i64 (the *64 forms, for memory64 guests, where pointers and
    // __wasi_size_t are 64-bit and so are the words of the structures that hold them).

    public virtual int args_get(LinearMemory memory, int argv, int argvBuf) => Do_args_get(memory, Abi.Wasm32, (uint)argv, (uint)argvBuf);

    public virtual int args_get64(LinearMemory memory, long argv, long argvBuf) => Do_args_get(memory, Abi.Wasm64, (ulong)argv, (ulong)argvBuf);

    public virtual int args_sizes_get(LinearMemory memory, int argc, int argvBufSize) => Do_args_sizes_get(memory, Abi.Wasm32, (uint)argc, (uint)argvBufSize);

    public virtual int args_sizes_get64(LinearMemory memory, long argc, long argvBufSize) => Do_args_sizes_get(memory, Abi.Wasm64, (ulong)argc, (ulong)argvBufSize);

    public virtual int environ_get(LinearMemory memory, int environ, int environBuf) => Do_environ_get(memory, Abi.Wasm32, (uint)environ, (uint)environBuf);

    public virtual int environ_get64(LinearMemory memory, long environ, long environBuf) => Do_environ_get(memory, Abi.Wasm64, (ulong)environ, (ulong)environBuf);

    public virtual int environ_sizes_get(LinearMemory memory, int count, int bufSize) => Do_environ_sizes_get(memory, Abi.Wasm32, (uint)count, (uint)bufSize);

    public virtual int environ_sizes_get64(LinearMemory memory, long count, long bufSize) => Do_environ_sizes_get(memory, Abi.Wasm64, (ulong)count, (ulong)bufSize);

    public virtual int clock_res_get(LinearMemory memory, int id, int resolution) => Do_clock_res_get(memory, Abi.Wasm32, id, (uint)resolution);

    public virtual int clock_res_get64(LinearMemory memory, long id, long resolution) => Do_clock_res_get(memory, Abi.Wasm64, (int)id, (ulong)resolution);

    public virtual int clock_time_get(LinearMemory memory, int id, long precision, int time) => Do_clock_time_get(memory, Abi.Wasm32, id, precision, (uint)time);

    public virtual int clock_time_get64(LinearMemory memory, long id, long precision, long time) => Do_clock_time_get(memory, Abi.Wasm64, (int)id, precision, (ulong)time);

    public virtual int fd_advise(LinearMemory memory, int fd, long offset, long len, int advice) => Do_fd_advise(memory, Abi.Wasm32, fd, offset, len, advice);

    public virtual int fd_advise64(LinearMemory memory, long fd, long offset, long len, long advice) => Do_fd_advise(memory, Abi.Wasm64, (int)fd, offset, len, (int)advice);

    public virtual int fd_allocate(LinearMemory memory, int fd, long offset, long len) => Do_fd_allocate(memory, Abi.Wasm32, fd, offset, len);

    public virtual int fd_allocate64(LinearMemory memory, long fd, long offset, long len) => Do_fd_allocate(memory, Abi.Wasm64, (int)fd, offset, len);

    public virtual int fd_close(LinearMemory memory, int fd) => Do_fd_close(memory, Abi.Wasm32, fd);

    public virtual int fd_close64(LinearMemory memory, long fd) => Do_fd_close(memory, Abi.Wasm64, (int)fd);

    public virtual int fd_datasync(LinearMemory memory, int fd) => Do_fd_datasync(memory, Abi.Wasm32, fd);

    public virtual int fd_datasync64(LinearMemory memory, long fd) => Do_fd_datasync(memory, Abi.Wasm64, (int)fd);

    public virtual int fd_fdstat_get(LinearMemory memory, int fd, int stat) => Do_fd_fdstat_get(memory, Abi.Wasm32, fd, (uint)stat);

    public virtual int fd_fdstat_get64(LinearMemory memory, long fd, long stat) => Do_fd_fdstat_get(memory, Abi.Wasm64, (int)fd, (ulong)stat);

    public virtual int fd_fdstat_set_flags(LinearMemory memory, int fd, int flags) => Do_fd_fdstat_set_flags(memory, Abi.Wasm32, fd, flags);

    public virtual int fd_fdstat_set_flags64(LinearMemory memory, long fd, long flags) => Do_fd_fdstat_set_flags(memory, Abi.Wasm64, (int)fd, (int)flags);

    public virtual int fd_fdstat_set_rights(LinearMemory memory, int fd, long rightsBase, long rightsInheriting) => Do_fd_fdstat_set_rights(memory, Abi.Wasm32, fd, rightsBase, rightsInheriting);

    public virtual int fd_fdstat_set_rights64(LinearMemory memory, long fd, long rightsBase, long rightsInheriting) => Do_fd_fdstat_set_rights(memory, Abi.Wasm64, (int)fd, rightsBase, rightsInheriting);

    public virtual int fd_filestat_get(LinearMemory memory, int fd, int buf) => Do_fd_filestat_get(memory, Abi.Wasm32, fd, (uint)buf);

    public virtual int fd_filestat_get64(LinearMemory memory, long fd, long buf) => Do_fd_filestat_get(memory, Abi.Wasm64, (int)fd, (ulong)buf);

    public virtual int fd_filestat_set_size(LinearMemory memory, int fd, long size) => Do_fd_filestat_set_size(memory, Abi.Wasm32, fd, size);

    public virtual int fd_filestat_set_size64(LinearMemory memory, long fd, long size) => Do_fd_filestat_set_size(memory, Abi.Wasm64, (int)fd, size);

    public virtual int fd_filestat_set_times(LinearMemory memory, int fd, long atim, long mtim, int fstflags) => Do_fd_filestat_set_times(memory, Abi.Wasm32, fd, atim, mtim, fstflags);

    public virtual int fd_filestat_set_times64(LinearMemory memory, long fd, long atim, long mtim, long fstflags) => Do_fd_filestat_set_times(memory, Abi.Wasm64, (int)fd, atim, mtim, (int)fstflags);

    public virtual int fd_pread(LinearMemory memory, int fd, int iovs, int iovsLen, long offset, int nread) => Do_fd_pread(memory, Abi.Wasm32, fd, (uint)iovs, (uint)iovsLen, offset, (uint)nread);

    public virtual int fd_pread64(LinearMemory memory, long fd, long iovs, long iovsLen, long offset, long nread) => Do_fd_pread(memory, Abi.Wasm64, (int)fd, (ulong)iovs, (ulong)iovsLen, offset, (ulong)nread);

    public virtual int fd_prestat_get(LinearMemory memory, int fd, int buf) => Do_fd_prestat_get(memory, Abi.Wasm32, fd, (uint)buf);

    public virtual int fd_prestat_get64(LinearMemory memory, long fd, long buf) => Do_fd_prestat_get(memory, Abi.Wasm64, (int)fd, (ulong)buf);

    public virtual int fd_prestat_dir_name(LinearMemory memory, int fd, int path, int pathLen) => Do_fd_prestat_dir_name(memory, Abi.Wasm32, fd, (uint)path, (uint)pathLen);

    public virtual int fd_prestat_dir_name64(LinearMemory memory, long fd, long path, long pathLen) => Do_fd_prestat_dir_name(memory, Abi.Wasm64, (int)fd, (ulong)path, (ulong)pathLen);

    public virtual int fd_pwrite(LinearMemory memory, int fd, int iovs, int iovsLen, long offset, int nwritten) => Do_fd_pwrite(memory, Abi.Wasm32, fd, (uint)iovs, (uint)iovsLen, offset, (uint)nwritten);

    public virtual int fd_pwrite64(LinearMemory memory, long fd, long iovs, long iovsLen, long offset, long nwritten) => Do_fd_pwrite(memory, Abi.Wasm64, (int)fd, (ulong)iovs, (ulong)iovsLen, offset, (ulong)nwritten);

    public virtual int fd_read(LinearMemory memory, int fd, int iovs, int iovsLen, int nread) => Do_fd_read(memory, Abi.Wasm32, fd, (uint)iovs, (uint)iovsLen, (uint)nread);

    public virtual int fd_read64(LinearMemory memory, long fd, long iovs, long iovsLen, long nread) => Do_fd_read(memory, Abi.Wasm64, (int)fd, (ulong)iovs, (ulong)iovsLen, (ulong)nread);

    public virtual int fd_readdir(LinearMemory memory, int fd, int buf, int bufLen, long cookie, int bufUsed) => Do_fd_readdir(memory, Abi.Wasm32, fd, (uint)buf, (uint)bufLen, cookie, (uint)bufUsed);

    public virtual int fd_readdir64(LinearMemory memory, long fd, long buf, long bufLen, long cookie, long bufUsed) => Do_fd_readdir(memory, Abi.Wasm64, (int)fd, (ulong)buf, (ulong)bufLen, cookie, (ulong)bufUsed);

    public virtual int fd_renumber(LinearMemory memory, int fd, int to) => Do_fd_renumber(memory, Abi.Wasm32, fd, to);

    public virtual int fd_renumber64(LinearMemory memory, long fd, long to) => Do_fd_renumber(memory, Abi.Wasm64, (int)fd, (int)to);

    public virtual int fd_seek(LinearMemory memory, int fd, long offset, int whence, int newOffset) => Do_fd_seek(memory, Abi.Wasm32, fd, offset, whence, (uint)newOffset);

    public virtual int fd_seek64(LinearMemory memory, long fd, long offset, long whence, long newOffset) => Do_fd_seek(memory, Abi.Wasm64, (int)fd, offset, (int)whence, (ulong)newOffset);

    public virtual int fd_sync(LinearMemory memory, int fd) => Do_fd_sync(memory, Abi.Wasm32, fd);

    public virtual int fd_sync64(LinearMemory memory, long fd) => Do_fd_sync(memory, Abi.Wasm64, (int)fd);

    public virtual int fd_tell(LinearMemory memory, int fd, int offset) => Do_fd_tell(memory, Abi.Wasm32, fd, (uint)offset);

    public virtual int fd_tell64(LinearMemory memory, long fd, long offset) => Do_fd_tell(memory, Abi.Wasm64, (int)fd, (ulong)offset);

    public virtual int fd_write(LinearMemory memory, int fd, int iovs, int iovsLen, int nwritten) => Do_fd_write(memory, Abi.Wasm32, fd, (uint)iovs, (uint)iovsLen, (uint)nwritten);

    public virtual int fd_write64(LinearMemory memory, long fd, long iovs, long iovsLen, long nwritten) => Do_fd_write(memory, Abi.Wasm64, (int)fd, (ulong)iovs, (ulong)iovsLen, (ulong)nwritten);

    public virtual int path_create_directory(LinearMemory memory, int fd, int path, int pathLen) => Do_path_create_directory(memory, Abi.Wasm32, fd, (uint)path, (uint)pathLen);

    public virtual int path_create_directory64(LinearMemory memory, long fd, long path, long pathLen) => Do_path_create_directory(memory, Abi.Wasm64, (int)fd, (ulong)path, (ulong)pathLen);

    public virtual int path_filestat_get(LinearMemory memory, int fd, int flags, int path, int pathLen, int buf) => Do_path_filestat_get(memory, Abi.Wasm32, fd, flags, (uint)path, (uint)pathLen, (uint)buf);

    public virtual int path_filestat_get64(LinearMemory memory, long fd, long flags, long path, long pathLen, long buf) => Do_path_filestat_get(memory, Abi.Wasm64, (int)fd, (int)flags, (ulong)path, (ulong)pathLen, (ulong)buf);

    public virtual int path_filestat_set_times(LinearMemory memory, int fd, int flags, int path, int pathLen, long atim, long mtim, int fstflags) => Do_path_filestat_set_times(memory, Abi.Wasm32, fd, flags, (uint)path, (uint)pathLen, atim, mtim, fstflags);

    public virtual int path_filestat_set_times64(LinearMemory memory, long fd, long flags, long path, long pathLen, long atim, long mtim, long fstflags) => Do_path_filestat_set_times(memory, Abi.Wasm64, (int)fd, (int)flags, (ulong)path, (ulong)pathLen, atim, mtim, (int)fstflags);

    public virtual int path_link(LinearMemory memory, int oldFd, int oldFlags, int oldPath, int oldPathLen, int newFd, int newPath, int newPathLen) => Do_path_link(memory, Abi.Wasm32, oldFd, oldFlags, (uint)oldPath, (uint)oldPathLen, newFd, (uint)newPath, (uint)newPathLen);

    public virtual int path_link64(LinearMemory memory, long oldFd, long oldFlags, long oldPath, long oldPathLen, long newFd, long newPath, long newPathLen) => Do_path_link(memory, Abi.Wasm64, (int)oldFd, (int)oldFlags, (ulong)oldPath, (ulong)oldPathLen, (int)newFd, (ulong)newPath, (ulong)newPathLen);

    public virtual int path_open(LinearMemory memory, int fd, int dirflags, int path, int pathLen, int oflags, long rightsBase, long rightsInheriting, int fdflags, int opened) => Do_path_open(memory, Abi.Wasm32, fd, dirflags, (uint)path, (uint)pathLen, oflags, rightsBase, rightsInheriting, fdflags, (uint)opened);

    public virtual int path_open64(LinearMemory memory, long fd, long dirflags, long path, long pathLen, long oflags, long rightsBase, long rightsInheriting, long fdflags, long opened) => Do_path_open(memory, Abi.Wasm64, (int)fd, (int)dirflags, (ulong)path, (ulong)pathLen, (int)oflags, rightsBase, rightsInheriting, (int)fdflags, (ulong)opened);

    public virtual int path_readlink(LinearMemory memory, int fd, int path, int pathLen, int buf, int bufLen, int bufUsed) => Do_path_readlink(memory, Abi.Wasm32, fd, (uint)path, (uint)pathLen, (uint)buf, (uint)bufLen, (uint)bufUsed);

    public virtual int path_readlink64(LinearMemory memory, long fd, long path, long pathLen, long buf, long bufLen, long bufUsed) => Do_path_readlink(memory, Abi.Wasm64, (int)fd, (ulong)path, (ulong)pathLen, (ulong)buf, (ulong)bufLen, (ulong)bufUsed);

    public virtual int path_remove_directory(LinearMemory memory, int fd, int path, int pathLen) => Do_path_remove_directory(memory, Abi.Wasm32, fd, (uint)path, (uint)pathLen);

    public virtual int path_remove_directory64(LinearMemory memory, long fd, long path, long pathLen) => Do_path_remove_directory(memory, Abi.Wasm64, (int)fd, (ulong)path, (ulong)pathLen);

    public virtual int path_rename(LinearMemory memory, int fd, int oldPath, int oldPathLen, int newFd, int newPath, int newPathLen) => Do_path_rename(memory, Abi.Wasm32, fd, (uint)oldPath, (uint)oldPathLen, newFd, (uint)newPath, (uint)newPathLen);

    public virtual int path_rename64(LinearMemory memory, long fd, long oldPath, long oldPathLen, long newFd, long newPath, long newPathLen) => Do_path_rename(memory, Abi.Wasm64, (int)fd, (ulong)oldPath, (ulong)oldPathLen, (int)newFd, (ulong)newPath, (ulong)newPathLen);

    public virtual int path_symlink(LinearMemory memory, int oldPath, int oldPathLen, int fd, int newPath, int newPathLen) => Do_path_symlink(memory, Abi.Wasm32, (uint)oldPath, (uint)oldPathLen, fd, (uint)newPath, (uint)newPathLen);

    public virtual int path_symlink64(LinearMemory memory, long oldPath, long oldPathLen, long fd, long newPath, long newPathLen) => Do_path_symlink(memory, Abi.Wasm64, (ulong)oldPath, (ulong)oldPathLen, (int)fd, (ulong)newPath, (ulong)newPathLen);

    public virtual int path_unlink_file(LinearMemory memory, int fd, int path, int pathLen) => Do_path_unlink_file(memory, Abi.Wasm32, fd, (uint)path, (uint)pathLen);

    public virtual int path_unlink_file64(LinearMemory memory, long fd, long path, long pathLen) => Do_path_unlink_file(memory, Abi.Wasm64, (int)fd, (ulong)path, (ulong)pathLen);

    public virtual int poll_oneoff(LinearMemory memory, int input, int output, int nsubscriptions, int nevents) => Do_poll_oneoff(memory, Abi.Wasm32, (uint)input, (uint)output, (uint)nsubscriptions, (uint)nevents);

    public virtual int poll_oneoff64(LinearMemory memory, long input, long output, long nsubscriptions, long nevents) => Do_poll_oneoff(memory, Abi.Wasm64, (ulong)input, (ulong)output, (ulong)nsubscriptions, (ulong)nevents);

    public virtual void proc_exit(LinearMemory memory, int code) => Do_proc_exit(memory, Abi.Wasm32, code);

    public virtual void proc_exit64(LinearMemory memory, long code) => Do_proc_exit(memory, Abi.Wasm64, (int)code);

    public virtual int proc_raise(LinearMemory memory, int signal) => Do_proc_raise(memory, Abi.Wasm32, signal);

    public virtual int proc_raise64(LinearMemory memory, long signal) => Do_proc_raise(memory, Abi.Wasm64, (int)signal);

    public virtual int sched_yield(LinearMemory memory) => Do_sched_yield(memory, Abi.Wasm32);

    public virtual int sched_yield64(LinearMemory memory) => Do_sched_yield(memory, Abi.Wasm64);

    public virtual int random_get(LinearMemory memory, int buf, int bufLen) => Do_random_get(memory, Abi.Wasm32, (uint)buf, (uint)bufLen);

    public virtual int random_get64(LinearMemory memory, long buf, long bufLen) => Do_random_get(memory, Abi.Wasm64, (ulong)buf, (ulong)bufLen);

    public virtual int sock_accept(LinearMemory memory, int fd, int flags, int resultFd) => Do_sock_accept(memory, Abi.Wasm32, fd, flags, (uint)resultFd);

    public virtual int sock_accept64(LinearMemory memory, long fd, long flags, long resultFd) => Do_sock_accept(memory, Abi.Wasm64, (int)fd, (int)flags, (ulong)resultFd);

    public virtual int sock_recv(LinearMemory memory, int fd, int riData, int riDataLen, int riFlags, int roDataLen, int roFlags) => Do_sock_recv(memory, Abi.Wasm32, fd, (uint)riData, (uint)riDataLen, riFlags, (uint)roDataLen, (uint)roFlags);

    public virtual int sock_recv64(LinearMemory memory, long fd, long riData, long riDataLen, long riFlags, long roDataLen, long roFlags) => Do_sock_recv(memory, Abi.Wasm64, (int)fd, (ulong)riData, (ulong)riDataLen, (int)riFlags, (ulong)roDataLen, (ulong)roFlags);

    public virtual int sock_send(LinearMemory memory, int fd, int siData, int siDataLen, int siFlags, int soDataLen) => Do_sock_send(memory, Abi.Wasm32, fd, (uint)siData, (uint)siDataLen, siFlags, (uint)soDataLen);

    public virtual int sock_send64(LinearMemory memory, long fd, long siData, long siDataLen, long siFlags, long soDataLen) => Do_sock_send(memory, Abi.Wasm64, (int)fd, (ulong)siData, (ulong)siDataLen, (int)siFlags, (ulong)soDataLen);

    public virtual int sock_shutdown(LinearMemory memory, int fd, int how) => Do_sock_shutdown(memory, Abi.Wasm32, fd, how);

    public virtual int sock_shutdown64(LinearMemory memory, long fd, long how) => Do_sock_shutdown(memory, Abi.Wasm64, (int)fd, (int)how);
}

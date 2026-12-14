using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

public partial class WasiPreview1
{
    // The functions of wasm2go's POSIX extension (module wasip1_posix_extension) as a guest imports
    // them: with 32-bit pointers (memory32), and with 64-bit pointers (the *64 forms, for memory64
    // guests). Unlike preview1's *64 forms, only the pointers are widened: lengths, descriptors and
    // flags stay i32. Generated from the extension's signatures; the bodies are the Px_ methods.

    public virtual int clock_zone(LinearMemory memory, int tzPtr, int tzLen, int hasTZ, long t, int local, int outPtr) => Px_clock_zone(memory, Abi.Wasm32, (uint)tzPtr, tzLen, hasTZ, t, local, (uint)outPtr);

    public virtual int clock_zone64(LinearMemory memory, long tzPtr, int tzLen, int hasTZ, long t, int local, long outPtr) => Px_clock_zone(memory, Abi.Wasm64, (ulong)tzPtr, tzLen, hasTZ, t, local, (ulong)outPtr);

    public virtual int fd_chmod(LinearMemory memory, int fd, int mode) => Px_fd_chmod(memory, Abi.Wasm32, fd, mode);

    public virtual int fd_chmod64(LinearMemory memory, int fd, int mode) => Px_fd_chmod(memory, Abi.Wasm64, fd, mode);

    public virtual int fd_chown(LinearMemory memory, int fd, int uid, int gid) => Px_fd_chown(memory, Abi.Wasm32, fd, uid, gid);

    public virtual int fd_chown64(LinearMemory memory, int fd, int uid, int gid) => Px_fd_chown(memory, Abi.Wasm64, fd, uid, gid);

    public virtual int fd_cloexec(LinearMemory memory, int fd, int set, int value, int oldPtr) => Px_fd_cloexec(memory, Abi.Wasm32, fd, set, value, (uint)oldPtr);

    public virtual int fd_cloexec64(LinearMemory memory, int fd, int set, int value, long oldPtr) => Px_fd_cloexec(memory, Abi.Wasm64, fd, set, value, (ulong)oldPtr);

    public virtual int fd_closefrom(LinearMemory memory, int lowFd) => Px_fd_closefrom(memory, Abi.Wasm32, lowFd);

    public virtual int fd_closefrom64(LinearMemory memory, int lowFd) => Px_fd_closefrom(memory, Abi.Wasm64, lowFd);

    public virtual int fd_dup(LinearMemory memory, int fd, int outPtr) => Px_fd_dup(memory, Abi.Wasm32, fd, (uint)outPtr);

    public virtual int fd_dup64(LinearMemory memory, int fd, long outPtr) => Px_fd_dup(memory, Abi.Wasm64, fd, (ulong)outPtr);

    public virtual int fd_dup2(LinearMemory memory, int from, int to) => Px_fd_dup2(memory, Abi.Wasm32, from, to);

    public virtual int fd_dup264(LinearMemory memory, int from, int to) => Px_fd_dup2(memory, Abi.Wasm64, from, to);

    public virtual int fd_dupfd(LinearMemory memory, int fd, int min, int outPtr) => Px_fd_dupfd(memory, Abi.Wasm32, fd, min, (uint)outPtr);

    public virtual int fd_dupfd64(LinearMemory memory, int fd, int min, long outPtr) => Px_fd_dupfd(memory, Abi.Wasm64, fd, min, (ulong)outPtr);

    public virtual int fd_filestat_ext(LinearMemory memory, int fd, int outPtr) => Px_fd_filestat_ext(memory, Abi.Wasm32, fd, (uint)outPtr);

    public virtual int fd_filestat_ext64(LinearMemory memory, int fd, long outPtr) => Px_fd_filestat_ext(memory, Abi.Wasm64, fd, (ulong)outPtr);

    public virtual int fd_flock(LinearMemory memory, int fd, int @lock, int wait) => Px_fd_flock(memory, Abi.Wasm32, fd, @lock, wait);

    public virtual int fd_flock64(LinearMemory memory, int fd, int @lock, int wait) => Px_fd_flock(memory, Abi.Wasm64, fd, @lock, wait);

    public virtual int fd_ioctl(LinearMemory memory, int fd, int request, int arg) => Px_fd_ioctl(memory, Abi.Wasm32, fd, request, (uint)arg);

    public virtual int fd_ioctl64(LinearMemory memory, int fd, int request, long arg) => Px_fd_ioctl(memory, Abi.Wasm64, fd, request, (ulong)arg);

    public virtual int fd_lock(LinearMemory memory, int fd, int cmd, int lockPtr) => Px_fd_lock(memory, Abi.Wasm32, fd, cmd, (uint)lockPtr);

    public virtual int fd_lock64(LinearMemory memory, int fd, int cmd, long lockPtr) => Px_fd_lock(memory, Abi.Wasm64, fd, cmd, (ulong)lockPtr);

    public virtual int fd_path(LinearMemory memory, int fd, int bufPtr, int bufLen, int neededPtr) => Px_fd_path(memory, Abi.Wasm32, fd, (uint)bufPtr, bufLen, (uint)neededPtr);

    public virtual int fd_path64(LinearMemory memory, int fd, long bufPtr, int bufLen, long neededPtr) => Px_fd_path(memory, Abi.Wasm64, fd, (ulong)bufPtr, bufLen, (ulong)neededPtr);

    public virtual int host_number_at(LinearMemory memory, int family, int index, int namePtr, int nameCap, int nameLenPtr, int valuePtr) => Px_host_number_at(memory, Abi.Wasm32, family, index, (uint)namePtr, nameCap, (uint)nameLenPtr, (uint)valuePtr);

    public virtual int host_number_at64(LinearMemory memory, int family, int index, long namePtr, int nameCap, long nameLenPtr, long valuePtr) => Px_host_number_at(memory, Abi.Wasm64, family, index, (ulong)namePtr, nameCap, (ulong)nameLenPtr, (ulong)valuePtr);

    public virtual int host_numbering(LinearMemory memory) => Px_host_numbering(memory, Abi.Wasm32);

    public virtual int host_numbering64(LinearMemory memory) => Px_host_numbering(memory, Abi.Wasm64);

    public virtual int path_access(LinearMemory memory, int pathPtr, int pathLen, int amode, int flags) => Px_path_access(memory, Abi.Wasm32, (uint)pathPtr, pathLen, amode, flags);

    public virtual int path_access64(LinearMemory memory, long pathPtr, int pathLen, int amode, int flags) => Px_path_access(memory, Abi.Wasm64, (ulong)pathPtr, pathLen, amode, flags);

    public virtual int path_chmod(LinearMemory memory, int pathPtr, int pathLen, int mode) => Px_path_chmod(memory, Abi.Wasm32, (uint)pathPtr, pathLen, mode);

    public virtual int path_chmod64(LinearMemory memory, long pathPtr, int pathLen, int mode) => Px_path_chmod(memory, Abi.Wasm64, (ulong)pathPtr, pathLen, mode);

    public virtual int path_chown(LinearMemory memory, int pathPtr, int pathLen, int uid, int gid, int follow) => Px_path_chown(memory, Abi.Wasm32, (uint)pathPtr, pathLen, uid, gid, follow);

    public virtual int path_chown64(LinearMemory memory, long pathPtr, int pathLen, int uid, int gid, int follow) => Px_path_chown(memory, Abi.Wasm64, (ulong)pathPtr, pathLen, uid, gid, follow);

    public virtual int path_create_directory_mode(LinearMemory memory, int pathPtr, int pathLen, int mode) => Px_path_create_directory_mode(memory, Abi.Wasm32, (uint)pathPtr, pathLen, mode);

    public virtual int path_create_directory_mode64(LinearMemory memory, long pathPtr, int pathLen, int mode) => Px_path_create_directory_mode(memory, Abi.Wasm64, (ulong)pathPtr, pathLen, mode);

    public virtual int path_filestat_ext(LinearMemory memory, int pathPtr, int pathLen, int follow, int outPtr) => Px_path_filestat_ext(memory, Abi.Wasm32, (uint)pathPtr, pathLen, follow, (uint)outPtr);

    public virtual int path_filestat_ext64(LinearMemory memory, long pathPtr, int pathLen, int follow, long outPtr) => Px_path_filestat_ext(memory, Abi.Wasm64, (ulong)pathPtr, pathLen, follow, (ulong)outPtr);

    public virtual int path_mkfifo(LinearMemory memory, int pathPtr, int pathLen, int mode) => Px_path_mkfifo(memory, Abi.Wasm32, (uint)pathPtr, pathLen, mode);

    public virtual int path_mkfifo64(LinearMemory memory, long pathPtr, int pathLen, int mode) => Px_path_mkfifo(memory, Abi.Wasm64, (ulong)pathPtr, pathLen, mode);

    public virtual int path_open_mode(LinearMemory memory, int dirflags, int pathPtr, int pathLen, int oflags, long fsRightsBase, int fdflags, int mode, int openedFdPtr) => Px_path_open_mode(memory, Abi.Wasm32, dirflags, (uint)pathPtr, pathLen, oflags, fsRightsBase, fdflags, mode, (uint)openedFdPtr);

    public virtual int path_open_mode64(LinearMemory memory, int dirflags, long pathPtr, int pathLen, int oflags, long fsRightsBase, int fdflags, int mode, long openedFdPtr) => Px_path_open_mode(memory, Abi.Wasm64, dirflags, (ulong)pathPtr, pathLen, oflags, fsRightsBase, fdflags, mode, (ulong)openedFdPtr);

    public virtual int pipe(LinearMemory memory, int fdsOutPtr) => Px_pipe(memory, Abi.Wasm32, (uint)fdsOutPtr);

    public virtual int pipe64(LinearMemory memory, long fdsOutPtr) => Px_pipe(memory, Abi.Wasm64, (ulong)fdsOutPtr);

    public virtual int proc_exec(LinearMemory memory, int pathPtr, int argvPtr, int envpPtr, int cwdPtr) => Px_proc_exec(memory, Abi.Wasm32, (uint)pathPtr, (uint)argvPtr, (uint)envpPtr, (uint)cwdPtr);

    public virtual int proc_exec64(LinearMemory memory, long pathPtr, long argvPtr, long envpPtr, long cwdPtr) => Px_proc_exec(memory, Abi.Wasm64, (ulong)pathPtr, (ulong)argvPtr, (ulong)envpPtr, (ulong)cwdPtr);

    public virtual int proc_getpgid(LinearMemory memory, int pid, int outPtr) => Px_proc_getpgid(memory, Abi.Wasm32, pid, (uint)outPtr);

    public virtual int proc_getpgid64(LinearMemory memory, int pid, long outPtr) => Px_proc_getpgid(memory, Abi.Wasm64, pid, (ulong)outPtr);

    public virtual int proc_group_at(LinearMemory memory, int index, int bufPtr, int bufLen, int neededPtr) => Px_proc_group_at(memory, Abi.Wasm32, index, (uint)bufPtr, bufLen, (uint)neededPtr);

    public virtual int proc_group_at64(LinearMemory memory, int index, long bufPtr, int bufLen, long neededPtr) => Px_proc_group_at(memory, Abi.Wasm64, index, (ulong)bufPtr, bufLen, (ulong)neededPtr);

    public virtual int proc_group_by_id(LinearMemory memory, int gid, int bufPtr, int bufLen, int neededPtr) => Px_proc_group_by_id(memory, Abi.Wasm32, gid, (uint)bufPtr, bufLen, (uint)neededPtr);

    public virtual int proc_group_by_id64(LinearMemory memory, int gid, long bufPtr, int bufLen, long neededPtr) => Px_proc_group_by_id(memory, Abi.Wasm64, gid, (ulong)bufPtr, bufLen, (ulong)neededPtr);

    public virtual int proc_group_by_name(LinearMemory memory, int namePtr, int nameLen, int bufPtr, int bufLen, int neededPtr) => Px_proc_group_by_name(memory, Abi.Wasm32, (uint)namePtr, nameLen, (uint)bufPtr, bufLen, (uint)neededPtr);

    public virtual int proc_group_by_name64(LinearMemory memory, long namePtr, int nameLen, long bufPtr, int bufLen, long neededPtr) => Px_proc_group_by_name(memory, Abi.Wasm64, (ulong)namePtr, nameLen, (ulong)bufPtr, bufLen, (ulong)neededPtr);

    public virtual int proc_groups(LinearMemory memory, int bufPtr, int capacity, int countPtr) => Px_proc_groups(memory, Abi.Wasm32, (uint)bufPtr, capacity, (uint)countPtr);

    public virtual int proc_groups64(LinearMemory memory, long bufPtr, int capacity, long countPtr) => Px_proc_groups(memory, Abi.Wasm64, (ulong)bufPtr, capacity, (ulong)countPtr);

    public virtual int proc_ids(LinearMemory memory, int outPtr) => Px_proc_ids(memory, Abi.Wasm32, (uint)outPtr);

    public virtual int proc_ids64(LinearMemory memory, long outPtr) => Px_proc_ids(memory, Abi.Wasm64, (ulong)outPtr);

    public virtual int proc_itimer(LinearMemory memory, int set, long value, long interval, int oldPtr) => Px_proc_itimer(memory, Abi.Wasm32, set, value, interval, (uint)oldPtr);

    public virtual int proc_itimer64(LinearMemory memory, int set, long value, long interval, long oldPtr) => Px_proc_itimer(memory, Abi.Wasm64, set, value, interval, (ulong)oldPtr);

    public virtual int proc_kill(LinearMemory memory, int pid, int sig) => Px_proc_kill(memory, Abi.Wasm32, pid, sig);

    public virtual int proc_kill64(LinearMemory memory, int pid, int sig) => Px_proc_kill(memory, Abi.Wasm64, pid, sig);

    public virtual int proc_priority(LinearMemory memory, int which, int who, int set, int value, int outPtr) => Px_proc_priority(memory, Abi.Wasm32, which, who, set, value, (uint)outPtr);

    public virtual int proc_priority64(LinearMemory memory, int which, int who, int set, int value, long outPtr) => Px_proc_priority(memory, Abi.Wasm64, which, who, set, value, (ulong)outPtr);

    public virtual int proc_setgroups(LinearMemory memory, int listPtr, int count) => Px_proc_setgroups(memory, Abi.Wasm32, (uint)listPtr, count);

    public virtual int proc_setgroups64(LinearMemory memory, long listPtr, int count) => Px_proc_setgroups(memory, Abi.Wasm64, (ulong)listPtr, count);

    public virtual int proc_setids(LinearMemory memory, int request, int a, int b, int c) => Px_proc_setids(memory, Abi.Wasm32, request, a, b, c);

    public virtual int proc_setids64(LinearMemory memory, int request, int a, int b, int c) => Px_proc_setids(memory, Abi.Wasm64, request, a, b, c);

    public virtual int proc_setpgid(LinearMemory memory, int pid, int pgid) => Px_proc_setpgid(memory, Abi.Wasm32, pid, pgid);

    public virtual int proc_setpgid64(LinearMemory memory, int pid, int pgid) => Px_proc_setpgid(memory, Abi.Wasm64, pid, pgid);

    public virtual int proc_setsid(LinearMemory memory, int outPtr) => Px_proc_setsid(memory, Abi.Wasm32, (uint)outPtr);

    public virtual int proc_setsid64(LinearMemory memory, long outPtr) => Px_proc_setsid(memory, Abi.Wasm64, (ulong)outPtr);

    public virtual int proc_signal_dispositions(LinearMemory memory, long handled, long ignored, long blocked) => Px_proc_signal_dispositions(memory, Abi.Wasm32, handled, ignored, blocked);

    public virtual int proc_signal_dispositions64(LinearMemory memory, long handled, long ignored, long blocked) => Px_proc_signal_dispositions(memory, Abi.Wasm64, handled, ignored, blocked);

    public virtual int proc_signal_ignored(LinearMemory memory, int sig) => Px_proc_signal_ignored(memory, Abi.Wasm32, sig);

    public virtual int proc_signal_ignored64(LinearMemory memory, int sig) => Px_proc_signal_ignored(memory, Abi.Wasm64, sig);

    public virtual int proc_signal_register(LinearMemory memory, int flagPtr) => Px_proc_signal_register(memory, Abi.Wasm32, (uint)flagPtr);

    public virtual int proc_signal_register64(LinearMemory memory, long flagPtr) => Px_proc_signal_register(memory, Abi.Wasm64, (ulong)flagPtr);

    public virtual int proc_signal_take(LinearMemory memory, int maskPtr) => Px_proc_signal_take(memory, Abi.Wasm32, (uint)maskPtr);

    public virtual int proc_signal_take64(LinearMemory memory, long maskPtr) => Px_proc_signal_take(memory, Abi.Wasm64, (ulong)maskPtr);

    public virtual int proc_spawn(LinearMemory memory, int pathPtr, int argvPtr, int envpPtr, int stdinFd, int stdoutFd, int stderrFd, int cwdPtr, int pidOutPtr) => Px_proc_spawn(memory, Abi.Wasm32, (uint)pathPtr, (uint)argvPtr, (uint)envpPtr, stdinFd, stdoutFd, stderrFd, (uint)cwdPtr, (uint)pidOutPtr);

    public virtual int proc_spawn64(LinearMemory memory, long pathPtr, long argvPtr, long envpPtr, int stdinFd, int stdoutFd, int stderrFd, long cwdPtr, long pidOutPtr) => Px_proc_spawn(memory, Abi.Wasm64, (ulong)pathPtr, (ulong)argvPtr, (ulong)envpPtr, stdinFd, stdoutFd, stderrFd, (ulong)cwdPtr, (ulong)pidOutPtr);

    public virtual int proc_syslog(LinearMemory memory, int severity, int facility, int options, int identPtr, int identLen, int msgPtr, int msgLen) => Px_proc_syslog(memory, Abi.Wasm32, severity, facility, options, (uint)identPtr, identLen, (uint)msgPtr, msgLen);

    public virtual int proc_syslog64(LinearMemory memory, int severity, int facility, int options, long identPtr, int identLen, long msgPtr, int msgLen) => Px_proc_syslog(memory, Abi.Wasm64, severity, facility, options, (ulong)identPtr, identLen, (ulong)msgPtr, msgLen);

    public virtual int proc_syslog_close(LinearMemory memory) => Px_proc_syslog_close(memory, Abi.Wasm32);

    public virtual int proc_syslog_close64(LinearMemory memory) => Px_proc_syslog_close(memory, Abi.Wasm64);

    public virtual int proc_syslog_open(LinearMemory memory, int identPtr, int identLen, int options, int facility) => Px_proc_syslog_open(memory, Abi.Wasm32, (uint)identPtr, identLen, options, facility);

    public virtual int proc_syslog_open64(LinearMemory memory, long identPtr, int identLen, int options, int facility) => Px_proc_syslog_open(memory, Abi.Wasm64, (ulong)identPtr, identLen, options, facility);

    public virtual void proc_terminate(LinearMemory memory, int sig) => Px_proc_terminate(memory, Abi.Wasm32, sig);

    public virtual void proc_terminate64(LinearMemory memory, int sig) => Px_proc_terminate(memory, Abi.Wasm64, sig);

    public virtual int proc_times(LinearMemory memory, int outPtr) => Px_proc_times(memory, Abi.Wasm32, (uint)outPtr);

    public virtual int proc_times64(LinearMemory memory, long outPtr) => Px_proc_times(memory, Abi.Wasm64, (ulong)outPtr);

    public virtual int proc_umask(LinearMemory memory, int mask) => Px_proc_umask(memory, Abi.Wasm32, mask);

    public virtual int proc_umask64(LinearMemory memory, int mask) => Px_proc_umask(memory, Abi.Wasm64, mask);

    public virtual int proc_uname(LinearMemory memory, int bufPtr, int bufLen, int neededPtr) => Px_proc_uname(memory, Abi.Wasm32, (uint)bufPtr, bufLen, (uint)neededPtr);

    public virtual int proc_uname64(LinearMemory memory, long bufPtr, int bufLen, long neededPtr) => Px_proc_uname(memory, Abi.Wasm64, (ulong)bufPtr, bufLen, (ulong)neededPtr);

    public virtual int proc_user_at(LinearMemory memory, int index, int bufPtr, int bufLen, int neededPtr) => Px_proc_user_at(memory, Abi.Wasm32, index, (uint)bufPtr, bufLen, (uint)neededPtr);

    public virtual int proc_user_at64(LinearMemory memory, int index, long bufPtr, int bufLen, long neededPtr) => Px_proc_user_at(memory, Abi.Wasm64, index, (ulong)bufPtr, bufLen, (ulong)neededPtr);

    public virtual int proc_user_by_id(LinearMemory memory, int uid, int bufPtr, int bufLen, int neededPtr) => Px_proc_user_by_id(memory, Abi.Wasm32, uid, (uint)bufPtr, bufLen, (uint)neededPtr);

    public virtual int proc_user_by_id64(LinearMemory memory, int uid, long bufPtr, int bufLen, long neededPtr) => Px_proc_user_by_id(memory, Abi.Wasm64, uid, (ulong)bufPtr, bufLen, (ulong)neededPtr);

    public virtual int proc_user_by_name(LinearMemory memory, int namePtr, int nameLen, int bufPtr, int bufLen, int neededPtr) => Px_proc_user_by_name(memory, Abi.Wasm32, (uint)namePtr, nameLen, (uint)bufPtr, bufLen, (uint)neededPtr);

    public virtual int proc_user_by_name64(LinearMemory memory, long namePtr, int nameLen, long bufPtr, int bufLen, long neededPtr) => Px_proc_user_by_name(memory, Abi.Wasm64, (ulong)namePtr, nameLen, (ulong)bufPtr, bufLen, (ulong)neededPtr);

    public virtual int proc_wait(LinearMemory memory, int pid, int options, int statusOutPtr) => Px_proc_wait(memory, Abi.Wasm32, pid, options, (uint)statusOutPtr);

    public virtual int proc_wait64(LinearMemory memory, int pid, int options, long statusOutPtr) => Px_proc_wait(memory, Abi.Wasm64, pid, options, (ulong)statusOutPtr);

    public virtual int proc_wait_any(LinearMemory memory, int options, int pidOutPtr, int statusOutPtr) => Px_proc_wait_any(memory, Abi.Wasm32, options, (uint)pidOutPtr, (uint)statusOutPtr);

    public virtual int proc_wait_any64(LinearMemory memory, int options, long pidOutPtr, long statusOutPtr) => Px_proc_wait_any(memory, Abi.Wasm64, options, (ulong)pidOutPtr, (ulong)statusOutPtr);

    public virtual int proc_wait_group(LinearMemory memory, int pgid, int options, int pidOutPtr, int statusOutPtr) => Px_proc_wait_group(memory, Abi.Wasm32, pgid, options, (uint)pidOutPtr, (uint)statusOutPtr);

    public virtual int proc_wait_group64(LinearMemory memory, int pgid, int options, long pidOutPtr, long statusOutPtr) => Px_proc_wait_group(memory, Abi.Wasm64, pgid, options, (ulong)pidOutPtr, (ulong)statusOutPtr);

    public virtual int sock_bind_addr(LinearMemory memory, int fd, int addrPtr, int pathPtr, int pathLen) => Px_sock_bind_addr(memory, Abi.Wasm32, fd, (uint)addrPtr, (uint)pathPtr, pathLen);

    public virtual int sock_bind_addr64(LinearMemory memory, int fd, long addrPtr, long pathPtr, int pathLen) => Px_sock_bind_addr(memory, Abi.Wasm64, fd, (ulong)addrPtr, (ulong)pathPtr, pathLen);

    public virtual int sock_connect(LinearMemory memory, int fd, int ipBE, int port) => Px_sock_connect(memory, Abi.Wasm32, fd, ipBE, port);

    public virtual int sock_connect64(LinearMemory memory, int fd, int ipBE, int port) => Px_sock_connect(memory, Abi.Wasm64, fd, ipBE, port);

    public virtual int sock_connect_addr(LinearMemory memory, int fd, int addrPtr, int pathPtr, int pathLen) => Px_sock_connect_addr(memory, Abi.Wasm32, fd, (uint)addrPtr, (uint)pathPtr, pathLen);

    public virtual int sock_connect_addr64(LinearMemory memory, int fd, long addrPtr, long pathPtr, int pathLen) => Px_sock_connect_addr(memory, Abi.Wasm64, fd, (ulong)addrPtr, (ulong)pathPtr, pathLen);

    public virtual int sock_getaddrinfo(LinearMemory memory, int nodePtr, int nodeLen, int outPtr) => Px_sock_getaddrinfo(memory, Abi.Wasm32, (uint)nodePtr, nodeLen, (uint)outPtr);

    public virtual int sock_getaddrinfo64(LinearMemory memory, long nodePtr, int nodeLen, long outPtr) => Px_sock_getaddrinfo(memory, Abi.Wasm64, (ulong)nodePtr, nodeLen, (ulong)outPtr);

    public virtual int sock_listen(LinearMemory memory, int fd, int backlog) => Px_sock_listen(memory, Abi.Wasm32, fd, backlog);

    public virtual int sock_listen64(LinearMemory memory, int fd, int backlog) => Px_sock_listen(memory, Abi.Wasm64, fd, backlog);

    public virtual int sock_name(LinearMemory memory, int fd, int peer, int addrPtr) => Px_sock_name(memory, Abi.Wasm32, fd, peer, (uint)addrPtr);

    public virtual int sock_name64(LinearMemory memory, int fd, int peer, long addrPtr) => Px_sock_name(memory, Abi.Wasm64, fd, peer, (ulong)addrPtr);

    public virtual int sock_open(LinearMemory memory, int family, int typ) => Px_sock_open(memory, Abi.Wasm32, family, typ);

    public virtual int sock_open64(LinearMemory memory, int family, int typ) => Px_sock_open(memory, Abi.Wasm64, family, typ);

    public virtual int sock_host_by_name(LinearMemory memory, int nodePtr, int nodeLen, int bufPtr, int bufLen, int neededPtr) => Px_sock_host_by_name(memory, Abi.Wasm32, (uint)nodePtr, nodeLen, (uint)bufPtr, bufLen, (uint)neededPtr);

    public virtual int sock_host_by_name64(LinearMemory memory, long nodePtr, int nodeLen, long bufPtr, int bufLen, long neededPtr) => Px_sock_host_by_name(memory, Abi.Wasm64, (ulong)nodePtr, nodeLen, (ulong)bufPtr, bufLen, (ulong)neededPtr);

    public virtual int sock_recvfrom_addr(LinearMemory memory, int fd, int bufPtr, int bufLen, int flags, int addrPtr, int receivedPtr) => Px_sock_recvfrom_addr(memory, Abi.Wasm32, fd, (uint)bufPtr, bufLen, flags, (uint)addrPtr, (uint)receivedPtr);

    public virtual int sock_recvfrom_addr64(LinearMemory memory, int fd, long bufPtr, int bufLen, int flags, long addrPtr, long receivedPtr) => Px_sock_recvfrom_addr(memory, Abi.Wasm64, fd, (ulong)bufPtr, bufLen, flags, (ulong)addrPtr, (ulong)receivedPtr);

    public virtual int sock_resolve(LinearMemory memory, int nodePtr, int nodeLen, int family, int outPtr, int limit, int countPtr) => Px_sock_resolve(memory, Abi.Wasm32, (uint)nodePtr, nodeLen, family, (uint)outPtr, limit, (uint)countPtr);

    public virtual int sock_resolve64(LinearMemory memory, long nodePtr, int nodeLen, int family, long outPtr, int limit, long countPtr) => Px_sock_resolve(memory, Abi.Wasm64, (ulong)nodePtr, nodeLen, family, (ulong)outPtr, limit, (ulong)countPtr);

    public virtual int sock_reverse_addr(LinearMemory memory, int addrPtr, int bufPtr, int bufLen, int neededPtr) => Px_sock_reverse_addr(memory, Abi.Wasm32, (uint)addrPtr, (uint)bufPtr, bufLen, (uint)neededPtr);

    public virtual int sock_reverse_addr64(LinearMemory memory, long addrPtr, long bufPtr, int bufLen, long neededPtr) => Px_sock_reverse_addr(memory, Abi.Wasm64, (ulong)addrPtr, (ulong)bufPtr, bufLen, (ulong)neededPtr);

    public virtual int sock_sendto_addr(LinearMemory memory, int fd, int bufPtr, int bufLen, int flags, int addrPtr, int pathPtr, int pathLen, int sentPtr) => Px_sock_sendto_addr(memory, Abi.Wasm32, fd, (uint)bufPtr, bufLen, flags, (uint)addrPtr, (uint)pathPtr, pathLen, (uint)sentPtr);

    public virtual int sock_sendto_addr64(LinearMemory memory, int fd, long bufPtr, int bufLen, int flags, long addrPtr, long pathPtr, int pathLen, long sentPtr) => Px_sock_sendto_addr(memory, Abi.Wasm64, fd, (ulong)bufPtr, bufLen, flags, (ulong)addrPtr, (ulong)pathPtr, pathLen, (ulong)sentPtr);

    public virtual int sock_service(LinearMemory memory, int namePtr, int nameLen, int port, int byPort, int protoPtr, int protoLen, int bufPtr, int bufLen, int neededPtr) => Px_sock_service(memory, Abi.Wasm32, (uint)namePtr, nameLen, port, byPort, (uint)protoPtr, protoLen, (uint)bufPtr, bufLen, (uint)neededPtr);

    public virtual int sock_service64(LinearMemory memory, long namePtr, int nameLen, int port, int byPort, long protoPtr, int protoLen, long bufPtr, int bufLen, long neededPtr) => Px_sock_service(memory, Abi.Wasm64, (ulong)namePtr, nameLen, port, byPort, (ulong)protoPtr, protoLen, (ulong)bufPtr, bufLen, (ulong)neededPtr);

    public virtual int sock_getopt(LinearMemory memory, int fd, int option, int valuePtr) => Px_sock_getopt(memory, Abi.Wasm32, fd, option, (uint)valuePtr);

    public virtual int sock_getopt64(LinearMemory memory, int fd, int option, long valuePtr) => Px_sock_getopt(memory, Abi.Wasm64, fd, option, (ulong)valuePtr);

    public virtual int sock_setopt(LinearMemory memory, int fd, int option, int value) => Px_sock_setopt(memory, Abi.Wasm32, fd, option, value);

    public virtual int sock_setopt64(LinearMemory memory, int fd, int option, int value) => Px_sock_setopt(memory, Abi.Wasm64, fd, option, value);

    public virtual int sock_socket(LinearMemory memory, int domain, int typ) => Px_sock_socket(memory, Abi.Wasm32, domain, typ);

    public virtual int sock_socket64(LinearMemory memory, int domain, int typ) => Px_sock_socket(memory, Abi.Wasm64, domain, typ);

    public virtual int sock_socketpair(LinearMemory memory, int family, int typ, int fdsOutPtr) => Px_sock_socketpair(memory, Abi.Wasm32, family, typ, (uint)fdsOutPtr);

    public virtual int sock_socketpair64(LinearMemory memory, int family, int typ, long fdsOutPtr) => Px_sock_socketpair(memory, Abi.Wasm64, family, typ, (ulong)fdsOutPtr);

    public virtual int sock_timeout(LinearMemory memory, int fd, int which, int set, long nanos, int oldPtr) => Px_sock_timeout(memory, Abi.Wasm32, fd, which, set, nanos, (uint)oldPtr);

    public virtual int sock_timeout64(LinearMemory memory, int fd, int which, int set, long nanos, long oldPtr) => Px_sock_timeout(memory, Abi.Wasm64, fd, which, set, nanos, (ulong)oldPtr);

    public virtual int proc_chdir(LinearMemory memory, int pathPtr, int pathLen) => Px_proc_chdir(memory, Abi.Wasm32, (uint)pathPtr, pathLen);

    public virtual int proc_chdir64(LinearMemory memory, long pathPtr, int pathLen) => Px_proc_chdir(memory, Abi.Wasm64, (ulong)pathPtr, pathLen);

    public virtual int proc_setenv(LinearMemory memory, int namePtr, int nameLen, int valuePtr, int valueLen, int hasValue) => Px_proc_setenv(memory, Abi.Wasm32, (uint)namePtr, nameLen, (uint)valuePtr, valueLen, hasValue);

    public virtual int proc_setenv64(LinearMemory memory, long namePtr, int nameLen, long valuePtr, int valueLen, int hasValue) => Px_proc_setenv(memory, Abi.Wasm64, (ulong)namePtr, nameLen, (ulong)valuePtr, valueLen, hasValue);

    public virtual int ipc_ctl(LinearMemory memory, int kind, int id, int num, int cmd, long arg, int bufPtr, int resultPtr) => Px_ipc_ctl(memory, Abi.Wasm32, kind, id, num, cmd, arg, (uint)bufPtr, (uint)resultPtr);

    public virtual int ipc_ctl64(LinearMemory memory, int kind, int id, int num, int cmd, long arg, long bufPtr, long resultPtr) => Px_ipc_ctl(memory, Abi.Wasm64, kind, id, num, cmd, arg, (ulong)bufPtr, (ulong)resultPtr);

    public virtual int ipc_get(LinearMemory memory, int kind, int key, long arg, int flags, int idPtr) => Px_ipc_get(memory, Abi.Wasm32, kind, key, arg, flags, (uint)idPtr);

    public virtual int ipc_get64(LinearMemory memory, int kind, int key, long arg, int flags, long idPtr) => Px_ipc_get(memory, Abi.Wasm64, kind, key, arg, flags, (ulong)idPtr);

    public virtual int ipc_msgrcv(LinearMemory memory, int id, int msgPtr, long size, long typ, int flags, int receivedPtr) => Px_ipc_msgrcv(memory, Abi.Wasm32, id, (uint)msgPtr, size, typ, flags, (uint)receivedPtr);

    public virtual int ipc_msgrcv64(LinearMemory memory, int id, long msgPtr, long size, long typ, int flags, long receivedPtr) => Px_ipc_msgrcv(memory, Abi.Wasm64, id, (ulong)msgPtr, size, typ, flags, (ulong)receivedPtr);

    public virtual int ipc_msgsnd(LinearMemory memory, int id, int msgPtr, long size, int flags) => Px_ipc_msgsnd(memory, Abi.Wasm32, id, (uint)msgPtr, size, flags);

    public virtual int ipc_msgsnd64(LinearMemory memory, int id, long msgPtr, long size, int flags) => Px_ipc_msgsnd(memory, Abi.Wasm64, id, (ulong)msgPtr, size, flags);

    public virtual int ipc_semop(LinearMemory memory, int id, int opsPtr, long nops) => Px_ipc_semop(memory, Abi.Wasm32, id, (uint)opsPtr, nops);

    public virtual int ipc_semop64(LinearMemory memory, int id, long opsPtr, long nops) => Px_ipc_semop(memory, Abi.Wasm64, id, (ulong)opsPtr, nops);

    public virtual int ipc_shmat(LinearMemory memory, int id, int addr, long size, int flags) => Px_ipc_shmat(memory, Abi.Wasm32, id, (uint)addr, size, flags);

    public virtual int ipc_shmat64(LinearMemory memory, int id, long addr, long size, int flags) => Px_ipc_shmat(memory, Abi.Wasm64, id, (ulong)addr, size, flags);

    public virtual int ipc_shmdt(LinearMemory memory, int addr) => Px_ipc_shmdt(memory, Abi.Wasm32, (uint)addr);

    public virtual int ipc_shmdt64(LinearMemory memory, long addr) => Px_ipc_shmdt(memory, Abi.Wasm64, (ulong)addr);

    public virtual int sys_syscall(LinearMemory memory, long number, int argsPtr, int nargs, int ptrs, int resultPtr) => Px_sys_syscall(memory, Abi.Wasm32, number, (uint)argsPtr, nargs, ptrs, (uint)resultPtr);

    public virtual int sys_syscall64(LinearMemory memory, long number, long argsPtr, int nargs, int ptrs, long resultPtr) => Px_sys_syscall(memory, Abi.Wasm64, number, (ulong)argsPtr, nargs, ptrs, (ulong)resultPtr);

    public virtual int proc_fork(LinearMemory memory, int pidOutPtr) => Px_proc_fork(memory, Abi.Wasm32, (uint)pidOutPtr);

    public virtual int proc_fork64(LinearMemory memory, long pidOutPtr) => Px_proc_fork(memory, Abi.Wasm64, (ulong)pidOutPtr);
}

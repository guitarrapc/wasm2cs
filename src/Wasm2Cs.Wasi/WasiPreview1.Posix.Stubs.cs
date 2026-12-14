using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

public partial class WasiPreview1
{
    // The functions of the POSIX extension this implementation does not provide: ENOSYS, in the
    // sign the function reports errors with. A host provides them by overriding the public methods.

    private int Px_clock_zone(LinearMemory memory, Abi abi, ulong tzPtr, int tzLen, int hasTZ, long t, int local, ulong outPtr) => -(int)WasiErrno.NoSys;

    private int Px_fd_flock(LinearMemory memory, Abi abi, int fd, int @lock, int wait) => -(int)WasiErrno.NoSys;

    private int Px_fd_ioctl(LinearMemory memory, Abi abi, int fd, int request, ulong arg) => -(int)WasiErrno.NoSys;

    private int Px_fd_lock(LinearMemory memory, Abi abi, int fd, int cmd, ulong lockPtr) => -(int)WasiErrno.NoSys;

    private int Px_host_number_at(LinearMemory memory, Abi abi, int family, int index, ulong namePtr, int nameCap, ulong nameLenPtr, ulong valuePtr) => -(int)WasiErrno.NoSys;

    private int Px_host_numbering(LinearMemory memory, Abi abi) => -(int)WasiErrno.NoSys;

    private int Px_path_mkfifo(LinearMemory memory, Abi abi, ulong pathPtr, int pathLen, int mode) => -(int)WasiErrno.NoSys;

    private int Px_proc_group_at(LinearMemory memory, Abi abi, int index, ulong bufPtr, int bufLen, ulong neededPtr) => -(int)WasiErrno.NoSys;

    private int Px_proc_group_by_id(LinearMemory memory, Abi abi, int gid, ulong bufPtr, int bufLen, ulong neededPtr) => -(int)WasiErrno.NoSys;

    private int Px_proc_group_by_name(LinearMemory memory, Abi abi, ulong namePtr, int nameLen, ulong bufPtr, int bufLen, ulong neededPtr) => -(int)WasiErrno.NoSys;

    private int Px_proc_setgroups(LinearMemory memory, Abi abi, ulong listPtr, int count) => -(int)WasiErrno.NoSys;

    private int Px_proc_setids(LinearMemory memory, Abi abi, int request, int a, int b, int c) => -(int)WasiErrno.NoSys;

    private int Px_proc_syslog(LinearMemory memory, Abi abi, int severity, int facility, int options, ulong identPtr, int identLen, ulong msgPtr, int msgLen) => -(int)WasiErrno.NoSys;

    private int Px_proc_syslog_close(LinearMemory memory, Abi abi) => -(int)WasiErrno.NoSys;

    private int Px_proc_syslog_open(LinearMemory memory, Abi abi, ulong identPtr, int identLen, int options, int facility) => -(int)WasiErrno.NoSys;

    private int Px_proc_uname(LinearMemory memory, Abi abi, ulong bufPtr, int bufLen, ulong neededPtr) => -(int)WasiErrno.NoSys;

    private int Px_proc_user_at(LinearMemory memory, Abi abi, int index, ulong bufPtr, int bufLen, ulong neededPtr) => -(int)WasiErrno.NoSys;

    private int Px_proc_user_by_id(LinearMemory memory, Abi abi, int uid, ulong bufPtr, int bufLen, ulong neededPtr) => -(int)WasiErrno.NoSys;

    private int Px_proc_user_by_name(LinearMemory memory, Abi abi, ulong namePtr, int nameLen, ulong bufPtr, int bufLen, ulong neededPtr) => -(int)WasiErrno.NoSys;

    private int Px_sock_host_by_name(LinearMemory memory, Abi abi, ulong nodePtr, int nodeLen, ulong bufPtr, int bufLen, ulong neededPtr) => -(int)WasiErrno.NoSys;

    private int Px_sock_reverse_addr(LinearMemory memory, Abi abi, ulong addrPtr, ulong bufPtr, int bufLen, ulong neededPtr) => -(int)WasiErrno.NoSys;

    private int Px_sock_service(LinearMemory memory, Abi abi, ulong namePtr, int nameLen, int port, int byPort, ulong protoPtr, int protoLen, ulong bufPtr, int bufLen, ulong neededPtr) => -(int)WasiErrno.NoSys;

    private int Px_ipc_ctl(LinearMemory memory, Abi abi, int kind, int id, int num, int cmd, long arg, ulong bufPtr, ulong resultPtr) => -(int)WasiErrno.NoSys;

    private int Px_ipc_get(LinearMemory memory, Abi abi, int kind, int key, long arg, int flags, ulong idPtr) => -(int)WasiErrno.NoSys;

    private int Px_ipc_msgrcv(LinearMemory memory, Abi abi, int id, ulong msgPtr, long size, long typ, int flags, ulong receivedPtr) => -(int)WasiErrno.NoSys;

    private int Px_ipc_msgsnd(LinearMemory memory, Abi abi, int id, ulong msgPtr, long size, int flags) => -(int)WasiErrno.NoSys;

    private int Px_ipc_semop(LinearMemory memory, Abi abi, int id, ulong opsPtr, long nops) => -(int)WasiErrno.NoSys;

    private int Px_ipc_shmat(LinearMemory memory, Abi abi, int id, ulong addr, long size, int flags) => -(int)WasiErrno.NoSys;

    private int Px_ipc_shmdt(LinearMemory memory, Abi abi, ulong addr) => -(int)WasiErrno.NoSys;

    private int Px_sys_syscall(LinearMemory memory, Abi abi, long number, ulong argsPtr, int nargs, int ptrs, ulong resultPtr) => -(int)WasiErrno.NoSys;

    private int Px_proc_fork(LinearMemory memory, Abi abi, ulong pidOutPtr) => -(int)WasiErrno.NoSys;
}

using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

public partial class WasiPreview1
{
    // The functions of the POSIX extension this implementation does not provide: ENOSYS, in the
    // sign the function reports errors with. A host provides them by overriding the public methods.

    private int Px_path_mkfifo(LinearMemory memory, Abi abi, ulong pathPtr, int pathLen, int mode) => -(int)WasiErrno.NoSys;

    private int Px_proc_setgroups(LinearMemory memory, Abi abi, ulong listPtr, int count) => -(int)WasiErrno.NoSys;

    private int Px_proc_setids(LinearMemory memory, Abi abi, int request, int a, int b, int c) => -(int)WasiErrno.NoSys;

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

using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

public partial class WasiPreview1
{
    // The functions of the POSIX extension this implementation does not provide: ENOSYS, in the
    // sign the function reports errors with. A host provides them by overriding the public methods.

    private int Px_sys_syscall(LinearMemory memory, Abi abi, long number, ulong argsPtr, int nargs, int ptrs, ulong resultPtr) => -(int)WasiErrno.NoSys;

}

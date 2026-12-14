using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

public partial class WasiPreview1
{
    // preview1 only uses sockets the host preopens, and this class preopens none: every descriptor
    // is not a socket. A host with sockets overrides these.

    private int NotSocket(int fd) => Get(fd) == null ? Badf : E(WasiErrno.NotSock);

    public virtual int sock_accept(LinearMemory memory, int fd, int flags, int resultFd) => NotSocket(fd);

    public virtual int sock_recv(LinearMemory memory, int fd, int riData, int riDataLen, int riFlags, int roDataLen, int roFlags) => NotSocket(fd);

    public virtual int sock_send(LinearMemory memory, int fd, int siData, int siDataLen, int siFlags, int soDataLen) => NotSocket(fd);

    public virtual int sock_shutdown(LinearMemory memory, int fd, int how) => NotSocket(fd);
}

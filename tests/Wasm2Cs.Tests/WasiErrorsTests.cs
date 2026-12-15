using System.Buffers.Binary;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasi;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary><see cref="WasiConfig.Errors"/>: host errors that the guest's call cannot be given.</summary>
public sealed unsafe class WasiErrorsTests : IDisposable
{
    private readonly LinearMemory _mem = new(1);

    public void Dispose() => _mem.Dispose();

    private sealed class FailingStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => 0;
        public override long Seek(long offset, SeekOrigin origin) => 0;
        public override void SetLength(long value) { }
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("disk on fire");
    }

    [Fact]
    public void AWriteThatFailsIsReported()
    {
        var seen = new List<(string, Exception)>();
        using var w = new WasiPreview1(new WasiConfig { Stdout = new FailingStream(), Errors = (op, e) => seen.Add((op, e)) });
        // One iovec of 3 bytes at 100.
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(_mem.Base, 4), 100);
        BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(_mem.Base + 4, 4), 3);
        Assert.Equal((int)WasiErrno.Io, w.fd_write(_mem, 1, 0, 1, 16));
        var (op, ex) = Assert.Single(seen);
        Assert.Equal("fd_write", op);
        Assert.Equal("disk on fire", ex.Message);
    }

    [Fact]
    public void ASyslogThatThrowsIsReported()
    {
        var seen = new List<string>();
        using var w = new WasiPreview1(new WasiConfig { Syslog = _ => throw new InvalidOperationException(), Errors = (op, _) => seen.Add(op) });
        Assert.Equal(-(int)WasiErrno.Io, w.proc_syslog(_mem, 6, 3, 0, 0, 0, 0, 0));
        Assert.Equal(["proc_syslog"], seen);
    }

    [Fact]
    public void AHostPreopenIsGivenTheErrorsOfTheConfiguration()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            using var fs = new HostFileSystem(dir.FullName);
            Action<string, Exception> errors = (_, _) => { };
            using var w = new WasiPreview1(new WasiConfig { Preopens = [new WasiPreopen("/", fs)], Errors = errors });
            Assert.Same(errors, fs.Errors);
        }
        finally { dir.Delete(true); }
    }
}

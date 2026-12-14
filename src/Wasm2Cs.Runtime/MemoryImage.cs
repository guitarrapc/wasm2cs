using System.Runtime.InteropServices;

namespace Wasm2Cs.Runtime;

/// <summary>
/// The contents of a <see cref="LinearMemory"/> at one moment, from which new memories start
/// copy-on-write: each new memory maps the image privately, reads its pages from it and copies
/// a page only when it writes it. Many instances made from one image share its unwritten pages.
/// </summary>
/// <remarks>
/// On Linux the image is a sparse memfd (pages of zeros take no space) and a new memory maps it
/// with <c>MAP_PRIVATE</c>, so making one costs the same whatever the image's size. Elsewhere the
/// image is a copy in native memory and each new memory copies it.
/// An image does not change: later writes to the memory it was captured from do not reach it.
/// Memories made from it stay valid after it is disposed.
/// </remarks>
public sealed unsafe class MemoryImage : IDisposable
{
    private int _fd = -1;
    private byte* _copy;
    private bool _disposed;

    /// <summary>The size of the captured memory, in bytes.</summary>
    public ulong Size { get; }

    /// <summary>The size of the captured memory, in pages.</summary>
    public ulong Pages => Size / LinearMemory.PageSize;

    /// <summary>Whether new memories map the image copy-on-write (Linux), rather than copy it.</summary>
    public bool CopyOnWrite => _fd >= 0;

    /// <summary>The captured memory's maximum, in pages.</summary>
    public ulong MaxPages { get; }

    /// <summary>Whether the captured memory uses 64-bit addresses.</summary>
    public bool Is64 { get; }

    /// <summary>Whether the captured memory is shared (threads).</summary>
    public bool Shared { get; }

    /// <summary>Whether the captured memory is guarded; new memories are guarded the same way.</summary>
    public bool Guarded { get; }

    private MemoryImage(LinearMemory memory)
    {
        Size = memory.Size;
        MaxPages = memory.MaxPages;
        Is64 = memory.Is64;
        Shared = memory.Shared;
        Guarded = memory.Guarded;
    }

    /// <summary>
    /// Captures the current contents of <paramref name="memory"/>. Nothing may write the memory
    /// while it is captured (pause the instance's threads).
    /// </summary>
    public static MemoryImage Capture(LinearMemory memory)
    {
        ArgumentNullException.ThrowIfNull(memory);
        var image = new MemoryImage(memory);
        ulong size = image.Size;
        byte* src = memory.Base;
        if (OperatingSystem.IsLinux() && Environment.Is64BitProcess)
        {
            int fd = Linux.memfd_create("wasm2cs-image", Linux.MFD_CLOEXEC);
            if (fd >= 0)
            {
                image._fd = fd;
                if (Linux.ftruncate(fd, (long)size) != 0) { image.Dispose(); throw new IOException("cannot size the memory image"); }
                // Write only the chunks that are not all zeros: the memfd stays sparse.
                const ulong chunk = LinearMemory.PageSize;
                for (ulong off = 0; off < size; off += chunk)
                {
                    var span = new ReadOnlySpan<byte>(src + off, (int)Math.Min(chunk, size - off));
                    if (!span.ContainsAnyExcept((byte)0)) continue;
                    if (!WriteAll(fd, src + off, (ulong)span.Length, off)) { image.Dispose(); throw new IOException("cannot write the memory image"); }
                }
                return image;
            }
        }
        image._copy = (byte*)NativeMemory.Alloc((nuint)Math.Max(size, 1));
        Buffer.MemoryCopy(src, image._copy, size, size);
        return image;
    }

    private static bool WriteAll(int fd, byte* p, ulong length, ulong offset)
    {
        while (length > 0)
        {
            nint n = Linux.pwrite(fd, p, (nuint)Math.Min(length, 1UL << 30), (long)offset);
            if (n <= 0)
            {
                if (n < 0 && Marshal.GetLastPInvokeError() == 4) continue; // EINTR
                return false;
            }
            p += n; length -= (ulong)n; offset += (ulong)n;
        }
        return true;
    }

    /// <summary>
    /// A new memory that starts with the image's contents: copy-on-write on Linux, a copy
    /// elsewhere. It has the captured memory's index type, sharing and guard, and grows like any.
    /// </summary>
    /// <param name="maxPages">The new memory's maximum; null keeps the captured memory's.</param>
    /// <param name="reservePages">Address space to reserve, as for <see cref="LinearMemory"/>.</param>
    public LinearMemory NewMemory(ulong? maxPages = null, ulong? reservePages = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var memory = new LinearMemory(Pages, maxPages ?? MaxPages, reservePages, Guarded, Shared, Is64);
        try
        {
            if (Size == 0) return memory;
            if (_fd >= 0)
            {
                // Over the committed pages: the image's pages, private to this memory.
                void* p = Linux.mmap(memory.Base, (nuint)Size, Linux.PROT_READ | Linux.PROT_WRITE, Linux.MAP_PRIVATE | Linux.MAP_FIXED, _fd, 0);
                if (p != memory.Base) throw new OutOfMemoryException("cannot map the memory image");
            }
            else
            {
                Buffer.MemoryCopy(_copy, memory.Base, Size, Size);
            }
            return memory;
        }
        catch
        {
            memory.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_fd >= 0) { Linux.close(_fd); _fd = -1; }
        if (_copy != null) { NativeMemory.Free(_copy); _copy = null; }
        GC.SuppressFinalize(this);
    }

    ~MemoryImage() => Dispose();

    private static class Linux
    {
        public const int PROT_READ = 1, PROT_WRITE = 2;
        public const int MAP_PRIVATE = 0x02, MAP_FIXED = 0x10;
        public const uint MFD_CLOEXEC = 1;

        [DllImport("libc", SetLastError = true)]
        public static extern int memfd_create([MarshalAs(UnmanagedType.LPUTF8Str)] string name, uint flags);

        [DllImport("libc", SetLastError = true)]
        public static extern int ftruncate(int fd, long length);

        [DllImport("libc", SetLastError = true)]
        public static extern nint pwrite(int fd, void* buf, nuint count, long offset);

        [DllImport("libc", SetLastError = true)]
        public static extern int close(int fd);

        [DllImport("libc", SetLastError = true)]
        public static extern void* mmap(void* addr, nuint length, int prot, int flags, int fd, nint offset);
    }
}

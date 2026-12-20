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

    /// <summary>
    /// For an image of <see cref="FromContent"/> on Linux: the parts of the memory its file holds,
    /// whole host pages in ascending order. The rest is zeros, which a new memory takes from
    /// anonymous memory instead of the file. Null: the file holds the whole memory.
    /// </summary>
    private List<(ulong From, ulong To)>? _ranges;

    private MemoryImage(LinearMemory memory)
        : this(memory.Size, memory.MaxPages, memory.Is64, memory.Shared, memory.Guarded)
    {
    }

    private MemoryImage(ulong size, ulong maxPages, bool is64, bool shared, bool guarded)
    {
        Size = size;
        MaxPages = maxPages;
        Is64 = is64;
        Shared = shared;
        Guarded = guarded;
    }

    /// <summary>The most ranges an image of <see cref="FromContent"/> may hold apart: each is a
    /// mapping of its own in every memory made from it, and the mappings of a process are limited
    /// (Linux's vm.max_map_count, 65530 by default). 16 ranges are 33 mappings a memory.</summary>
    public const int MaxRanges = 16;

    /// <summary>
    /// An image of a memory of <paramref name="pages"/> pages whose contents the caller writes,
    /// such as a memory an instance saved earlier (to a file); the caller keeps the globals that go
    /// with it. <paramref name="write"/> writes the contents through the writer it is given; what
    /// it does not write reads as zeros.
    /// </summary>
    /// <remarks>
    /// On Linux the contents go to the image's memfd with <c>pwrite</c>, not through a mapping of
    /// it, so a write the system has no room for is an <see cref="IOException"/>, not a fault. A new
    /// memory maps the file only over the parts that were written (whole host pages) and takes the
    /// rest from anonymous memory, so the holes of the file never take memory of their own when an
    /// instance reads them. The smallest gaps between written parts are joined with zeros, up to a
    /// quarter of what was written; a memory still written in more than <see cref="MaxRanges"/>
    /// places apart is refused (<see cref="NotSupportedException"/>). Elsewhere the image is a copy
    /// in native memory, as for <see cref="Capture"/>.
    /// Write no further than the memories made from the image will be: what the image holds past
    /// a memory's size is not kept by a fork of it.
    /// </remarks>
    /// <param name="pages">The memory's size, in pages.</param>
    /// <param name="write">Writes the contents.</param>
    /// <param name="maxPages">The maximum of the memories made from the image; null for the largest the index type allows.</param>
    /// <param name="is64">Memories with 64-bit addresses (memory64).</param>
    /// <param name="shared">Shared memories (threads).</param>
    /// <param name="guarded">Guarded memories, as <see cref="LinearMemory"/>'s <c>guarded</c>.</param>
    public static MemoryImage FromContent(ulong pages, Action<MemoryImageWriter> write, ulong? maxPages = null, bool is64 = false, bool shared = false, bool guarded = false)
    {
        ArgumentNullException.ThrowIfNull(write);
        ulong limit = is64 ? LinearMemory.MaxPages64 : 65536;
        ulong max = Math.Min(maxPages ?? limit, limit);
        if (pages == 0 || pages > max) throw new ArgumentOutOfRangeException(nameof(pages));
        ulong size = pages * LinearMemory.PageSize;
        var image = new MemoryImage(size, max, is64, shared, guarded);
        try
        {
            if (OperatingSystem.IsLinux() && Environment.Is64BitProcess)
            {
                int fd = Linux.memfd_create("wasm2cs-image", Linux.MFD_CLOEXEC);
                if (fd < 0) throw new IOException($"cannot make the memory image (errno {Marshal.GetLastPInvokeError()})");
                image._fd = fd;
                if (Linux.ftruncate(fd, (long)size) != 0) throw new IOException("cannot size the memory image");
                var writer = new MemoryImageWriter(size, fd, null);
                write(writer);
                writer.Close();
                image._ranges = JoinGaps(fd, PageRanges(writer.Written, (ulong)Environment.SystemPageSize, size));
                if (image._ranges.Count > MaxRanges)
                    throw new NotSupportedException($"a memory image written in {image._ranges.Count} places apart, more than {MaxRanges}");
            }
            else
            {
                image._copy = (byte*)NativeMemory.AllocZeroed((nuint)size);
                var writer = new MemoryImageWriter(size, -1, image._copy);
                write(writer);
                writer.Close();
            }
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    /// <summary>The whole host pages that hold the parts written, within the memory, merged where
    /// they meet, in ascending order.</summary>
    internal static List<(ulong From, ulong To)> PageRanges(List<(ulong From, ulong To)> written, ulong page, ulong size)
    {
        var sorted = written.Where(r => r.To > r.From).OrderBy(r => r.From).ToList();
        ulong end = (size + page - 1) / page * page;
        var ranges = new List<(ulong From, ulong To)>();
        foreach (var (f, t) in sorted)
        {
            ulong from = f / page * page, to = Math.Min((t + page - 1) / page * page, end);
            if (ranges.Count > 0 && from <= ranges[^1].To)
            {
                ranges[^1] = (ranges[^1].From, Math.Max(ranges[^1].To, to));
                continue;
            }
            ranges.Add((from, to));
        }
        return ranges;
    }

    /// <summary>Writes zeros into the smallest gaps between <paramref name="ranges"/> until the
    /// zeros come to a quarter of what the ranges hold, and returns the ranges with those gaps
    /// joined: fewer mappings a memory, for zeros that take room in the file once.</summary>
    private static List<(ulong From, ulong To)> JoinGaps(int fd, List<(ulong From, ulong To)> ranges)
    {
        if (ranges.Count < 2) return ranges;
        ulong budget = 0;
        foreach (var (f, t) in ranges) budget += t - f;
        budget /= 4;
        ulong Gap(int i) => ranges[i + 1].From - ranges[i].To;
        var gaps = Enumerable.Range(0, ranges.Count - 1).OrderBy(Gap).ToList(); // stable
        var join = new bool[ranges.Count - 1];
        var buf = new byte[64 << 10];
        foreach (int i in gaps)
        {
            ulong n = Gap(i);
            if (n > budget) break;
            budget -= n;
            fixed (byte* z = buf)
            {
                for (ulong off = ranges[i].To; off < ranges[i + 1].From;)
                {
                    ulong chunk = Math.Min((ulong)buf.Length, ranges[i + 1].From - off);
                    if (!WriteAll(fd, z, chunk, off)) throw new IOException($"cannot write the memory image (errno {Marshal.GetLastPInvokeError()})");
                    off += chunk;
                }
            }
            join[i] = true;
        }
        var joined = new List<(ulong From, ulong To)> { ranges[0] };
        for (int i = 1; i < ranges.Count; i++)
        {
            if (join[i - 1]) joined[^1] = (joined[^1].From, ranges[i].To);
            else joined.Add(ranges[i]);
        }
        return joined;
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

    internal static bool WriteAll(int fd, byte* p, ulong length, ulong offset)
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
            memory.FromImage = _fd >= 0;
            if (_fd >= 0 && _ranges != null)
            {
                // Over the committed (anonymous, zero) pages: the image's file only where it holds
                // the contents, private to this memory.
                foreach (var (from, to) in _ranges)
                {
                    void* p = Linux.mmap(memory.Base + from, (nuint)(to - from), Linux.PROT_READ | Linux.PROT_WRITE, Linux.MAP_PRIVATE | Linux.MAP_FIXED, _fd, (nint)from);
                    if (p != memory.Base + from) throw new OutOfMemoryException("cannot map a part of the memory image");
                }
            }
            else if (_fd >= 0)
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

    internal static class Linux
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

/// <summary>
/// Writes the contents of a <see cref="MemoryImage.FromContent"/> image: valid only while the
/// callback that receives it runs. What is not written reads as zeros.
/// </summary>
public sealed unsafe class MemoryImageWriter
{
    private readonly int _fd;
    private byte* _copy;
    private bool _closed;

    internal MemoryImageWriter(ulong size, int fd, byte* copy)
    {
        Size = size;
        _fd = fd;
        _copy = copy;
    }

    /// <summary>The memory's size in bytes: nothing may be written past it.</summary>
    public ulong Size { get; }

    internal List<(ulong From, ulong To)> Written { get; } = [];

    /// <summary>Writes <paramref name="data"/> at <paramref name="offset"/> in the memory.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The bytes lie past the memory's end.</exception>
    /// <exception cref="IOException">The system has no room for them.</exception>
    public void Write(ulong offset, ReadOnlySpan<byte> data)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        if (offset > Size || (ulong)data.Length > Size - offset)
            throw new ArgumentOutOfRangeException(nameof(offset), $"{data.Length} bytes at {offset} are outside the memory image ({Size} bytes)");
        if (data.IsEmpty) return;
        fixed (byte* p = data)
        {
            if (_copy != null)
            {
                Buffer.MemoryCopy(p, _copy + offset, (ulong)data.Length, (ulong)data.Length);
            }
            else if (!MemoryImage.WriteAll(_fd, p, (ulong)data.Length, offset))
            {
                throw new IOException($"cannot write the memory image (errno {Marshal.GetLastPInvokeError()})");
            }
        }
        Written.Add((offset, offset + (ulong)data.Length));
    }

    /// <summary>Writes all of <paramref name="source"/>, from its position on, at <paramref name="offset"/>.</summary>
    public void Write(ulong offset, Stream source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var buf = new byte[1 << 20];
        int n;
        while ((n = source.Read(buf, 0, buf.Length)) > 0)
        {
            Write(offset, buf.AsSpan(0, n));
            offset += (ulong)n;
        }
    }

    internal void Close()
    {
        _closed = true;
        _copy = null;
    }
}

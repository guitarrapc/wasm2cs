using System.Runtime.InteropServices;

namespace Wasm2Cs.Runtime;

/// <summary>
/// A WebAssembly linear memory. Its address never changes: the memory's largest size is reserved
/// up front and pages are committed as the memory grows, so generated code may keep the base
/// pointer for the life of the instance.
/// </summary>
/// <remarks>
/// With <see cref="Guarded"/> the memory sits at the start of a reservation of 4 GiB (whatever its
/// maximum) plus a guard of 4 GiB and a page, all inaccessible past the committed size, so that any
/// 32-bit address plus a 32-bit offset plus the access's width lands inside the reservation; an access past
/// the committed size then faults in hardware instead of needing a check per access. Where
/// <see cref="GuardTraps.Available"/> the fault becomes a <see cref="WasmTrap"/> at the export
/// the host called; elsewhere it ends the process. Bounds-checked code uses <see cref="Size"/>
/// instead.
/// </remarks>
public sealed unsafe class LinearMemory : IDisposable
{
    public const ulong PageSize = 65536;
    /// <summary>
    /// The guard after the 4 GiB a 32-bit address reaches: a u32 offset plus the widest access
    /// (16 bytes), rounded up to a page.
    /// </summary>
    private const ulong GuardSize = (4UL << 30) + PageSize;

    /// <summary>The address space every guarded memory reserves, whatever its maximum: a u32
    /// address plus a u32 offset plus the access's width stays inside it.</summary>
    internal const ulong GuardedReservation = (4UL << 30) + GuardSize;

    private readonly object _growLock = new();
    private byte* _base;
    private ulong _reserved;
    private ulong _size;

    /// <summary>The first byte of the memory.</summary>
    public byte* Base => _base;

    /// <summary>The current size in bytes.</summary>
    public ulong Size => Volatile.Read(ref _size);

    public ulong Pages => Size / PageSize;
    public ulong MaxPages { get; }
    public bool Shared { get; }

    /// <summary>
    /// Waits and notifies on this shared memory go to this scheduler instead of the host's threads
    /// (null: they block the calling thread, as by default). Set it before any code waits.
    /// </summary>
    public IThreadScheduler? Scheduler { get; set; }
    public bool Guarded { get; }

    /// <summary>Whether the memory uses 64-bit addresses (memory64).</summary>
    public bool Is64 { get; }

    /// <summary>The most pages a 64-bit memory can have: 2^48.</summary>
    public const ulong MaxPages64 = 1UL << 48;

    /// <summary>Address space a 64-bit memory reserves when not told otherwise: 64 GiB.</summary>
    public const ulong DefaultReserve64Pages = 1UL << 20;

    /// <param name="initialPages">Pages committed at once.</param>
    /// <param name="maxPages">Largest size, in pages; null for 65536 (4 GiB).</param>
    /// <param name="reservePages">
    /// Pages of address space to reserve (no larger than <paramref name="maxPages"/>); growth past it fails.
    /// Null reserves the whole <paramref name="maxPages"/>.
    /// </param>
    /// <param name="guarded">
    /// Reserve a guard after the memory (see remarks). A 64-bit memory is guarded past its
    /// reservation (<see cref="Limit"/>): the code compares an address with the limit, and the
    /// guard covers the offset and width.
    /// </param>
    /// <param name="is64">
    /// A memory64 memory, addressed with 64-bit addresses: up to 2^48 pages. Without
    /// <paramref name="reservePages"/> it reserves no more than <see cref="DefaultReserve64Pages"/>.
    /// </param>
    public LinearMemory(ulong initialPages, ulong? maxPages = null, ulong? reservePages = null, bool guarded = false, bool shared = false, bool is64 = false)
    {
        if (guarded && !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("a guarded memory needs a 64-bit process: translate the module with --bounds-checks");
        ulong limit = is64 ? MaxPages64 : 65536;
        ulong max = Math.Min(maxPages ?? limit, limit);
        if (initialPages > max) throw new ArgumentOutOfRangeException(nameof(initialPages));
        MaxPages = max;
        Shared = shared;
        Guarded = guarded;
        Is64 = is64;
        ulong reserve = Math.Max(Math.Min(reservePages ?? (is64 ? Math.Min(max, DefaultReserve64Pages) : max), max), initialPages) * PageSize;
        _reserved = reserve;
        // A guarded memory reserves the whole 32-bit range and the guard even when its maximum is
        // smaller: generated code does not check addresses against the maximum.
        ulong total = !guarded ? reserve : is64 ? reserve + GuardSize : GuardedReservation;
        if (total == 0) total = PageSize;
        _base = (byte*)Native.Reserve(total);
        if (_base == null) throw new OutOfMemoryException($"cannot reserve {total} bytes of address space for linear memory");
        _total = total;
        if (guarded) _guardSlot = GuardTraps.Register(_base, total);
        if (initialPages > 0)
        {
            if (!Native.Commit(_base, initialPages * PageSize))
                throw new OutOfMemoryException("cannot commit linear memory");
        }
        _size = initialPages * PageSize;
    }

    private readonly ulong _total;

    /// <summary>
    /// The bytes of address space the memory may grow into: it never grows past them. A guarded
    /// 64-bit memory's code traps on an address at or past this, and the guard after it covers an
    /// access's offset and width.
    /// </summary>
    public ulong Limit => _reserved;

    /// <summary>The guard after a guarded 64-bit memory's <see cref="Limit"/>: an access whose
    /// offset plus width is at most this needs one compare of its address.</summary>
    public const ulong Guard64 = GuardSize;
    private int _guardSlot = -1;

    /// <summary>Grows the memory by <paramref name="deltaPages"/>; returns the old size in pages, or -1.</summary>
    public long Grow(ulong deltaPages)
    {
        lock (_growLock)
        {
            ulong oldPages = _size / PageSize;
            if (deltaPages == 0) return (long)oldPages;
            if (deltaPages > MaxPages - oldPages) return -1;
            ulong newSize = (oldPages + deltaPages) * PageSize;
            if (newSize > _reserved) return -1;
            if (!Native.Commit(_base + _size, newSize - _size)) return -1;
            Volatile.Write(ref _size, newSize);
            return (long)oldPages;
        }
    }

    /// <summary>
    /// A new memory with this one's contents, index type, sharing and guard: copy-on-write on
    /// Linux (see <see cref="MemoryImage"/>), a copy elsewhere. Later writes to either memory do
    /// not reach the other. Nothing may write this memory meanwhile.
    /// </summary>
    public LinearMemory Fork(ulong? reservePages = null)
    {
        using var image = MemoryImage.Capture(this);
        return image.NewMemory(MaxPages, reservePages ?? (_reserved / PageSize));
    }

    /// <summary>
    /// Whether the memory was mapped from a <see cref="MemoryImage"/>: pages given back to the
    /// operating system read the image's contents again, not zeros.
    /// </summary>
    internal bool FromImage { get; set; }

    /// <summary>The least zero fill that <see cref="Zero"/> gives back to the operating system
    /// instead of writing: below it the system call and the faults that bring the pages back cost
    /// more than the writes they save.</summary>
    internal const ulong FreshPagesMin = 1UL << 20;

    /// <summary>
    /// Writes zeros over [<paramref name="addr"/>, <paramref name="addr"/> + <paramref name="length"/>),
    /// a range the caller checked. Writing a zero still gives a page memory of its own, so a large
    /// fill (<see cref="FreshPagesMin"/> or more) over a private memory the runtime mapped
    /// anonymously gives the whole pages it spans back instead: they read as zeros and take no
    /// memory until the guest touches them again (a start function that zeroes a large bss then
    /// costs nothing). Only the partial pages at either end are written. A shared memory is always
    /// written (the other threads use its pages meanwhile), and so is one mapped from an image.
    /// </summary>
    internal void Zero(ulong addr, ulong length)
    {
        byte* p = _base + addr;
        if (length >= FreshPagesMin && !Shared && !FromImage && Native.ZeroPages(p, length, out ulong lo, out ulong hi))
        {
            Clear(p, lo);
            Clear(p + hi, length - hi);
            return;
        }
        Clear(p, length);
    }

    /// <summary>
    /// NativeMemory.Clear, with the first byte written first. .NET's clear reads its first byte
    /// before it writes (a null check), and on Linux a read of an untouched page in a transparent
    /// huge page region maps the shared huge zero page: the writes that follow then split it into
    /// 4 KiB pages for good. Written first, the page fault gives the range a huge page of its own.
    /// </summary>
    internal static void Clear(byte* p, ulong length)
    {
        if (length == 0) return;
        Volatile.Write(ref *p, (byte)0);
        NativeMemory.Clear(p, (nuint)length);
    }

    /// <summary>NativeMemory.Fill, with the first byte written first (see <see cref="Clear"/>).</summary>
    internal static void Fill(byte* p, ulong length, byte value)
    {
        if (length == 0) return;
        Volatile.Write(ref *p, value);
        NativeMemory.Fill(p, (nuint)length, value);
    }

    /// <summary>The memory as a span; valid until the memory grows.</summary>
    public Span<byte> Span => new(_base, checked((int)Math.Min(Size, int.MaxValue)));

    public Span<byte> Slice(ulong addr, int length)
    {
        Check(addr, (ulong)length);
        return new Span<byte>(_base + addr, length);
    }

    public void Check(ulong addr, ulong length)
    {
        if (!TryCheck(addr, length)) throw new WasmTrap(WasmTrap.MemoryOutOfBounds);
    }

    /// <summary>Whether [addr, addr+length) lies inside the memory.</summary>
    public bool TryCheck(ulong addr, ulong length)
    {
        ulong size = Size;
        return addr <= size && length <= size - addr;
    }

    /// <summary>
    /// Gives the host pages that lie wholly in [<paramref name="addr"/>, <paramref name="addr"/> +
    /// <paramref name="length"/>) back to the operating system: they read as zeros afterwards and
    /// take physical memory again only once written. For memory whose contents nothing reads (a
    /// guest's free pages); a host page that the range covers only in part is left as it is.
    /// Returns the bytes given back. On Linux this is madvise(MADV_DONTNEED), and pages of a memory
    /// made from a <see cref="MemoryImage"/> read the image's contents again instead of zeros.
    /// </summary>
    public ulong Discard(ulong addr, ulong length)
    {
        if (_base == null) throw new ObjectDisposedException(nameof(LinearMemory));
        ulong size = Size;
        if (addr >= size) return 0;
        ulong end = Math.Min(size, addr + Math.Min(length, size - addr));
        ulong page = (ulong)Environment.SystemPageSize;
        ulong start = (addr + page - 1) / page * page;
        end = end / page * page;
        if (end <= start) return 0;
        Native.Discard(_base + start, end - start);
        return end - start;
    }

    public void Dispose()
    {
        if (_base != null)
        {
            GuardTraps.Unregister(_guardSlot);
            _guardSlot = -1;
            Native.Release(_base, _total);
            _base = null;
            _size = 0;
        }
        GC.SuppressFinalize(this);
    }

    ~LinearMemory() => Dispose();

    private static class Native
    {
        private const int PROT_NONE = 0, PROT_READ = 1, PROT_WRITE = 2;
        private const int MAP_PRIVATE = 0x02;
        private static readonly int MAP_ANONYMOUS = OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD() ? 0x1000 : 0x20;
        private static readonly int MAP_NORESERVE = OperatingSystem.IsLinux() ? 0x4000 : 0;
        private const uint MEM_COMMIT = 0x1000, MEM_RESERVE = 0x2000, MEM_RELEASE = 0x8000;
        private const uint PAGE_NOACCESS = 0x01, PAGE_READWRITE = 0x04;

        public static void* Reserve(ulong size)
        {
            // On a 32-bit host the cast below would drop the high bits and reserve too little.
            if (size > nuint.MaxValue) return null;
            if (OperatingSystem.IsWindows())
                return VirtualAlloc(null, (nuint)size, MEM_RESERVE, PAGE_NOACCESS);
            void* p = mmap(null, (nuint)size, PROT_NONE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0);
            return p == (void*)-1 ? null : p;
        }

        public static bool Commit(byte* p, ulong size)
        {
            if (size == 0) return true;
            if (OperatingSystem.IsWindows())
                return VirtualAlloc(p, (nuint)size, MEM_COMMIT, PAGE_READWRITE) != null;
            return mprotect(p, (nuint)size, PROT_READ | PROT_WRITE) == 0;
        }

        public static void Release(byte* p, ulong size)
        {
            if (OperatingSystem.IsWindows()) VirtualFree(p, 0, MEM_RELEASE);
            else munmap(p, (nuint)size);
        }

        public static void Discard(byte* p, ulong size)
        {
            if (OperatingSystem.IsWindows())
            {
                // Decommitted and committed again: zero pages, backed only once touched.
                const uint MEM_DECOMMIT = 0x4000;
                if (VirtualFree(p, (nuint)size, MEM_DECOMMIT) == 0 || VirtualAlloc(p, (nuint)size, MEM_COMMIT, PAGE_READWRITE) == null)
                    throw new OutOfMemoryException("cannot recommit discarded linear memory");
            }
            else if (OperatingSystem.IsLinux())
            {
                const int MADV_DONTNEED = 4;
                madvise(p, (nuint)size, MADV_DONTNEED);
            }
            else
            {
                // macOS's MADV_DONTNEED and MADV_FREE keep the contents: map fresh zero pages over the range instead.
                const int MAP_FIXED = 0x10;
                if (mmap(p, (nuint)size, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED, -1, 0) == (void*)-1)
                    throw new OutOfMemoryException("cannot map over discarded linear memory");
            }
        }

        /// <summary>
        /// Replaces the whole host pages of [p, p + length) with fresh zero pages; [lo, hi) is the
        /// part it replaced, relative to p. False, with nothing changed, when the range spans no
        /// whole page, the platform has no such call here or it fails. Linux: madvise(MADV_DONTNEED),
        /// which zeroes private anonymous memory and changes nothing when it fails. macOS: its
        /// MADV_DONTNEED keeps the contents, so fresh pages are mapped over them (MAP_FIXED), which
        /// leaves the old ones in place when it fails.
        /// </summary>
        public static bool ZeroPages(byte* p, ulong length, out ulong lo, out ulong hi)
        {
            lo = hi = 0;
            if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return false;
            ulong page = (ulong)Environment.SystemPageSize;
            ulong start = (ulong)p;
            lo = (start + page - 1) / page * page - start;
            hi = (start + length) / page * page - start;
            if (hi <= lo) { lo = hi = 0; return false; }
            bool ok;
            if (OperatingSystem.IsLinux())
            {
                const int MADV_DONTNEED = 4;
                ok = madvise(p + lo, (nuint)(hi - lo), MADV_DONTNEED) == 0;
            }
            else
            {
                const int MAP_FIXED = 0x10;
                ok = mmap(p + lo, (nuint)(hi - lo), PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED, -1, 0) != (void*)-1;
            }
            if (!ok) lo = hi = 0;
            return ok;
        }

        [DllImport("libc", SetLastError = true)]
        private static extern int madvise(void* addr, nuint length, int advice);

        [DllImport("libc", SetLastError = true)]
        private static extern void* mmap(void* addr, nuint length, int prot, int flags, int fd, nint offset);

        [DllImport("libc", SetLastError = true)]
        private static extern int mprotect(void* addr, nuint length, int prot);

        [DllImport("libc", SetLastError = true)]
        private static extern int munmap(void* addr, nuint length);

        [DllImport("kernel32", SetLastError = true)]
        private static extern void* VirtualAlloc(void* addr, nuint size, uint type, uint protect);

        [DllImport("kernel32", SetLastError = true)]
        private static extern int VirtualFree(void* addr, nuint size, uint type);
    }
}

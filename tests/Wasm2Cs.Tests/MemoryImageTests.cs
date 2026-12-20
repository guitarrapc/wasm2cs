using Wasm2Cs.Runtime;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>Copy-on-write images of linear memory, and forks.</summary>
public sealed unsafe class MemoryImageTests
{
    [Fact]
    public void NewMemoriesStartWithTheImageAndWritePrivately()
    {
        using var source = new LinearMemory(3, 10, guarded: GuardTraps.Available);
        source.Base[0] = 1;
        source.Base[LinearMemory.PageSize * 2 + 5] = 2; // page 1 stays all zeros
        using var image = MemoryImage.Capture(source);
        Assert.Equal(OperatingSystem.IsLinux(), image.CopyOnWrite);
        Assert.Equal(3UL, image.Pages);
        source.Base[0] = 99; // after the capture: not in the image

        using var a = image.NewMemory();
        using var b = image.NewMemory();
        Assert.Equal(3UL, a.Pages);
        Assert.Equal(10UL, a.MaxPages);
        Assert.Equal(source.Guarded, a.Guarded);
        Assert.Equal(1, a.Base[0]);
        Assert.Equal(2, a.Base[LinearMemory.PageSize * 2 + 5]);
        Assert.Equal(0, a.Base[LinearMemory.PageSize + 7]);

        a.Base[0] = 7;
        a.Base[LinearMemory.PageSize + 7] = 8;
        Assert.Equal(1, b.Base[0]);
        Assert.Equal(0, b.Base[LinearMemory.PageSize + 7]);
        Assert.Equal(99, source.Base[0]);

        // Growing past the image commits fresh pages.
        Assert.Equal(3L, a.Grow(2));
        Assert.Equal(0, a.Base[LinearMemory.PageSize * 4 + 1]);
        a.Base[LinearMemory.PageSize * 4 + 1] = 3;
        Assert.Equal(3, a.Base[LinearMemory.PageSize * 4 + 1]);
    }

    [Fact]
    public void MemoriesOutliveTheirImage()
    {
        using var source = new LinearMemory(1);
        source.Base[10] = 42;
        LinearMemory m;
        using (var image = MemoryImage.Capture(source)) m = image.NewMemory();
        using (m)
        {
            Assert.Equal(42, m.Base[10]);
            m.Base[10] = 43;
            Assert.Equal(43, m.Base[10]);
        }
    }

    [Fact]
    public void ForkCopiesAndThenDiverges()
    {
        using var parent = new LinearMemory(2, 4, guarded: GuardTraps.Available);
        parent.Base[100] = 5;
        using var child = parent.Fork();
        using var grandchild = child.Fork();
        Assert.Equal(5, child.Base[100]);
        child.Base[100] = 6;
        parent.Base[100] = 7;
        Assert.Equal(5, grandchild.Base[100]);
        Assert.Equal(6, child.Base[100]);
        Assert.Equal(7, parent.Base[100]);
        Assert.Equal(parent.Limit, child.Limit);
    }

    [Fact]
    public void Memory64AndEmptyMemories()
    {
        using var m64 = new LinearMemory(1, 8, guarded: GuardTraps.Available, is64: true);
        m64.Base[3] = 9;
        using var f64 = m64.Fork();
        Assert.True(f64.Is64);
        Assert.Equal(9, f64.Base[3]);

        using var empty = new LinearMemory(0, 2);
        using var fe = empty.Fork();
        Assert.Equal(0UL, fe.Size);
        Assert.Equal(0L, fe.Grow(1));
    }

    [Fact]
    public void AnAccessPastAForkTraps()
    {
        if (!GuardTraps.Available) return;
        using var parent = new LinearMemory(1, 2, guarded: true);
        using var child = parent.Fork();
        // The guard is registered for the fork's reservation: a fault there is a trap, not a crash.
        Assert.True(child.Guarded);
        Assert.Throws<NullReferenceException>(() => child.Base[LinearMemory.PageSize + 1] = 1);
        Assert.True(GuardTraps.Take());
    }

    [Fact]
    public void AnImageOfContentTheCallerWrites()
    {
        using var image = MemoryImage.FromContent(40, w =>
        {
            w.Write(10, "abc"u8);
            w.Write(LinearMemory.PageSize * 20 + 3, new MemoryStream([1, 2, 3, 4]));
            w.Write(LinearMemory.PageSize * 40 - 1, [7]);
            Assert.Throws<ArgumentOutOfRangeException>(() => w.Write(LinearMemory.PageSize * 40 - 1, [1, 2]));
        }, maxPages: 64, guarded: GuardTraps.Available);
        Assert.Equal(40UL, image.Pages);
        Assert.Equal(64UL, image.MaxPages);
        using var a = image.NewMemory();
        using var b = image.NewMemory();
        Assert.Equal(40UL, a.Pages);
        Assert.Equal((byte)'b', a.Base[11]);
        Assert.Equal(3, a.Base[LinearMemory.PageSize * 20 + 5]);
        Assert.Equal(7, a.Base[LinearMemory.PageSize * 40 - 1]);
        Assert.Equal(0, a.Base[LinearMemory.PageSize * 10]);
        Assert.Equal(0, a.Base[0]);
        // Private to each memory, written parts and zeros alike.
        a.Base[11] = 0;
        a.Base[LinearMemory.PageSize * 10] = 5;
        Assert.Equal((byte)'b', b.Base[11]);
        Assert.Equal(0, b.Base[LinearMemory.PageSize * 10]);
        // A fork keeps all of it.
        using var f = a.Fork();
        Assert.Equal(5, f.Base[LinearMemory.PageSize * 10]);
        Assert.Equal(3, f.Base[LinearMemory.PageSize * 20 + 5]);
        Assert.Equal(1L * 40, f.Grow(1));
    }

    [Fact]
    public void AnImageWrittenInTooManyPlacesIsRefused()
    {
        if (!OperatingSystem.IsLinux()) return; // elsewhere the image is a copy, with no mappings
        // 17 single bytes 16 pages apart: the gaps are far larger than a quarter of what was written.
        Assert.Throws<NotSupportedException>(() => MemoryImage.FromContent(17 * 16, w =>
        {
            for (ulong i = 0; i < 17; i++) w.Write(i * 16 * LinearMemory.PageSize, [1]);
        }));
        // The same number of places close together are joined.
        using var image = MemoryImage.FromContent(1, w =>
        {
            for (ulong i = 0; i < 17; i++) w.Write(i * 3000, [(byte)(i + 1)]);
        });
        using var m = image.NewMemory();
        for (ulong i = 0; i < 17; i++) Assert.Equal((byte)(i + 1), m.Base[i * 3000]);
    }
}

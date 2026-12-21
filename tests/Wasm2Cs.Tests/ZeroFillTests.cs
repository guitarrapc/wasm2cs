using Wasm2Cs.Runtime;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>
/// memory.fill with zero: a large fill over a private memory gives its whole pages back instead of
/// writing them; the result is the same zeros either way.
/// </summary>
public sealed unsafe class ZeroFillTests
{
    private const ulong Page = LinearMemory.PageSize;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ALargeZeroFillZeroesExactlyTheRange(bool shared, bool fromImage)
    {
        using var source = new LinearMemory(48, 48, shared: shared);
        new Span<byte>(source.Base, (int)source.Size).Fill(0x5a);
        using var image = fromImage ? MemoryImage.Capture(source) : null;
        using var forked = image?.NewMemory();
        var mem = forked ?? source;
        // Unaligned at both ends, 2 MiB and some.
        ulong dst = 12345, n = (2UL << 20) + 777;
        W.Fill(mem, dst, 0, n);
        var all = new ReadOnlySpan<byte>(mem.Base, (int)mem.Size);
        Assert.Equal(-1, all[..(int)dst].IndexOfAnyExcept((byte)0x5a));
        Assert.Equal(-1, all.Slice((int)dst, (int)n).IndexOfAnyExcept((byte)0));
        Assert.Equal(-1, all[(int)(dst + n)..].IndexOfAnyExcept((byte)0x5a));
        // The zeroed pages are memory as before.
        mem.Base[dst + Page * 4] = 9;
        Assert.Equal(9, mem.Base[dst + Page * 4]);
    }

    [Fact]
    public void SmallAndNonZeroFillsAreWritten()
    {
        using var mem = new LinearMemory(2);
        W.Fill(mem, 3, 0x41, 100);
        Assert.Equal(0x41, mem.Base[3]);
        Assert.Equal(0x41, mem.Base[102]);
        Assert.Equal(0, mem.Base[103]);
        W.Fill(mem, 3, 0x100, 10); // the value's low byte
        Assert.Equal(0, mem.Base[3]);
        Assert.Throws<WasmTrap>(() => W.Fill(mem, 2 * Page - 1, 0, 2));
    }

    [Fact]
    public void AnEmptyFillAtTheEndTouchesNothing()
    {
        // Nothing is mapped past the memory (no guard): an empty fill there must not write a byte.
        using var mem = new LinearMemory(1, 1);
        W.Fill(mem, mem.Size, 0, 0);
        W.Fill(mem, mem.Size, 0x41, 0);
        Assert.Equal(0, mem.Base[mem.Size - 1]);
    }
}

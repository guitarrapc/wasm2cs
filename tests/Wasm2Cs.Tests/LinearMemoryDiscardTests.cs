using Wasm2Cs.Runtime;
using Xunit;

namespace Wasm2Cs.Tests;

public sealed unsafe class LinearMemoryDiscardTests
{
    [Fact]
    public void DiscardedPagesReadZeroAndStayUsable()
    {
        using var mem = new LinearMemory(2, 4);
        ulong page = (ulong)Environment.SystemPageSize;
        new Span<byte>(mem.Base, (int)mem.Size).Fill(0xAB);
        // From the middle of the first host page to the middle of the fourth: the second and third go.
        ulong given = mem.Discard(page / 2, page * 3);
        Assert.Equal(page * 2, given);
        Assert.Equal(0xAB, mem.Base[page - 1]);
        Assert.Equal(0, mem.Base[page]);
        Assert.Equal(0, mem.Base[page * 3 - 1]);
        Assert.Equal(0xAB, mem.Base[page * 3]);
        mem.Base[page + 7] = 42;
        Assert.Equal(42, mem.Base[page + 7]);
    }

    [Fact]
    public void DiscardStopsAtTheMemorysSize()
    {
        using var mem = new LinearMemory(1, 4);
        Assert.Equal(0UL, mem.Discard(mem.Size, 1 << 20));
        Assert.Equal(mem.Size, mem.Discard(0, ulong.MaxValue));
        Assert.Equal(0UL, mem.Discard(0, 100));
    }
}

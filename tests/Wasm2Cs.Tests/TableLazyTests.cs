using Wasm2Cs.Runtime;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>Table.InitLazy: an active element segment whose references are made on first use.</summary>
public sealed class TableLazyTests
{
    private static readonly int TypeA = TypeRegistry.Get("i_i"), TypeB = TypeRegistry.Get("l_l");

    private sealed class Module
    {
        public readonly List<int> Made = [];
        private readonly Dictionary<int, FuncRef> _refs = [];
        public FuncRef Ref(int fn)
        {
            if (_refs.TryGetValue(fn, out var r)) return r;
            Made.Add(fn);
            return _refs[fn] = new FuncRef(100 + fn, this, fn == 7 ? TypeB : TypeA, "f" + fn);
        }
    }

    [Fact]
    public void ReferencesAreMadeWhenCalledOrRead()
    {
        var m = new Module();
        var t = new Table(8, 16);
        t.InitLazy(2, [5, -1, 6, 7], m.Ref);
        Assert.Empty(m.Made);
        Assert.Equal(105, t.Callee(2, TypeA).Fn);
        Assert.Equal([5], m.Made);
        // The same reference again, not a new one.
        Assert.Same(t.Get(2), m.Ref(5));
        Assert.Equal("f6", ((FuncRef)t.Get(4)!).Name);
        Assert.Null(t.Get(3));
        Assert.Equal([5, 6], m.Made);
        // A pending entry of another type traps as a made one does.
        Assert.Throws<WasmTrap>(() => t.Callee(5, TypeA));
        Assert.Equal(107, t.Callee(5, TypeB).Fn);
        Assert.Throws<WasmTrap>(() => t.Callee(3, TypeA));
        Assert.Throws<WasmTrap>(() => t.Callee(0, TypeA));
    }

    [Fact]
    public void WritesReplacePendingEntries()
    {
        var m = new Module();
        var t = new Table(8, 16);
        t.InitLazy(0, [1, 2, 3, 4], m.Ref);
        var other = new FuncRef(999, m, TypeA, "other");
        t.Set(0, other);
        t.Fill(1, null, 1);
        Assert.Same(other, t.Get(0));
        Assert.Null(t.Get(1));
        // A copy takes the source's references, made for it.
        Table.Copy(t, 4, t, 2, 2);
        Assert.Equal(103, t.Callee(4, TypeA).Fn);
        Assert.Equal(104, t.Callee(5, TypeA).Fn);
        Assert.Equal(103, t.Callee(2, TypeA).Fn);
        Assert.DoesNotContain(1, m.Made);
        Assert.DoesNotContain(2, m.Made);
        // Grown entries are not pending.
        Assert.Equal(8, t.Grow(2, null));
        Assert.Null(t.Get(9));
    }

    [Fact]
    public void ASegmentOutsideTheTableTraps()
    {
        var t = new Table(4, 4);
        Assert.Throws<WasmTrap>(() => t.InitLazy(2, [1, 2, 3], new Module().Ref));
    }
}

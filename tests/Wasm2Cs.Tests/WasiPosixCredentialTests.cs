using System.Buffers.Binary;
using Wasm2Cs.Runtime;
using Wasm2Cs.Wasi;
using Xunit;

namespace Wasm2Cs.Tests;

/// <summary>Credential and nice-value changes of the POSIX extension (<c>proc_setids</c>, <c>proc_setgroups</c>, <c>proc_priority</c>).</summary>
public sealed unsafe class WasiPosixCredentialTests : IDisposable
{
    private readonly LinearMemory _mem = new(1);

    public void Dispose() => _mem.Dispose();

    private static int Neg(WasiErrno e) => -(int)e;
    private Span<byte> Mem(int addr, int len) => new(_mem.Base + addr, len);
    private uint U32(int addr) => BinaryPrimitives.ReadUInt32LittleEndian(Mem(addr, 4));

    /// <summary>uid, euid, gid, egid as <c>proc_ids</c> reports them.</summary>
    private uint[] Ids(WasiPreview1 w)
    {
        Assert.Equal(0, w.proc_ids(_mem, 0));
        return [U32(8), U32(12), U32(16), U32(20)];
    }

    private sealed class Recorder(WasiErrno answer = WasiErrno.Success) : IWasiProcessChanges
    {
        public List<object> Calls { get; } = [];
        public WasiErrno SetIds(WasiIdChange change) { Calls.Add(change); return answer; }
        public WasiErrno SetGroups(IReadOnlyList<uint> groups) { Calls.Add(groups.ToArray()); return answer; }
        public WasiErrno SetPriority(int which, int who, int prio) { Calls.Add((which, who, prio)); return answer; }
    }

    [Fact]
    public void WithoutProcessChangesTheCallsAreNotProvided()
    {
        using var w = new WasiPreview1();
        Assert.Equal(Neg(WasiErrno.NoSys), w.proc_setids(_mem, (int)WasiIdCall.Setuid, 0, 0, 0));
        Assert.Equal(Neg(WasiErrno.NoSys), w.proc_setgroups(_mem, 100, 0));
        Assert.Equal(Neg(WasiErrno.NoSys), w.proc_priority(_mem, 0, 0, 1, 5, 200));
        Assert.Equal(0, w.proc_priority(_mem, 0, 0, 0, 0, 200));
        Assert.Equal(0u, U32(200));
        Assert.Equal(Neg(WasiErrno.Inval), w.proc_setids(_mem, 8, 0, 0, 0));
    }

    [Fact]
    public void RootChangesIdsAndTheHostIsAsked()
    {
        var rec = new Recorder();
        using var w = new WasiPreview1(new WasiConfig { ProcessChanges = rec });
        Assert.Equal(0, w.proc_setids(_mem, (int)WasiIdCall.Setresgid, 100, 100, 100));
        Assert.Equal(0, w.proc_setids(_mem, (int)WasiIdCall.Setreuid, 1000, 1000, 7));
        Assert.Equal([1000u, 1000u, 100u, 100u], Ids(w));
        Assert.Equal(new WasiIdChange(WasiIdCall.Setreuid, 1000, 1000, -1), rec.Calls[1]);
        // Unprivileged now: back to root is refused, and the saved id is 1000 too.
        Assert.Equal(Neg(WasiErrno.Perm), w.proc_setids(_mem, (int)WasiIdCall.Setuid, 0, 0, 0));
        Assert.Equal(Neg(WasiErrno.Perm), w.proc_setgroups(_mem, 100, 0));
        Assert.Equal(2, rec.Calls.Count);
    }

    [Fact]
    public void SeteuidKeepsTheSavedIdToReturnTo()
    {
        using var w = new WasiPreview1(new WasiConfig { ProcessChanges = WasiProcessChanges.GuestOnly });
        Assert.Equal(0, w.proc_setids(_mem, (int)WasiIdCall.Setresuid, 1000, 0, 0));
        Assert.Equal(0, w.proc_setids(_mem, (int)WasiIdCall.Seteuid, 1000, 0, 0));
        Assert.Equal([1000u, 1000u, 0u, 0u], Ids(w));
        Assert.Equal(Neg(WasiErrno.Perm), w.proc_setids(_mem, (int)WasiIdCall.Seteuid, 5, 0, 0));
        Assert.Equal(0, w.proc_setids(_mem, (int)WasiIdCall.Seteuid, 0, 0, 0)); // the saved id
        Assert.Equal([1000u, 0u, 0u, 0u], Ids(w));
        Assert.Equal(Neg(WasiErrno.Inval), w.proc_setids(_mem, (int)WasiIdCall.Setuid, -1, 0, 0));
    }

    [Fact]
    public void ARefusalOfTheHostLeavesTheIds()
    {
        var rec = new Recorder(WasiErrno.Perm);
        using var w = new WasiPreview1(new WasiConfig { ProcessChanges = rec, Identity = new WasiIdentity(Uid: 0) { Groups = [1] } });
        Assert.Equal(Neg(WasiErrno.Perm), w.proc_setids(_mem, (int)WasiIdCall.Setuid, 1000, 0, 0));
        Assert.Equal([0u, 0u, 0u, 0u], Ids(w));
        BinaryPrimitives.WriteUInt32LittleEndian(Mem(100, 4), 5);
        Assert.Equal(Neg(WasiErrno.Perm), w.proc_setgroups(_mem, 100, 1));
        Assert.Equal(0, w.proc_groups(_mem, 300, 4, 200));
        Assert.Equal(1u, U32(200));
        Assert.Equal(1u, U32(300));
    }

    [Fact]
    public void SetgroupsReplacesTheGroups()
    {
        var rec = new Recorder();
        using var w = new WasiPreview1(new WasiConfig { ProcessChanges = rec });
        BinaryPrimitives.WriteUInt32LittleEndian(Mem(100, 4), 27);
        BinaryPrimitives.WriteUInt32LittleEndian(Mem(104, 4), 100);
        Assert.Equal(0, w.proc_setgroups(_mem, 100, 2));
        Assert.Equal(new uint[] { 27, 100 }, rec.Calls[0]);
        Assert.Equal(0, w.proc_groups(_mem, 300, 4, 200));
        Assert.Equal(2u, U32(200));
        Assert.Equal(100u, U32(304));
        Assert.Equal(Neg(WasiErrno.Inval), w.proc_setgroups(_mem, 100, -1));
    }

    [Fact]
    public void NiceValue()
    {
        var rec = new Recorder();
        using var w = new WasiPreview1(new WasiConfig { ProcessChanges = rec, Identity = new WasiIdentity(Pid: 9, Uid: 1000) });
        Assert.Equal(0, w.proc_priority(_mem, 0, 0, 1, 40, 200));
        Assert.Equal(19u, U32(200));
        Assert.Equal((0, 0, 19), rec.Calls[0]);
        Assert.Equal(Neg(WasiErrno.Acces), w.proc_priority(_mem, 0, 9, 1, 5, 200)); // lower needs root
        Assert.Equal(0, w.proc_priority(_mem, 0, 9, 0, 0, 200));
        Assert.Equal(19u, U32(200));
    }
}

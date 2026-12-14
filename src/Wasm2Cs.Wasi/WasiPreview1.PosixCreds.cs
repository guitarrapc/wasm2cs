using System.Buffers.Binary;
using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

// Credentials and the nice value: the guest's user and group ids (real, effective, saved), its
// supplementary groups and its nice value start as WasiConfig.Identity's (nice 0) and are kept by
// the instance. A change (proc_setids, proc_setgroups, a set of proc_priority) is decided by
// Linux's rules for an unprivileged and a privileged (effective uid 0) process, then handed to
// WasiConfig.ProcessChanges, and kept only when that succeeds. Without one the change is ENOSYS.
// A forked instance keeps the changes to itself and does not reach the ProcessChanges.
public partial class WasiPreview1
{
    private readonly object _credLock = new();
    /// <summary>ruid, euid, suid, rgid, egid, sgid; null until first read.</summary>
    private int[]? _ids;
    private uint[]? _groups;
    private int _nice;
    private bool _forked;

    private const int NGroupsMax = 65536;

    /// <summary>The ids now in effect (read under <see cref="_credLock"/>).</summary>
    private int[] IdsLocked()
    {
        if (_ids == null)
        {
            var id = Config.Identity;
            _ids = [(int)id.Uid, (int)id.Uid, (int)id.Uid, (int)id.Gid, (int)id.Gid, (int)id.Gid];
        }
        return _ids;
    }

    private uint[] GroupsLocked() => _groups ??= [.. Config.Identity.Groups];

    /// <summary>The credentials of a forked instance: a copy of the parent's.</summary>
    private void CopyCredentials(WasiPreview1 parent)
    {
        lock (parent._credLock)
        {
            _ids = (int[])parent.IdsLocked().Clone();
            _groups = (uint[])parent.GroupsLocked().Clone();
            _nice = parent._nice;
        }
        _forked = true;
    }

    /// <summary>
    /// The ids after <paramref name="change"/> by Linux's rules (kernel/sys.c): with the effective
    /// user id 0 any id may be given; otherwise only the real, effective or saved id (for the real
    /// id of setreuid/setregid only the real or the effective one). Returns EPERM or EINVAL when
    /// the call fails.
    /// </summary>
    internal static WasiErrno ApplyIdChange(int[] ids, WasiIdChange change)
    {
        bool privileged = ids[1] == 0;
        int at = change.Call >= WasiIdCall.Setgid ? 3 : 0;
        int r = ids[at], e = ids[at + 1], s = ids[at + 2];
        bool Among(int id, params ReadOnlySpan<int> of) => id == -1 || privileged || of.Contains(id);
        int a0 = change.Id0, a1 = change.Id1, a2 = change.Id2;
        switch (change.Call)
        {
            case WasiIdCall.Setuid or WasiIdCall.Setgid:
                if (a0 < 0) return WasiErrno.Inval;
                if (privileged) { ids[at] = ids[at + 1] = ids[at + 2] = a0; }
                else if (a0 == r || a0 == s) ids[at + 1] = a0;
                else return WasiErrno.Perm;
                break;
            case WasiIdCall.Seteuid or WasiIdCall.Setegid:
                if (a0 < -1) return WasiErrno.Inval;
                if (!Among(a0, r, e, s)) return WasiErrno.Perm;
                if (a0 != -1) ids[at + 1] = a0;
                break;
            case WasiIdCall.Setreuid or WasiIdCall.Setregid:
                if (a0 < -1 || a1 < -1) return WasiErrno.Inval;
                if (!Among(a0, r, e) || !Among(a1, r, e, s)) return WasiErrno.Perm;
                if (a0 != -1) ids[at] = a0;
                if (a1 != -1) ids[at + 1] = a1;
                if (a0 != -1 || (a1 != -1 && a1 != r)) ids[at + 2] = ids[at + 1];
                break;
            default:
                if (a0 < -1 || a1 < -1 || a2 < -1) return WasiErrno.Inval;
                if (!Among(a0, r, e, s) || !Among(a1, r, e, s) || !Among(a2, r, e, s)) return WasiErrno.Perm;
                if (a0 != -1) ids[at] = a0;
                if (a1 != -1) ids[at + 1] = a1;
                if (a2 != -1) ids[at + 2] = a2;
                break;
        }
        return WasiErrno.Success;
    }

    private static readonly int[] s_idCallArgs = [1, 1, 2, 3, 1, 1, 2, 3];

    private int Px_proc_setids(LinearMemory memory, Abi abi, int request, int a, int b, int c)
    {
        if (request is < 0 or > (int)WasiIdCall.Setresgid) return Neg(WasiErrno.Inval);
        var call = (WasiIdCall)request;
        int n = s_idCallArgs[request];
        var change = new WasiIdChange(call, a, n > 1 ? b : -1, n > 2 ? c : -1);
        var changes = Config.ProcessChanges;
        if (changes == null) return Neg(WasiErrno.NoSys);
        int[] next;
        lock (_credLock)
        {
            next = (int[])IdsLocked().Clone();
            var err = ApplyIdChange(next, change);
            if (err != WasiErrno.Success) return Neg(err);
        }
        if (!_forked)
        {
            var err = changes.SetIds(change);
            if (err != WasiErrno.Success) return Neg(err);
        }
        lock (_credLock) _ids = next;
        return Success;
    }

    private int Px_proc_setgroups(LinearMemory memory, Abi abi, ulong listPtr, int count)
    {
        if (count is < 0 or > NGroupsMax) return Neg(WasiErrno.Inval);
        if (!TryBytes(memory, listPtr, (ulong)count * 4, out var list)) return Neg(WasiErrno.Fault);
        var groups = new uint[count];
        for (int i = 0; i < count; i++) groups[i] = BinaryPrimitives.ReadUInt32LittleEndian(list[(i * 4)..]);
        var changes = Config.ProcessChanges;
        if (changes == null) return Neg(WasiErrno.NoSys);
        lock (_credLock)
        {
            if (IdsLocked()[1] != 0) return Neg(WasiErrno.Perm);
        }
        if (!_forked)
        {
            var err = changes.SetGroups(groups);
            if (err != WasiErrno.Success) return Neg(err);
        }
        lock (_credLock) _groups = groups;
        return Success;
    }

    private int Px_proc_priority(LinearMemory memory, Abi abi, int which, int who, int set, int value, ulong outPtr)
    {
        if (which is < 0 or > 2) return Neg(WasiErrno.Inval);
        if (!TryBytes(memory, outPtr, 4, out _)) return Neg(WasiErrno.Fault);
        bool own = which == 0 && (who == 0 || who == OwnPid);
        if (set != 0)
        {
            var changes = Config.ProcessChanges;
            if (changes == null) return Neg(WasiErrno.NoSys);
            int prio = Math.Clamp(value, -20, 19);
            if (own)
            {
                lock (_credLock)
                {
                    if (prio < _nice && IdsLocked()[1] != 0) return Neg(WasiErrno.Acces);
                }
            }
            else if (_forked)
            {
                return Neg(WasiErrno.Perm);
            }
            if (!_forked)
            {
                var err = changes.SetPriority(which, own ? 0 : who, prio);
                if (err != WasiErrno.Success) return Neg(err);
            }
            if (own) lock (_credLock) _nice = prio;
        }
        int now;
        lock (_credLock) now = own ? _nice : 0;
        WriteU32(memory, outPtr, (uint)now);
        return Success;
    }
}

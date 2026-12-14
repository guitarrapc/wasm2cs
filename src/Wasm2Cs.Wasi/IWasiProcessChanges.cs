namespace Wasm2Cs.Wasi;

/// <summary>A call of the <c>setuid</c> or <c>setgid</c> family, by the request number <c>proc_setids</c> passes.</summary>
public enum WasiIdCall
{
    /// <summary><c>setuid(uid)</c></summary>
    Setuid,
    /// <summary><c>seteuid(euid)</c></summary>
    Seteuid,
    /// <summary><c>setreuid(ruid, euid)</c></summary>
    Setreuid,
    /// <summary><c>setresuid(ruid, euid, suid)</c></summary>
    Setresuid,
    /// <summary><c>setgid(gid)</c></summary>
    Setgid,
    /// <summary><c>setegid(egid)</c></summary>
    Setegid,
    /// <summary><c>setregid(rgid, egid)</c></summary>
    Setregid,
    /// <summary><c>setresgid(rgid, egid, sgid)</c></summary>
    Setresgid,
}

/// <summary>
/// One call of the <c>setuid</c> or <c>setgid</c> family: the ids in the order the call takes
/// them, -1 for one it leaves as it is (and for those past the ids it takes).
/// </summary>
public readonly record struct WasiIdChange(WasiIdCall Call, int Id0, int Id1, int Id2);

/// <summary>
/// Receives the guest's changes of its credentials and nice value
/// (<see cref="WasiConfig.ProcessChanges"/>). The instance has already decided each change by
/// Linux's rules; a method returns <see cref="WasiErrno.Success"/> to let it take effect, or the
/// errno the guest's call fails with. A forked instance keeps its changes to itself and does not
/// call these.
/// </summary>
public interface IWasiProcessChanges
{
    /// <summary>A change of the user or group ids (<c>proc_setids</c>).</summary>
    WasiErrno SetIds(WasiIdChange change);

    /// <summary>A new list of supplementary groups (<c>proc_setgroups</c>).</summary>
    WasiErrno SetGroups(IReadOnlyList<uint> groups);

    /// <summary>
    /// A new nice value, clamped to -20..19 (<c>setpriority</c>): <paramref name="which"/> is
    /// PRIO_PROCESS (0), PRIO_PGRP (1) or PRIO_USER (2), <paramref name="who"/> 0 for the guest
    /// itself.
    /// </summary>
    WasiErrno SetPriority(int which, int who, int prio);
}

/// <summary>Ready-made <see cref="IWasiProcessChanges"/>.</summary>
public static class WasiProcessChanges
{
    /// <summary>
    /// Accepts every change that Linux's rules allow; the changes stay inside the guest (what
    /// <c>getuid</c>, <c>getgroups</c> and <c>getpriority</c> report) and the host process is
    /// left as it is.
    /// </summary>
    public static IWasiProcessChanges GuestOnly { get; } = new GuestOnlyChanges();

    private sealed class GuestOnlyChanges : IWasiProcessChanges
    {
        public WasiErrno SetIds(WasiIdChange change) => WasiErrno.Success;
        public WasiErrno SetGroups(IReadOnlyList<uint> groups) => WasiErrno.Success;
        public WasiErrno SetPriority(int which, int who, int prio) => WasiErrno.Success;
    }
}

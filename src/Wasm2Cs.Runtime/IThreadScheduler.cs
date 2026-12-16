namespace Wasm2Cs.Runtime;

/// <summary>
/// Takes over memory.atomic.wait and memory.atomic.notify on a shared memory
/// (<see cref="LinearMemory.Scheduler"/>), for an embedder that decides itself which of the
/// threads running code on the memory runs when: one that runs them one at a time, in an order it
/// can repeat, so that their interleaving is deterministic. With <see cref="StepBudget.SliceEnd"/>
/// it also gets a point every slice of steps where a thread can give way to another.
/// </summary>
public interface IThreadScheduler
{
    /// <summary>
    /// memory.atomic.wait at <paramref name="address"/>: 1 when <paramref name="equal"/> does not
    /// hold, else blocks until a <see cref="Notify"/> of the address (0) or the timeout (2;
    /// <paramref name="timeoutNs"/> negative: none), in whatever time the scheduler keeps.
    /// </summary>
    int Wait(nint address, Func<bool> equal, long timeoutNs);

    /// <summary>memory.atomic.notify: wakes up to <paramref name="count"/> waiters of <paramref name="address"/>, the earliest first; returns how many.</summary>
    int Notify(nint address, uint count);

    /// <summary>Wakes every waiter (<see cref="Atomics.NotifyAll"/>); returns how many.</summary>
    int NotifyAll();
}

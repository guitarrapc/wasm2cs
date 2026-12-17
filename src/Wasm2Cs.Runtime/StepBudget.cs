using System.Runtime.CompilerServices;

namespace Wasm2Cs.Runtime;

/// <summary>
/// The step budget of an instance translated with <c>--step-budget</c>: the code counts its steps
/// (one at the entry of each function, one at each pass through a loop header), and the host
/// limits them, reads them and stops the code from another thread.
/// </summary>
/// <remarks>
/// The running code decrements the instance's <c>__stepsLeft</c> and calls <see cref="Out"/> only
/// when it goes below zero: it draws its steps from here in slices of at most
/// <see cref="SliceSize"/>. Taking a slice is where a limit is enforced and an
/// <see cref="Interrupt"/> is noticed. The count is deterministic: the same calls with the same
/// inputs take the same number of steps. Calls to host functions are not steps.
/// </remarks>
public sealed class StepBudget
{
    /// <summary>The most steps the code takes between two calls of <see cref="Out"/>: how long an
    /// <see cref="Interrupt"/> can wait to be noticed.</summary>
    public const long SliceSize = 1 << 16;

    private ulong _taken;   // steps of the slices given out, before the current one
    private long _slice;    // the size of the current slice
    private ulong _limit;   // the step count past which the code is stopped, 0 for none
    private volatile bool _stop;

    /// <summary>
    /// Called on the code's thread each time it has spent a slice of steps (at most
    /// <see cref="SliceSize"/>), before the next: a point, deterministic in the code's steps, where
    /// an embedder that schedules the threads itself (<see cref="IThreadScheduler"/>) can let another
    /// run. An <see cref="Interrupt"/> made while it runs is noticed when it returns.
    /// </summary>
    public Action? SliceEnd { get; set; }

    /// <summary>
    /// Called by the code when its slice is spent (<paramref name="left"/> below zero): accounts
    /// for the slice, enforces the limit and an interrupt, and gives the next slice with the step
    /// being taken already drawn from it.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Out(ref long left)
    {
        _taken += (ulong)(_slice - (left + 1));
        _slice = 0;
        left = 0;
        SliceEnd?.Invoke();
        if (_stop)
        {
            _stop = false;
            throw new WasmTrap(WasmTrap.Interrupted);
        }
        long slice = SliceSize;
        if (_limit != 0)
        {
            if (_taken >= _limit) throw new WasmTrap(WasmTrap.StepLimit);
            slice = (long)Math.Min((ulong)slice, _limit - _taken);
        }
        _slice = slice;
        left = slice - 1;
    }

    /// <summary>
    /// <see cref="Out"/> for code that keeps the steps left in a local: takes <paramref name="left"/>
    /// (below zero) and returns the steps left of the next slice, the step being taken drawn from it.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public long Next(long left)
    {
        Out(ref left);
        return left;
    }

    /// <summary>
    /// <see cref="Next(long)"/> that also leaves the instance's <c>__stepsLeft</c> (<paramref name="stored"/>)
    /// spent, so that <see cref="Steps"/> is exact when the code stops here (the limit or an
    /// interrupt); the code writes its local back before it returns or calls.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public long Next(long left, ref long stored)
    {
        stored = 0;
        Out(ref left);
        return left;
    }

    /// <summary>The steps taken so far, given the instance's <c>__stepsLeft</c>. Exact when no code
    /// of the instance runs, and in a host function the code called.</summary>
    public ulong Steps(long left) => _taken + (ulong)(_slice - Math.Max(left, 0));

    /// <summary>Stops the code once it has taken <paramref name="n"/> more steps; 0 removes the
    /// limit. Called when no code of the instance runs, or from a host function it called.</summary>
    public void SetLimit(ulong n, ref long left)
    {
        // Close the current slice, which may reach past the new limit.
        _taken = Steps(left);
        _slice = 0;
        left = 0;
        _limit = n == 0 ? 0 : _taken + n;
    }

    /// <summary>Has the code stop, with <see cref="WasmTrap.Interrupted"/>, within the next
    /// <see cref="SliceSize"/> steps it takes, or at once when it waits in a memory.atomic.wait
    /// (which the interrupt ends). Callable from any thread; consumed by the stop.</summary>
    public void Interrupt()
    {
        _stop = true;
        // Ordered against Park's store, so that either the waiter sees the stop or this sees the waiter.
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref _waiter) is { } w) Atomics.Cancel(w);
    }

    // The wait the code is blocked in (Atomics.Wait32/64 with this budget), for Interrupt to end.
    private Atomics.Waiter? _waiter;

    internal bool Interrupting => _stop;

    internal void Park(Atomics.Waiter? w)
    {
        Volatile.Write(ref _waiter, w);
        Interlocked.MemoryBarrier();
    }

    /// <summary>
    /// Whether an <see cref="Interrupt"/> is pending: what code translated with interrupt checks
    /// (<c>TranslateOptions.InterruptChecks</c>) tests at its loop headers.
    /// </summary>
    public bool InterruptPending => _stop;

    /// <summary>Stops the code with <see cref="WasmTrap.Interrupted"/>, consuming the pending interrupt.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void TakeInterrupt() => ThrowIfInterrupted();

    /// <summary>Stops the code with <see cref="WasmTrap.Interrupted"/> when an interrupt is pending (consuming it).</summary>
    internal void ThrowIfInterrupted()
    {
        if (_stop)
        {
            _stop = false;
            throw new WasmTrap(WasmTrap.Interrupted);
        }
    }
}

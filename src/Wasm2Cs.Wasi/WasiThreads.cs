using Wasm2Cs.Runtime;

namespace Wasm2Cs.Wasi;

/// <summary>
/// wasi-threads: runs the threads a guest spawns (<c>wasi.thread-spawn</c>), each on a .NET thread
/// of its own, in an instance of the module that shares the guest's memory. A module translated
/// with <c>--wasi</c> that imports <c>thread-spawn</c> gets the class <c>WasiThreadsImports</c>,
/// which calls <see cref="Spawn{T}"/>.
/// </summary>
/// <remarks>
/// As in wasi-threads, a thread that exits (<c>proc_exit</c>), is ended by a signal or traps
/// ends the whole guest: <see cref="WasiPreview1.Run"/> returns at once (it runs the entry point
/// on a thread of its own once a <see cref="WasiThreads"/> is made for the
/// <see cref="WasiPreview1"/>), and the guest's other threads end at their next WASI call
/// (<see cref="WasiPreview1.ThrowIfEnded"/>); one that waits without making one
/// (<c>memory.atomic.wait</c> with no timeout) is left waiting. All of them are background
/// threads: they do not keep the process alive.
/// </remarks>
/// <param name="wasi">The WASI instance of the guest the threads belong to.</param>
/// <param name="maxStackSize">The stack size of each thread, in bytes (default 8 MiB). Translated code puts its frames on it.</param>
public sealed class WasiThreads
{
    private readonly int _maxStackSize;
    private int _nextTid;
    private int _running;

    public WasiThreads(WasiPreview1 wasi, int maxStackSize = 8 << 20)
    {
        ArgumentNullException.ThrowIfNull(wasi);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxStackSize);
        Wasi = wasi;
        _maxStackSize = maxStackSize;
        wasi.UseThreads(maxStackSize);
    }

    /// <summary>The WASI instance of the guest.</summary>
    public WasiPreview1 Wasi { get; }

    /// <summary>The threads that are running now.</summary>
    public int Running => Volatile.Read(ref _running);

    /// <summary>
    /// Starts a thread: makes an instance with <paramref name="create"/> and runs
    /// <paramref name="start"/> (the module's <c>wasi_thread_start</c>) with the new thread id on a
    /// new thread. Returns the thread id (1 to 0x1FFFFFFF), or a negative errno.
    /// </summary>
    public int Spawn<T>(Func<T> create, Action<T, int> start)
    {
        ArgumentNullException.ThrowIfNull(create);
        ArgumentNullException.ThrowIfNull(start);
        int tid = Interlocked.Increment(ref _nextTid);
        if (tid > 0x1FFFFFFF) return -(int)WasiErrno.Again;
        T inst;
        try
        {
            inst = create();
        }
        catch (Exception e) when (e is WasmTrap or OutOfMemoryException or ArgumentException)
        {
            return -(int)WasiErrno.Again;
        }
        var thread = new Thread(() =>
        {
            try
            {
                start(inst, tid);
            }
            catch (WasiExitException e)
            {
                Wasi.End(e);
            }
            catch (WasiSignalException e)
            {
                Wasi.End(e);
            }
            catch (WasiEndedException)
            {
                // Another thread ended the guest.
            }
            catch (Exception e)
            {
                Wasi.End(WasmTrap.From(e) is { } trap ? trap : e);
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }, _maxStackSize)
        { IsBackground = true, Name = "wasi thread " + tid };
        Interlocked.Increment(ref _running);
        try
        {
            thread.Start();
        }
        catch (OutOfMemoryException)
        {
            Interlocked.Decrement(ref _running);
            return -(int)WasiErrno.Again;
        }
        return tid;
    }
}

/// <summary>Thrown in a thread of a guest that another thread has ended (see <see cref="WasiThreads"/>).</summary>
public sealed class WasiEndedException(Exception cause) : Exception("another thread of the guest ended it", cause);

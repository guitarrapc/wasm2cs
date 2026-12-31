using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Wasm2Cs.Runtime;

/// <summary>An instance that holds the stack limit its <c>--stack-checks</c> compare with (<see cref="StackGuard"/>).</summary>
public interface IStackLimited
{
    /// <summary>Has the next check take the limit of the thread it runs on.</summary>
    void ForgetStackLimit();
}

/// <summary>
/// The host stack's limit, for code translated with <c>--stack-checks</c>: a function a recursion
/// can pass through compares the stack pointer with the limit its instance holds, and comes here
/// when the pointer is outside it.
/// </summary>
/// <remarks>
/// WebAssembly has no stack overflow of its own: a call that is too deep is a trap. The
/// translated code runs on the thread's stack, where an overflow ends a .NET process, so the
/// trap has to be raised while stack is left for it: at <see cref="Margin"/> from the end.
/// The limit an instance holds is that of one thread; a check on another thread that lives at the
/// same time finds the pointer outside it (two stacks share no address) and sets it again here.
/// The stack of a thread that has ended may be part of a later thread's, whose end the old limit
/// says nothing about, so an instance forgets its limit whenever it is entered: by its exports,
/// and by <see cref="Into"/> where another instance calls it through a table or a reference.
/// </remarks>
public static unsafe class StackGuard
{
    /// <summary>What is assumed to be left of a stack whose bounds the system does not tell.</summary>
    private const nuint UnknownStack = 256 << 10;

    [ThreadStatic] private static nuint t_limit;
    [ThreadStatic] private static nuint t_span;

    /// <summary>
    /// The part of a stack of <paramref name="size"/> bytes kept free below the limit, for the
    /// calls between two checks, the host's functions and the trap itself: an eighth, at least
    /// 256 KiB and at most 16 MiB, and never more than half of the stack.
    /// </summary>
    public static nuint Margin(nuint size) => Math.Min(Math.Clamp(size / 8, 256 << 10, 16 << 20), size / 2);

    /// <summary>
    /// Before a call through a table or a reference to a function of the instance
    /// <paramref name="callee"/>: another instance than the caller's forgets the limit it holds.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Into(object? callee, object caller)
    {
        if (callee != caller) Other(callee);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Other(object? callee) => (callee as IStackLimited)?.ForgetStackLimit();

    /// <summary>
    /// Called by a stack check whose stack pointer <paramref name="sp"/> is outside
    /// [<paramref name="limit"/>, <paramref name="limit"/> + <paramref name="span"/>]: sets both
    /// to the current thread's, and traps when the pointer is below the limit.
    /// </summary>
    /// <exception cref="WasmTrap"><see cref="WasmTrap.CallStackExhausted"/>.</exception>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Enter(byte* sp, ref nuint limit, ref nuint span)
    {
        if (t_span == 0 || (nuint)sp - t_limit > t_span && (nuint)sp > t_limit) Measure((nuint)sp);
        limit = t_limit;
        span = t_span;
        if ((nuint)sp < t_limit) throw new WasmTrap(WasmTrap.CallStackExhausted);
    }

    /// <summary>The stack bounds of the current thread, from the system; a guess from <paramref name="sp"/> where it tells none (or tells bounds the pointer is not in: a stack of another kind).</summary>
    private static void Measure(nuint sp)
    {
        if (TryBounds(out nuint low, out nuint high) && sp > low && sp <= high)
        {
            t_limit = low + Margin(high - low);
            t_span = high - t_limit;
            return;
        }
        t_limit = sp > UnknownStack ? sp - UnknownStack : 0;
        t_span = UnknownStack;
    }

    private static bool TryBounds(out nuint low, out nuint high)
    {
        low = high = 0;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                GetCurrentThreadStackLimits(out low, out high);
                return high > low;
            }
            if (OperatingSystem.IsMacOS() || OperatingSystem.IsIOS())
            {
                nint self = pthread_self();
                high = (nuint)pthread_get_stackaddr_np(self);
                nuint size = pthread_get_stacksize_np(self);
                low = high - size;
                return size != 0 && high > size;
            }
            if (OperatingSystem.IsLinux() || OperatingSystem.IsAndroid() || OperatingSystem.IsFreeBSD())
            {
                // pthread_attr_t: 56 bytes with glibc on 64-bit, less elsewhere.
                byte* attr = stackalloc byte[256];
                new Span<byte>(attr, 256).Clear();
                if (pthread_getattr_np(pthread_self(), attr) != 0) return false;
                int e = pthread_attr_getstack(attr, out nuint addr, out nuint size);
                pthread_attr_destroy(attr);
                low = addr;
                high = addr + size;
                return e == 0 && size != 0;
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
        }
        return false;
    }

    [DllImport("kernel32")] private static extern void GetCurrentThreadStackLimits(out nuint low, out nuint high);
    [DllImport("libc")] private static extern nint pthread_self();
    [DllImport("libc")] private static extern nint pthread_get_stackaddr_np(nint thread);
    [DllImport("libc")] private static extern nuint pthread_get_stacksize_np(nint thread);
    [DllImport("libc")] private static extern int pthread_getattr_np(nint thread, byte* attr);
    [DllImport("libc")] private static extern int pthread_attr_getstack(byte* attr, out nuint addr, out nuint size);
    [DllImport("libc")] private static extern int pthread_attr_destroy(byte* attr);
}

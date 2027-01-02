namespace Wasm2Cs.Wasi;

/// <summary>
/// What a guest gets of the host. The default (<c>new WasiConfig()</c>) gives it nothing: no
/// arguments or environment, an empty stdin, a stdout and stderr that discard what is written,
/// and no files. Host access is opt-in, one property at a time, or all at once with
/// <see cref="FromHost"/>.
/// </summary>
public sealed class WasiConfig
{
    /// <summary>The arguments, the program name first. None by default.</summary>
    public IReadOnlyList<string> Args { get; init; } = [];

    /// <summary>The environment, as <c>NAME=value</c> strings. None by default.</summary>
    public IReadOnlyList<string> Environment { get; init; } = [];

    /// <summary>What the guest reads from fd 0; null reads end of file at once.</summary>
    public Stream? Stdin { get; init; }

    /// <summary>Where fd 1 writes to; null discards.</summary>
    public Stream? Stdout { get; init; }

    /// <summary>Where fd 2 writes to; null discards.</summary>
    public Stream? Stderr { get; init; }

    /// <summary>The directories the guest finds open at fd 3 and up, in this order. None by default.</summary>
    public IReadOnlyList<WasiPreopen> Preopens { get; init; } = [];

    /// <summary>
    /// Sockets the guest finds open after the preopened directories, such as a listening socket
    /// for it to accept connections on (<c>sock_accept</c>), or a connection. preview1 has no
    /// call that opens a socket, so these are all the network the guest gets. None by default.
    /// The <see cref="WasiPreview1"/> closes them when the guest closes them or when it is disposed.
    /// </summary>
    public IReadOnlyList<System.Net.Sockets.Socket> Sockets { get; init; } = [];

    /// <summary>
    /// Whether the guest may connect, or send a datagram, to an address with the POSIX extension's
    /// sockets (<c>connect</c>, <c>sendto</c>): an <see cref="System.Net.IPEndPoint"/>, or a
    /// <see cref="System.Net.Sockets.UnixDomainSocketEndPoint"/> of the host's path. Null, the
    /// default, refuses every address (<c>EACCES</c>).
    /// </summary>
    public Func<System.Net.EndPoint, bool>? AllowConnect { get; init; }

    /// <summary>
    /// Whether a socket of the guest may take an address of the host's, where others can reach it
    /// (<c>bind</c>, and <c>listen</c> of a socket that was not bound). Null, the default, refuses
    /// every address.
    /// </summary>
    public Func<System.Net.EndPoint, bool>? AllowListen { get; init; }

    /// <summary>
    /// Whether the guest may look a host name up in the host's resolver (<c>getaddrinfo</c>).
    /// Addresses written in numbers need no lookup. Null, the default, refuses every name.
    /// </summary>
    public Func<string, bool>? AllowResolve { get; init; }

    /// <summary>
    /// Whether the guest may start a command of the host (the POSIX extension's <c>posix_spawn</c>
    /// and <c>exec</c>). Null, the default, refuses every command (<c>EACCES</c>).
    /// </summary>
    public Func<WasiCommand, bool>? AllowCommand { get; init; }

    /// <summary>
    /// Commands the guest starts (<c>posix_spawn</c>, <c>exec</c>) that run in this process
    /// instead of as a program of the host: for a command it returns a
    /// <see cref="WasiInProcessCommand"/> for, that runs on a thread of its own and the guest waits
    /// for it and signals it as any command; <see cref="AllowCommand"/> is not asked. For a command
    /// it returns null for, and when it is null (the default), <see cref="AllowCommand"/> decides.
    /// The path is as the guest named it, and <see cref="WasiCommand.GuestWorkingDirectory"/> the
    /// guest's directory: nothing of the host is started or named.
    /// </summary>
    public Func<WasiCommand, WasiInProcessCommand?>? InProcessCommand { get; init; }

    /// <summary>
    /// Whether the guest may fork (<c>proc_fork</c>): the child is a copy of the instance
    /// (copy-on-write memory on Linux, globals) that runs the module's export
    /// <c>__wasip1_posix_extension_fork_child</c> on a thread of its own. False, the default,
    /// fails <c>fork</c> with <c>ENOSYS</c>.
    /// </summary>
    public bool AllowFork { get; init; }

    /// <summary>The ids the guest runs as (<c>getpid</c>, <c>getuid</c>, ...): pid 1 of user and group 0 by default.</summary>
    public WasiIdentity Identity { get; init; } = new();

    /// <summary>
    /// Where the guest's changes of its credentials and nice value go (<c>setuid</c> family,
    /// <c>setgroups</c>, <c>setpriority</c>). The instance first decides a change by Linux's rules
    /// and keeps it only when this accepts it. Null (the default): those calls return ENOSYS.
    /// <see cref="WasiProcessChanges.GuestOnly"/> accepts every change, which then stays inside
    /// the guest.
    /// </summary>
    public IWasiProcessChanges? ProcessChanges { get; init; }

    /// <summary>
    /// The System V IPC (message queues, semaphore sets, shared memory) the guest's calls reach.
    /// Null (the default): the <c>ipc_*</c> functions return ENOSYS. <see cref="WasiIpc.Host"/>
    /// gives the host's objects, which other processes share.
    /// </summary>
    public IWasiIpc? Ipc { get; init; }

    /// <summary>
    /// Makes the guest's raw <c>syscall(2)</c>. Null (the default): <c>sys_syscall</c> returns
    /// ENOSYS. <see cref="WasiSyscalls.Host"/> gives the guest the host's kernel, which escapes
    /// every other limit of this configuration: only for a guest that is trusted with it.
    /// </summary>
    public IWasiSyscalls? Syscalls { get; init; }

    /// <summary>
    /// Told of the host errors the guest's call cannot be given: the operation and the exception,
    /// for an error that has no errno of its own (the call fails with EIO) and for a failure on a
    /// thread of the runtime with no call to return to (relaying a command's output, a signal to a
    /// fork's parent). Null (the default) drops them. Called on the thread that met the error.
    /// A <see cref="HostFileSystem"/> preopen with no <see cref="HostFileSystem.Errors"/> of its
    /// own is given this one.
    /// </summary>
    public Action<string, Exception>? Errors { get; init; }

    /// <summary>What <c>uname</c> and <c>gethostname</c> report; null, the default, fails them (<c>ENOSYS</c>). <see cref="WasiSystem.Host"/> is the host's.</summary>
    public WasiSystem? System { get; init; }

    /// <summary>The user and group database (<c>getpwnam</c>, <c>getgrgid</c>, <c>getpwent</c>, ...); null, the default, finds nobody.</summary>
    public WasiUserDatabase? Users { get; init; }

    /// <summary>
    /// The services database of <c>getservbyname</c> and <c>getservbyport</c>; null, the default,
    /// finds no service (<c>ENOENT</c>). <see cref="WasiServices.Host"/> is the host's
    /// <c>/etc/services</c>.
    /// </summary>
    public IWasiServices? Services { get; init; }

    /// <summary>The system logger of <c>openlog</c> and <c>syslog</c>; null, the default, fails them (<c>ENOSYS</c>).</summary>
    public Action<WasiSyslogMessage>? Syslog { get; init; }

    /// <summary>The time zone of a guest that names none (no <c>TZ</c>): UTC by default.</summary>
    public TimeZoneInfo TimeZone { get; init; } = TimeZoneInfo.Utc;

    /// <summary>
    /// The guest's clocks: <c>CLOCK_REALTIME</c> is its <see cref="TimeProvider.GetUtcNow"/>, the
    /// monotonic and CPU time clocks count its timestamps from the creation of the
    /// <see cref="WasiPreview1"/>, and <c>poll_oneoff</c> waits by its timers.
    /// </summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>The source of <c>random_get</c>; null uses the host's cryptographic generator.</summary>
    public Random? Random { get; init; }

    /// <summary>
    /// The host process's environment and standard streams, with <paramref name="args"/> as the
    /// arguments. The guest gets no files unless <paramref name="preopens"/> names some.
    /// </summary>
    public static WasiConfig FromHost(IReadOnlyList<string> args, params IReadOnlyList<WasiPreopen> preopens)
    {
        var env = new List<string>();
        foreach (global::System.Collections.DictionaryEntry e in global::System.Environment.GetEnvironmentVariables())
            env.Add(e.Key + "=" + e.Value);
        env.Sort(StringComparer.Ordinal);
        Stream[] stdio = [Console.OpenStandardInput(), Console.OpenStandardOutput(), Console.OpenStandardError()];
        return new WasiConfig
        {
            Args = args,
            Environment = env,
            Stdin = stdio[0],
            Stdout = stdio[1],
            Stderr = stdio[2],
            Preopens = preopens,
            _hostStdio = stdio,
        };
    }

    // The standard streams FromHost opened, which are the host's descriptors 0, 1 and 2: a
    // request of a terminal (fd_ioctl) is made of those.
    private Stream[]? _hostStdio;

    /// <summary>The host's descriptor <paramref name="fd"/> when <paramref name="stream"/> is the standard stream of it that <see cref="FromHost"/> opened; -1 otherwise.</summary>
    internal int HostStdioFd(Stream? stream, int fd) =>
        stream != null && _hostStdio is { } s && ReferenceEquals(s[fd], stream) ? fd : -1;
}

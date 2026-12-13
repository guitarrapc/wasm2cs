namespace LinuxDotnet;

// Running programs in the guest: AF_VSOCK connections and the guest's session service.
public sealed partial class Machine
{
    /// <summary>Connects to an AF_VSOCK port the guest listens on, retrying while nothing listens yet.</summary>
    public async Task<VsockConnection> DialVsockAsync(uint port, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _done.Token);
        while (true)
        {
            try
            {
                return await _vsock.DialAsync(port, linked.Token).ConfigureAwait(false);
            }
            catch (VsockException e) when (e.IsRefused)
            {
                // The guest has not started its service yet.
            }
            catch (OperationCanceledException) when (_done.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw Stopped();
            }
            catch (VsockException e) when (e.IsClosed)
            {
                throw Stopped();
            }
            await Task.Delay(2, linked.Token).ConfigureAwait(false);
        }
    }

    /// <summary>Takes the guest's connections to a host vsock port; accept runs on the thread pool.</summary>
    public IDisposable ListenVsock(uint port, Action<VsockConnection> accept) => _vsock.Listen(port, accept);

    /// <summary>
    /// Starts a program in the guest through the base system's session service, once the guest
    /// is up. The machine must be running.
    /// </summary>
    public async Task<GuestProcess> StartProcessAsync(GuestCommand command, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _started) == 0) throw new InvalidOperationException("the machine is not running: call RunAsync first");
        var conn = await DialVsockAsync(GuestProcess.Port, cancellationToken).ConfigureAwait(false);
        using var abandon = cancellationToken.Register(conn.Reset);
        try
        {
            return await Task.Run(() => GuestProcess.Start(conn, command), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception) when (Exited)
        {
            throw Stopped();
        }
    }

    /// <summary>Runs a program in the guest to its end and returns its output. A non-zero exit is a result, not an error.</summary>
    public async Task<ExecResult> ExecAsync(GuestCommand command, CancellationToken cancellationToken = default)
    {
        await using var p = await StartProcessAsync(command, cancellationToken).ConfigureAwait(false);
        p.CloseStdin();
        using var kill = cancellationToken.Register(() =>
        {
            try { p.Signal("KILL"); } catch (IOException) { }
        });
        var stdout = Task.Run(() => ReadAll(p.Stdout), CancellationToken.None);
        var stderr = Task.Run(() => ReadAll(p.Stderr), CancellationToken.None);
        GuestExitStatus status;
        try
        {
            status = await p.Exited.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (Exited && !cancellationToken.IsCancellationRequested)
        {
            throw Stopped();
        }
        return new ExecResult(await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false), status.ExitCode, status.Signal);

        static string ReadAll(Stream s)
        {
            using var r = new StreamReader(s, System.Text.Encoding.UTF8);
            return r.ReadToEnd();
        }
    }

    /// <inheritdoc cref="ExecAsync(GuestCommand, CancellationToken)"/>
    public Task<ExecResult> ExecAsync(string program, params string[] args) => ExecAsync(new GuestCommand(program, args));

    private InvalidOperationException Stopped()
    {
        var exit = _exit.Task.IsCompletedSuccessfully ? _exit.Task.Result : new MachineExit(ExitKind.Stopped);
        return new InvalidOperationException($"the machine has stopped ({exit.Kind})");
    }

}

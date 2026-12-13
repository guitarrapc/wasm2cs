using System.Diagnostics;
using LinuxDotnet;

const string Usage = """
    usage: linux-dotnet [options]
           linux-dotnet [options] -c <command>
           linux-dotnet [options] -- <program> [args...]

    Boots a Linux machine inside this process. Without a command its console is connected to
    the terminal. With one, the command runs in the guest (through its session service), its
    output and exit code become linux-dotnet's, and the machine stops.

    options:
      -m, --memory <MiB>      guest memory (default: 256)
          --cmdline <text>    kernel command line (default: the kernel's own)
          --initrd <file>     initramfs (cpio) in place of the kernel's base one
          --disk <file>       attach a disk image (repeatable; /dev/wda, /dev/wdb, ...)
          --disk-ro <file>    attach a disk image read-only
      -c, --command <text>    run <text> with sh -c in the guest
      -e, --env KEY=VALUE     environment of the command (repeatable)
      -w, --workdir <dir>     working directory of the command
      -u, --user <user>       user the command runs as
          --console           also show the guest's console (boot log) on stderr
          --timeout <sec>     stop the machine after this many seconds
    """;

var config = new MachineConfig();
string[]? program = null;
var env = new List<string>();
string? workdir = null, user = null;
bool showConsole = false;
double? timeout = null;
try
{
    for (int i = 0; i < args.Length; i++)
    {
        string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
        switch (args[i])
        {
            case "-m" or "--memory": config.MemoryBytes = ulong.Parse(Next()) << 20; break;
            case "--cmdline": config.Cmdline = Next(); break;
            case "--initrd": config.Initrd = File.ReadAllBytes(Next()); break;
            case "--disk": config.Disks.Add(new Disk(File.Open(Next(), FileMode.Open, FileAccess.ReadWrite))); break;
            case "--disk-ro": config.Disks.Add(new Disk(File.OpenRead(Next()), readOnly: true)); break;
            case "-c" or "--command": program = ["sh", "-c", Next()]; break;
            case "-e" or "--env": env.Add(Next()); break;
            case "-w" or "--workdir": workdir = Next(); break;
            case "-u" or "--user": user = Next(); break;
            case "--console": showConsole = true; break;
            case "--timeout": timeout = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
            case "--": program = args[(i + 1)..]; i = args.Length; break;
            case "-h" or "--help": Console.WriteLine(Usage); return 0;
            default: throw new ArgumentException($"unknown argument {args[i]}");
        }
    }
    if (program is { Length: 0 }) throw new ArgumentException("no program after --");
}
catch (Exception e) when (e is ArgumentException or FormatException or IOException)
{
    Console.Error.WriteLine("linux-dotnet: " + e.Message);
    Console.Error.WriteLine(Usage);
    return 2;
}

var sw = Stopwatch.StartNew();
config.Console = program == null ? Console.OpenStandardOutput() : showConsole ? Console.OpenStandardError() : null;
using var machine = new Machine(config);
using var cts = new CancellationTokenSource();
if (timeout is double t) cts.CancelAfter(TimeSpan.FromSeconds(t));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

if (program != null)
    return await RunProgram(machine, new GuestCommand(program[0], program[1..]) { Env = env, Dir = workdir, User = user }, cts.Token);

bool raw = !Console.IsInputRedirected && Terminal.TryEnterRaw();
try
{
    var run = machine.RunAsync(cts.Token);
    var input = new Thread(() =>
    {
        var stdin = Console.OpenStandardInput();
        var buf = new byte[256];
        int n;
        while ((n = stdin.Read(buf)) > 0)
        {
            // Ctrl-] stops the machine (the guest gets Ctrl-C itself in raw mode).
            int stop = Array.IndexOf(buf, (byte)0x1d, 0, n);
            if (stop >= 0) { cts.Cancel(); return; }
            machine.Input(buf.AsSpan(0, n));
        }
    }) { IsBackground = true };
    input.Start();
    var exit = await run;
    if (raw) Terminal.Restore();
    Console.Error.WriteLine($"\n[linux-dotnet: {exit.Kind} (code {exit.Code}) after {sw.Elapsed.TotalSeconds:F1}s]");
    if (exit.Kind == ExitKind.Panic) Console.Error.WriteLine(exit.Message);
    return exit.Kind == ExitKind.Halt ? 0 : 1;
}
finally
{
    if (raw) Terminal.Restore();
}

/// <summary>Runs one program in the guest with the host's stdin, stdout and stderr; returns its exit code.</summary>
static async Task<int> RunProgram(Machine machine, GuestCommand command, CancellationToken ct)
{
    var run = machine.RunAsync(ct);
    try
    {
        await using var p = await machine.StartProcessAsync(command, ct);
        var stdout = Task.Run(() => p.Stdout.CopyTo(Console.OpenStandardOutput()));
        var stderr = Task.Run(() => p.Stderr.CopyTo(Console.OpenStandardError()));
        if (Console.IsInputRedirected)
        {
            _ = Task.Run(() =>
            {
                var stdin = Console.OpenStandardInput();
                var buf = new byte[16384];
                int n;
                try
                {
                    while ((n = stdin.Read(buf)) > 0) p.WriteStdin(buf.AsSpan(0, n));
                }
                catch (IOException)
                {
                }
                p.CloseStdin();
            });
        }
        else
        {
            p.CloseStdin();
        }
        using var kill = ct.Register(() => { try { p.Signal("KILL"); } catch (IOException) { } });
        var status = await p.Exited.WaitAsync(ct);
        await Task.WhenAll(stdout, stderr);
        return status.Signal != 0 ? 128 + status.Signal : status.ExitCode;
    }
    catch (Exception e)
    {
        var exit = run.IsCompletedSuccessfully ? run.Result : null;
        if (exit is { Kind: ExitKind.Panic })
        {
            Console.Error.WriteLine("linux-dotnet: kernel panic: " + exit.Message);
            return 125;
        }
        if (ct.IsCancellationRequested)
        {
            Console.Error.WriteLine("linux-dotnet: timed out");
            return 124;
        }
        Console.Error.WriteLine("linux-dotnet: " + e.Message);
        return 125;
    }
}

/// <summary>Puts the host terminal in raw mode so keys reach the guest as typed.</summary>
static class Terminal
{
    private static string? s_saved;

    public static bool TryEnterRaw()
    {
        if (OperatingSystem.IsWindows()) return false;
        s_saved = Stty("-g")?.Trim();
        if (string.IsNullOrEmpty(s_saved)) return false;
        Stty("raw -echo");
        return true;
    }

    public static void Restore()
    {
        if (s_saved != null) Stty(s_saved);
        s_saved = null;
    }

    private static string? Stty(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("stty", args) { RedirectStandardOutput = true, UseShellExecute = false };
            psi.Environment["LC_ALL"] = "C";
            using var p = Process.Start(psi)!;
            // stty acts on its stdin, which it inherits: the terminal.
            string o = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0 ? o : null;
        }
        catch
        {
            return null;
        }
    }
}

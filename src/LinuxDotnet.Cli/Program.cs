using System.Diagnostics;
using LinuxDotnet;

const string Usage = """
    usage: linux-dotnet [options]

    Boots a Linux machine inside this process and connects its console to the terminal.

    options:
      -m, --memory <MiB>      guest memory (default: 256)
          --cmdline <text>    kernel command line (default: the kernel's own)
          --initrd <file>     initramfs (cpio) in place of the kernel's base one
          --disk <file>       attach a disk image (repeatable; /dev/wda, /dev/wdb, ...)
          --disk-ro <file>    attach a disk image read-only
      -c, --command <text>    type <text> into the console once it is ready, then power off
          --timeout <sec>     stop the machine after this many seconds
    """;

var config = new MachineConfig();
string? command = null;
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
            case "-c" or "--command": command = Next(); break;
            case "--timeout": timeout = double.Parse(Next(), System.Globalization.CultureInfo.InvariantCulture); break;
            case "-h" or "--help": Console.WriteLine(Usage); return 0;
            default: throw new ArgumentException($"unknown argument {args[i]}");
        }
    }
}
catch (Exception e) when (e is ArgumentException or FormatException or IOException)
{
    Console.Error.WriteLine("linux-dotnet: " + e.Message);
    Console.Error.WriteLine(Usage);
    return 2;
}

var stdout = Console.OpenStandardOutput();
var sw = Stopwatch.StartNew();
var prompt = new PromptWatcher(stdout);
config.Console = prompt;
using var machine = new Machine(config);
using var cts = new CancellationTokenSource();
if (timeout is double t) cts.CancelAfter(TimeSpan.FromSeconds(t));
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

bool raw = command == null && !Console.IsInputRedirected && Terminal.TryEnterRaw();
try
{
    var run = machine.RunAsync(cts.Token);
    if (command != null)
    {
        _ = Task.Run(async () =>
        {
            await prompt.Ready.WaitAsync(cts.Token);
            Console.Error.WriteLine($"[linux-dotnet: shell ready after {sw.Elapsed.TotalSeconds:F1}s]");
            machine.Input(System.Text.Encoding.UTF8.GetBytes(command + "\npoweroff -f\n"));
        });
    }
    else
    {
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
    }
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

/// <summary>Passes the console through and notices the first shell prompt.</summary>
sealed class PromptWatcher(Stream inner) : Stream
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<byte> _tail = [];
    public Task Ready => _ready.Task;
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        inner.Write(buffer);
        if (_ready.Task.IsCompleted) return;
        _tail.AddRange(buffer);
        if (_tail.Count > 4096) _tail.RemoveRange(0, _tail.Count - 4096);
        var text = System.Text.Encoding.UTF8.GetString([.. _tail]);
        if (text.Contains(" # ") || text.EndsWith("# ") || text.EndsWith("$ ")) _ready.TrySetResult();
    }
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Flush() => inner.Flush();
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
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

namespace Wasm2Cs.Wasi;

/// <summary>An entry of the services database, as <c>services(5)</c> has it.</summary>
/// <param name="Name">The official name of the service.</param>
/// <param name="Aliases">Its other names.</param>
/// <param name="Port">The port number.</param>
/// <param name="Proto">The protocol, such as <c>tcp</c> or <c>udp</c>.</param>
public sealed record WasiService(string Name, IReadOnlyList<string> Aliases, int Port, string Proto);

/// <summary>
/// The services database the guest's <c>getservbyname</c> and <c>getservbyport</c> look in
/// (<see cref="WasiConfig.Services"/>). A method returns null when there is no such service
/// (the guest gets <c>ENOENT</c>); an exception it throws fails the guest's call with the errno
/// of the exception.
/// </summary>
public interface IWasiServices
{
    /// <summary>The service called <paramref name="name"/>, by its name or by an alias, for <paramref name="proto"/> (any protocol when it is empty).</summary>
    WasiService? ServiceByName(string name, string proto);

    /// <summary>The service on <paramref name="port"/>, for <paramref name="proto"/> (any protocol when it is empty).</summary>
    WasiService? ServiceByPort(int port, string proto);
}

/// <summary>Services databases for <see cref="WasiConfig.Services"/>.</summary>
public static class WasiServices
{
    /// <summary>
    /// The services database of the host: the file <c>/etc/services</c>, read anew for each
    /// lookup, whose first entry that matches is the one found. An error reading the file fails
    /// the lookup; a line that is no entry is skipped and its error told <paramref name="report"/>,
    /// with the name of the method as the operation; null drops them.
    /// </summary>
    public static IWasiServices Host(Action<string, Exception>? report = null) => new FileServices("/etc/services", report);

    /// <summary>The services database in the file at <paramref name="path"/>, read as <see cref="Host"/> reads <c>/etc/services</c>.</summary>
    public static IWasiServices File(string path, Action<string, Exception>? report = null) => new FileServices(path, report);

    /// <summary>A services database of the entries given, the first that matches found.</summary>
    public static IWasiServices Of(params IReadOnlyList<WasiService> entries) => new ListServices(entries);

    private sealed class ListServices(IReadOnlyList<WasiService> entries) : IWasiServices
    {
        public WasiService? ServiceByName(string name, string proto) =>
            entries.FirstOrDefault(s => (proto.Length == 0 || s.Proto == proto) && (s.Name == name || s.Aliases.Contains(name)));

        public WasiService? ServiceByPort(int port, string proto) =>
            entries.FirstOrDefault(s => (proto.Length == 0 || s.Proto == proto) && s.Port == port);
    }

    private sealed class FileServices(string path, Action<string, Exception>? report) : IWasiServices
    {
        public WasiService? ServiceByName(string name, string proto) =>
            Find(nameof(ServiceByName), s => (proto.Length == 0 || s.Proto == proto) && (s.Name == name || s.Aliases.Contains(name)));

        public WasiService? ServiceByPort(int port, string proto) =>
            Find(nameof(ServiceByPort), s => (proto.Length == 0 || s.Proto == proto) && s.Port == port);

        // One service a line: its name, port/protocol and aliases, with comments from a # to
        // the end of the line.
        private WasiService? Find(string op, Func<WasiService, bool> match)
        {
            var n = 0;
            foreach (var raw in System.IO.File.ReadLines(path))
            {
                n++;
                var line = raw;
                var hash = line.IndexOf('#');
                if (hash >= 0) line = line[..hash];
                var fields = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length == 0) continue;
                if (!TryParse(fields, out var entry, out var why))
                {
                    report?.Invoke(op, new FormatException($"{path}:{n}: {why}"));
                    continue;
                }
                if (match(entry)) return entry;
            }
            return null;
        }

        private static bool TryParse(string[] fields, out WasiService entry, out string why)
        {
            entry = null!;
            if (fields.Length < 2) { why = $"no port/protocol after \"{fields[0]}\""; return false; }
            var slash = fields[1].IndexOf('/');
            if (slash < 0) { why = $"\"{fields[1]}\" is no port/protocol"; return false; }
            if (!ushort.TryParse(fields[1].AsSpan(0, slash), System.Globalization.NumberStyles.None, null, out var port))
            {
                why = $"\"{fields[1][..slash]}\" is no port number";
                return false;
            }
            entry = new WasiService(fields[0], fields[2..], port, fields[1][(slash + 1)..]);
            why = "";
            return true;
        }
    }
}

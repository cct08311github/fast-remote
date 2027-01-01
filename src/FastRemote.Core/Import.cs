using System.Net;
using System.Net.Sockets;
using System.Text;

namespace FastRemote.Core;

/// <summary>Why nothing at all was taken from a file. The interface has the words for the person.</summary>
public enum ImportProblem { None, NotRecognized, Broken, TooLarge, TooDeep, Encrypted }

/// <summary>Reads lists of hosts that other programs wrote. Passwords in them are never read.</summary>
public static partial class Import
{
    /// <summary>How many hosts and groups a list can have, and how deep the groups can be inside each other.</summary>
    internal const int MostHosts = 5000, MostGroups = 20, MostGroupsInAll = 2000;

    /// <summary>A table is a file of one line for each host; these are far more than any list of 5000 needs.</summary>
    internal const int LargestTable = 8 * 1024 * 1024, MostRows = 20_000;

    /// <param name="OverLimit">Hosts that are new and were left out because the list is full.</param>
    public sealed record Result(Inventory Inventory, int Added, int Known, int Unreadable, ImportProblem Problem = ImportProblem.None, int OverLimit = 0);

    /// <param name="Groups">The names of the groups around it, the outermost first.</param>
    private sealed record Found(string Name, string Address, int Port, Protocol Protocol, IReadOnlyList<string> Groups, string User, string Note)
    {
        public IReadOnlyList<string> Tags { get; init; } = [];
        /// <summary>A line that gives no host. It is only shown.</summary>
        public bool Unusable { get; init; }
    }

    private static Found Unusable(string name, string address) => new(Short(name), Short(address), 0, Protocol.Rdp, [], "", "") { Unusable = true };

    /// <summary>
    /// Adds the hosts of a file to the inventory. Hosts with an address that is already there are left as they are. The new
    /// ones have an account without a password, or none. They all go under a new group of their own at the top, named after
    /// the file and the day: the file chooses the names of its groups, and joining one that is there would give its hosts
    /// that group's account and what it shares. The new group shares nothing. Moving a host out of it is for the person.
    /// </summary>
    /// <exception cref="OperationCanceledException">When <paramref name="cancel"/> is set. Nothing is taken then.</exception>
    public static Result Add(Inventory to, string fileName, byte[] file, DateOnly? day = null, CancellationToken cancel = default) => Add(to, fileName, file, day, cancel, Protocol.Rdp, null);

    private static Result Add(Inventory to, string fileName, byte[] file, DateOnly? day, CancellationToken cancel, Protocol fallback, List<PreviewLine>? lines)
    {
        Check(cancel);
        var problem = ImportProblem.None;
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        List<Found> found = extension switch
        {
            ".rdg" or ".xml" => Xml(file, cancel, out problem),
            ".rdp" => [.. new[] { Rdp(Path.GetFileNameWithoutExtension(fileName), Decode(file)) }.OfType<Found>()],
            _ when file.Length > LargestTable => TooLargeTable(out problem),
            _ => Table(Decode(file), cancel, fallback, false, out problem),
        };
        if (problem != ImportProblem.None) return new Result(to, 0, 0, 1, problem);

        var top = new Group { Id = Guid.NewGuid(), Name = TopName(), Options = SharesNothing };
        var result = Merge(to, found, top, null, cancel, lines);
        return found.Count == 0 ? result with { Unreadable = 1 } : result;

        string TopName()
        {
            var date = (day ?? DateOnly.FromDateTime(DateTime.Now)).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var name = $"匯入 {Clean.Text(Path.GetFileName(fileName), 80)} {date}";
            var taken = to.Groups.Where(g => g.Parent is null).Select(g => g.Name).ToHashSet();
            var free = name;
            for (var n = 2; taken.Contains(free); n++) free = $"{name} ({n})";
            return free;
        }
    }

    /// <summary>
    /// Puts what was found into the list. With <paramref name="top"/> under that new group, keeping the groups of the file;
    /// without it into <paramref name="into"/>, and then each host is set to share nothing itself.
    /// </summary>
    private static Result Merge(Inventory to, List<Found> found, Group? top, Guid? into, CancellationToken cancel, List<PreviewLine>? lines)
    {
        var hosts = to.Hosts.ToList();
        var groups = to.Groups.ToList();
        var accounts = to.Accounts.ToList();
        var seen = hosts.Select(h => Key(h.Protocol, h.Address, h.RealPort)).ToHashSet();
        var listed = seen.ToHashSet();
        var (added, known, over, unreadable) = (0, 0, 0, 0);
        var made = new Dictionary<(Guid, string), Guid>();
        var secretless = new Dictionary<(Protocol, string, string), Guid>();
        foreach (var a in accounts.Where(a => a.Secret is null)) secretless.TryAdd(AccountKey(a.Protocol, a.Domain, a.User), a.Id);
        foreach (var one in found)
        {
            Check(cancel);
            var host = new Host { Id = Guid.NewGuid(), Name = one.Name, Address = one.Address, Port = one.Port, Protocol = one.Protocol, Note = one.Note, Tags = one.Tags };
            if (one.Unusable) { unreadable++; Say(host, LineState.Unusable); continue; }
            var key = Key(host.Protocol, host.Address, host.RealPort);
            if (!seen.Add(key)) { known++; Say(host, listed.Contains(key) ? LineState.InList : LineState.Twice); continue; }
            if (hosts.Count >= MostHosts) { over++; Say(host, LineState.Full); continue; }
            if (added++ == 0 && top is not null) groups.Add(top);
            var group = top is null ? into : GroupFor(one.Groups);
            hosts.Add(host with { Group = group, Account = AccountFor(one.User, one.Protocol), Options = top is null ? SharesNothing : null });
            if (groups.Count > MostGroupsInAll) return new Result(to, 0, 0, 1, ImportProblem.TooLarge);
            Say(host, LineState.New);
        }
        if (added == 0) return new Result(to, 0, known, unreadable, OverLimit: over);
        return new Result(to with { Hosts = hosts, Groups = groups, Accounts = accounts }, added, known, unreadable, OverLimit: over);

        void Say(Host host, LineState state) => lines?.Add(new PreviewLine(host.Id, host.Name, host.Address, host.RealPort, host.Protocol, "", state));

        // The names come cleaned from the readers, once each.
        Guid GroupFor(IReadOnlyList<string> names)
        {
            var parent = top!.Id;
            var depth = 0;
            foreach (var name in names)
            {
                if (name.Length == 0) continue;
                if (depth++ >= MostGroups || groups.Count > MostGroupsInAll) break;
                if (!made.TryGetValue((parent, name), out var id))
                {
                    made[(parent, name)] = id = Guid.NewGuid();
                    groups.Add(new Group { Id = id, Name = name, Parent = parent, Place = PlaceOf(name) });
                }
                parent = id;
            }
            return parent;
        }

        static (Protocol, string, string) AccountKey(Protocol protocol, string domain, string user) =>
            (protocol, domain.ToUpperInvariant(), Account.UserIsCaseSensitive(protocol) ? user : user.ToUpperInvariant());

        Guid? AccountFor(string user, Protocol protocol)
        {
            if (user.Length == 0) return null;
            var (domain, name) = protocol == Protocol.Rdp && user.IndexOf('\\') is > 0 and var at
                ? (user[..at], user[(at + 1)..]) : ("", user);
            var key = AccountKey(protocol, domain, name);
            if (!secretless.TryGetValue(key, out var id))
            {
                secretless[key] = id = Guid.NewGuid();
                accounts.Add(new Account { Id = id, Name = user, User = name, Domain = domain, Protocol = protocol });
            }
            return id;
        }
    }

    /// <summary>For the tests: called at each place where a running import can be ended, on its thread.</summary>
    [ThreadStatic] internal static Action? BeforeCheck;

    private static void Check(CancellationToken cancel)
    {
        BeforeCheck?.Invoke();
        cancel.ThrowIfCancellationRequested();
    }

    private static HostOptions SharesNothing => new() { Clipboard = false, Drives = "", Printers = false, SerialPorts = false, SmartCards = false };

    private static List<Found> TooLargeTable(out ImportProblem problem)
    {
        problem = ImportProblem.TooLarge;
        return [];
    }

    internal static string Key(Protocol protocol, string address, int port) => $"{protocol} {address.ToLowerInvariant()} {port}";
    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>A guess from the name, which the person sees and can change.</summary>
    private static Place PlaceOf(string name) =>
        name.Contains("正式", StringComparison.Ordinal) || Same(name, "production") || Same(name, "prod") ? Place.Production
        : name.Contains("測試", StringComparison.Ordinal) || name.Contains("驗收", StringComparison.Ordinal) || Same(name, "test") || Same(name, "uat") ? Place.Test
        : name.Contains("開發", StringComparison.Ordinal) || Same(name, "dev") ? Place.Development : Place.None;

    private static string Decode(byte[] file)
    {
        if (file is [0xFF, 0xFE, ..]) return Encoding.Unicode.GetString(file, 2, file.Length - 2);
        var start = file is [0xEF, 0xBB, 0xBF, ..] ? 3 : 0;
        try { return new UTF8Encoding(false, true).GetString(file, start, file.Length - start); }
        catch (DecoderFallbackException)
        {
            // Excel on a Chinese Windows writes this.
            return CodePagesEncodingProvider.Instance.GetEncoding(950)!.GetString(file);
        }
    }

    private static Found? Rdp(string name, string text)
    {
        string address = "", user = "", domain = "";
        var port = 0;
        foreach (var line in text.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (line.Split(':', 3) is not [var key, _, var value]) continue;
            switch (key.ToLowerInvariant())
            {
                case "full address": address = value.Trim(); break;
                case "server port": _ = int.TryParse(value, out port); break;
                case "username": user = value.Trim(); break;
                case "domain": domain = value.Trim(); break;
            }
        }
        if (domain.Length > 0 && user.Length > 0 && !user.Contains('\\')) user = $"{domain}\\{user}";
        return Make(name, address, port, Protocol.Rdp, [], user, "");
    }

    private static Found? Make(string name, string address, int port, Protocol protocol, IReadOnlyList<string> groups, string user, string note)
    {
        if (Address.Split(address) is not { } parts) return null;
        if (parts.Port != 0) port = parts.Port;
        if (port is < 0 or > 65535) return null;
        return new Found(Short(name) is { Length: > 0 } given ? given : parts.Host, parts.Host, port, protocol, groups, Short(user), Short(note));
    }

    private static string Short(string text) => Clean.Text(text);

    private static readonly (string Field, string[] Names)[] Columns =
    [
        ("name", ["名稱", "主機名稱", "主機", "name", "host name", "title"]), ("address", ["位址", "地址", "ip", "ip位址", "address", "host", "hostname", "server"]),
        ("protocol", ["協定", "連線方式", "類型", "protocol", "type"]), ("port", ["連接埠", "埠", "port"]), ("group", ["群組", "資料夾", "分類", "group", "folder"]),
        ("user", ["帳號", "使用者", "user", "username", "account"]), ("note", ["備註", "說明", "note", "comment", "description"]), ("tags", ["標籤", "tag", "tags"]),
    ];

    /// <param name="pasted">
    /// Text from the clipboard, which may have no line with the names of the columns: then it is the name and the address,
    /// or the address alone.
    /// </param>
    private static List<Found> Table(string text, CancellationToken cancel, Protocol fallback, bool pasted, out ImportProblem problem)
    {
        problem = ImportProblem.None;
        var rows = Rows(text);
        var found = new List<Found>();
        if (rows.Count > MostRows + 1) return TooLargeTable(out problem);
        if (rows.Count == 0) return found;
        var at = ColumnsOf(rows[0]);
        var named = at.ContainsKey("address") && (!pasted || at.Count >= 2 || rows[0].Count == 1);
        if (!named && !pasted) return found;
        foreach (var row in rows.Skip(named ? 1 : 0).Where(r => r.Any(c => c.Trim().Length > 0)))
        {
            Check(cancel);
            string Cell(int i) => i < row.Count ? Export.Unmarked(row[i].Trim()).Trim() : "";
            string Field(string name) => named ? at.TryGetValue(name, out var i) ? Cell(i) : ""
                : name == "name" && row.Count > 1 ? Cell(0) : name == "address" ? Cell(row.Count > 1 ? 1 : 0) : "";
            Protocol? protocol = Field("protocol").ToLowerInvariant() switch { "" => fallback, "rdp" => Protocol.Rdp, "ssh" => Protocol.Ssh, "vnc" => Protocol.Vnc, _ => null };
            var port = 0;
            var good = Field("port") is "" || int.TryParse(Field("port"), out port);
            var groups = Field("group").Split(['/', '\\'], MostGroups + 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Take(MostGroups).Select(Short).ToArray();
            if (good && protocol is { } p && Make(Field("name"), Field("address"), port, p, groups, Field("user"), Field("note")) is { } one)
                found.Add(one with { Tags = Field("tags").Split(';') });
            else found.Add(Unusable(Field("name"), Field("address")));
        }
        return found;
    }

    private static Dictionary<string, int> ColumnsOf(List<string> header)
    {
        var at = new Dictionary<string, int>();
        for (var i = 0; i < header.Count; i++)
            foreach (var (field, names) in Columns)
                if (names.Contains(header[i].Trim().ToLowerInvariant())) at.TryAdd(field, i);
        return at;
    }

    /// <summary>Takes a table with commas, semicolons or tabs apart. Text in quotes can have line ends in it.</summary>
    private static List<List<string>> Rows(string text)
    {
        var firstLine = text.AsSpan(0, text.IndexOf('\n') is >= 0 and var end ? end : text.Length);
        var separator = firstLine.Contains('\t') ? '\t' : firstLine.Contains(',') || !firstLine.Contains(';') ? ',' : ';';
        var rows = new List<List<string>> { new() };
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '"') cell.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"' && cell.Length == 0) quoted = true;
            else if (c == separator || c == '\n')
            {
                rows[^1].Add(cell.ToString().TrimEnd('\r'));
                cell.Clear();
                if (c == '\n')
                {
                    // One row more than the limit is enough to say that there are too many.
                    if (rows.Count > MostRows + 1) return rows;
                    rows.Add([]);
                }
            }
            else cell.Append(c);
        }
        rows[^1].Add(cell.ToString());
        // The end of the last line is not one more line.
        if (rows.Count > 1 && rows[^1] is [""]) rows.RemoveAt(rows.Count - 1);
        return rows;
    }
}

public static class Address
{
    /// <summary>Splits "name:port". Null for anything that is not the name or number of a computer.</summary>
    public static (string Host, int Port)? Split(string text)
    {
        text = text.Trim();
        var port = 0;
        if (text.StartsWith('[') && text.IndexOf(']') is > 0 and var close)
        {
            if (text.Length > close + 1 && (text[close + 1] != ':' || !IsPort(text[(close + 2)..], out port))) return null;
            text = text[1..close];
        }
        else if (text.IndexOf(':') is >= 0 and var colon && colon == text.LastIndexOf(':'))
        {
            if (!IsPort(text[(colon + 1)..], out port)) return null;
            text = text[..colon];
        }
        if (text.Length is 0 or > 253 || text[0] == '-') return null;
        // The person approves an address by reading it. So a number has only its usual form, and a name has no letters that
        // look like others or change the direction of the text.
        if (text.Contains(':')) return IPAddress.TryParse(text, out var six) && six.AddressFamily == AddressFamily.InterNetworkV6 ? (six.ToString(), port) : null;
        if (!text.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') || Uri.CheckHostName(text) == UriHostNameType.Unknown) return null;
        var last = text.TrimEnd('.').Split('.')[^1];
        var isNumber = last.All(char.IsAsciiDigit) || last.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        return !isNumber || IPAddress.TryParse(text, out var four) && four.ToString() == text ? (text, port) : null;
    }

    private static bool IsPort(string text, out int port) => int.TryParse(text, System.Globalization.NumberStyles.None, null, out port) && port is > 0 and <= 65535;
}

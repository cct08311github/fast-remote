using System.Net;
using System.Net.Sockets;
using System.Text;

namespace FastRemote.Core;

/// <summary>Reads lists of hosts that other programs wrote. Passwords in them are never read.</summary>
public static class Import
{
    private const int MostHosts = 5000;

    public sealed record Result(Inventory Inventory, int Added, int Known, int Unreadable);

    private sealed record Found(string Name, string Address, int Port, Protocol Protocol, string Group, string User, string Note);

    /// <summary>
    /// Adds the hosts of a file to the inventory. Hosts with an address that is already there are left as they are. The new
    /// ones have an account without a password, or none.
    /// </summary>
    public static Result Add(Inventory to, string fileName, byte[] file)
    {
        var text = Decode(file);
        var unreadable = 0;
        List<Found> found = Path.GetExtension(fileName).Equals(".rdp", StringComparison.OrdinalIgnoreCase)
            ? [.. new[] { Rdp(Path.GetFileNameWithoutExtension(fileName), text) }.OfType<Found>()]
            : Table(text, out unreadable);
        if (found.Count == 0 && unreadable == 0) unreadable = 1;

        var hosts = to.Hosts.ToList();
        var groups = to.Groups.ToList();
        var accounts = to.Accounts.ToList();
        var seen = hosts.Select(h => Key(h.Protocol, h.Address, h.RealPort)).ToHashSet();
        var (added, known) = (0, 0);
        foreach (var one in found)
        {
            var host = new Host { Id = Guid.NewGuid(), Name = one.Name, Address = one.Address, Port = one.Port, Protocol = one.Protocol, Note = one.Note };
            if (hosts.Count >= MostHosts || !seen.Add(Key(host.Protocol, host.Address, host.RealPort))) { known++; continue; }
            hosts.Add(host with { Group = GroupFor(one.Group), Account = AccountFor(one.User, one.Protocol) });
            added++;
        }
        return new Result(to with { Hosts = hosts, Groups = groups, Accounts = accounts }, added, known, unreadable);

        Guid? GroupFor(string path)
        {
            Guid? parent = null;
            foreach (var name in path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Short).Where(n => n.Length > 0).Take(8))
            {
                var group = groups.FirstOrDefault(g => g.Parent == parent && g.Name == name);
                if (group is null) groups.Add(group = new Group { Id = Guid.NewGuid(), Name = name, Parent = parent, Place = PlaceOf(name) });
                parent = group.Id;
            }
            return parent;
        }

        Guid? AccountFor(string user, Protocol protocol)
        {
            if (user.Length == 0) return null;
            var (domain, name) = user.IndexOf('\\') is > 0 and var at ? (user[..at], user[(at + 1)..]) : ("", user);
            var account = accounts.FirstOrDefault(a => a.Protocol == protocol && a.Secret is null && Same(a.User, name) && Same(a.Domain, domain));
            if (account is null) accounts.Add(account = new Account { Id = Guid.NewGuid(), Name = user, User = name, Domain = domain, Protocol = protocol });
            return account.Id;
        }
    }

    private static string Key(Protocol protocol, string address, int port) => $"{protocol} {address.ToLowerInvariant()} {port}";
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
        return Make(name, address, port, Protocol.Rdp, "", user, "");
    }

    private static Found? Make(string name, string address, int port, Protocol protocol, string group, string user, string note)
    {
        if (Address.Split(address) is not { } parts) return null;
        if (parts.Port != 0) port = parts.Port;
        if (port is < 0 or > 65535) return null;
        return new Found(Short(name) is { Length: > 0 } given ? given : parts.Host, parts.Host, port, protocol, group, Short(user), Short(note));
    }

    private static string Short(string text)
    {
        var clean = new string([.. text.Trim().Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)]);
        return clean.Length > 200 ? clean[..200] : clean;
    }

    private static readonly (string Field, string[] Names)[] Columns =
    [
        ("name", ["名稱", "主機名稱", "主機", "name", "host name", "title"]), ("address", ["位址", "地址", "ip", "ip位址", "address", "host", "hostname", "server"]),
        ("protocol", ["協定", "連線方式", "類型", "protocol", "type"]), ("port", ["連接埠", "埠", "port"]), ("group", ["群組", "資料夾", "分類", "group", "folder"]),
        ("user", ["帳號", "使用者", "user", "username", "account"]), ("note", ["備註", "說明", "note", "comment", "description"]),
    ];

    private static List<Found> Table(string text, out int unreadable)
    {
        unreadable = 0;
        var rows = Rows(text);
        var found = new List<Found>();
        if (rows.Count == 0) return found;
        var at = new Dictionary<string, int>();
        for (var i = 0; i < rows[0].Count; i++)
            foreach (var (field, names) in Columns)
                if (names.Contains(rows[0][i].Trim().ToLowerInvariant())) at.TryAdd(field, i);
        if (!at.ContainsKey("address")) return found;
        foreach (var row in rows.Skip(1).Where(r => r.Any(c => c.Trim().Length > 0)))
        {
            string Field(string name) => at.TryGetValue(name, out var i) && i < row.Count ? row[i].Trim() : "";
            Protocol? protocol = Field("protocol").ToLowerInvariant() switch { "" or "rdp" => Protocol.Rdp, "ssh" => Protocol.Ssh, "vnc" => Protocol.Vnc, _ => null };
            var port = 0;
            var good = Field("port") is "" || int.TryParse(Field("port"), out port);
            if (good && protocol is { } p && Make(Field("name"), Field("address"), port, p, Field("group"), Field("user"), Field("note")) is { } one) found.Add(one);
            else unreadable++;
        }
        return found;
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
                if (c == '\n') rows.Add([]);
            }
            else cell.Append(c);
        }
        rows[^1].Add(cell.ToString());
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

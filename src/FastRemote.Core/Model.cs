using System.Text.Json.Serialization;

namespace FastRemote.Core;

[JsonConverter(typeof(JsonStringEnumConverter<Protocol>))]
public enum Protocol { Rdp, Ssh, Vnc }

/// <summary>What kind of place a host is. It decides the color, and what needs a second look before it happens.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<Place>))]
public enum Place { None, Production, Test, Development }

public sealed record Host
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string Address { get; init; }
    public Protocol Protocol { get; init; }
    /// <summary>0 for the usual port of the protocol.</summary>
    public int Port { get; init; }
    public Guid? Group { get; init; }
    /// <summary>The account to sign in with. Null takes the one of the group.</summary>
    public Guid? Account { get; init; }
    public string Note { get; init; } = "";
    public bool Favorite { get; init; }
    public string? KeyFile { get; init; }
    /// <summary>Where and with which account the person allowed a saved password to go. See <see cref="Inventory.MaySendPassword"/>.</summary>
    public string? Allowed { get; init; }

    [JsonIgnore]
    public int RealPort => Port != 0 ? Port : Protocol switch { Protocol.Rdp => 3389, Protocol.Ssh => 22, _ => 5900 };
}

public sealed record Group
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public Guid? Parent { get; init; }
    public Guid? Account { get; init; }
    public Place Place { get; init; }
}

public sealed record Account
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required string User { get; init; }
    public string Domain { get; init; } = "";
    /// <summary>The encrypted password, or null to ask every time.</summary>
    public byte[]? Secret { get; init; }
    /// <summary>A server has refused the password. It is not sent again until the person types a new one, also after a restart.</summary>
    public bool Refused { get; init; }
    /// <summary>An account is for one protocol, so that a Windows password never goes to an SSH or VNC server.</summary>
    public Protocol Protocol { get; init; }
}

public sealed record KnownServer(string Host, int Port, string Kind, string Fingerprint)
{
    public bool IsAt(string host, int port) => Port == port && string.Equals(Host, host, StringComparison.OrdinalIgnoreCase);
}

/// <summary>What the list says about the identity that a server showed.</summary>
public enum ServerState { New, Known, Changed }

/// <summary>What became of a sign-in with a saved password that waited for the person.</summary>
public enum SavedSend { Go, Gone, StartAgain }

/// <summary>Everything that is kept: the hosts, how they are grouped, the accounts and the SSH servers that were accepted.</summary>
public sealed record Inventory
{
    public IReadOnlyList<Host> Hosts { get; init; } = [];
    public IReadOnlyList<Group> Groups { get; init; } = [];
    public IReadOnlyList<Account> Accounts { get; init; } = [];
    public IReadOnlyList<KnownServer> Servers { get; init; } = [];

    /// <summary>Something else changed the file, and the person has not yet said that the addresses are right.</summary>
    public bool Doubted { get; init; }

    /// <summary>The group of the host, the group around that one, and so on. A circle in the file ends the walk.</summary>
    public IEnumerable<Group> GroupsOf(Host host)
    {
        var seen = new HashSet<Guid>();
        for (var next = host.Group; next is { } id && seen.Add(id);)
        {
            if (Groups.FirstOrDefault(g => g.Id == id) is not { } group) yield break;
            yield return group;
            next = group.Parent;
        }
    }

    /// <summary>The account that signs in at this host. An account for another protocol is never used.</summary>
    public Account? AccountOf(Host host)
    {
        var id = host.Account ?? GroupsOf(host).Select(g => g.Account).FirstOrDefault(a => a is not null);
        return Accounts.FirstOrDefault(a => a.Id == id && a.Protocol == host.Protocol);
    }

    /// <summary>
    /// A saved password only goes to an address that the person has seen together with the account. When either changes,
    /// also through a group or an import, this is false until the person has looked again.
    /// </summary>
    public bool MaySendPassword(Host host) => host.Allowed is { } allowed && allowed == AllowanceFor(host);

    public string? AllowanceFor(Host host) => AccountOf(host) is { } account ? $"{host.Protocol} {host.Address.ToLowerInvariant()} {host.RealPort} {account.Id}" : null;

    /// <summary>
    /// Stores a password that was typed for one host, with its account, and allows that host. Nobody was asked about this
    /// password for the other hosts of the account, so each of them asks before it is sent there.
    /// </summary>
    public Inventory WithTypedPassword(Account account, Guid host)
    {
        if (Hosts.All(h => h.Id != host)) return this;
        var accounts = Accounts.Any(a => a.Id == account.Id) ? Accounts.Select(a => a.Id == account.Id ? account : a) : Accounts.Append(account);
        var next = this with { Accounts = [.. accounts] };
        // The host gets the account only when it does not have it already, by itself or by its group.
        next = next with { Hosts = [.. next.Hosts.Select(h => h.Id == host && next.AccountOf(h)?.Id != account.Id ? h with { Account = account.Id } : h)] };
        // Also what was allowed before for a host that has another account now, and could get this one back.
        bool IsOfAccount(Host h) => next.AccountOf(h)?.Id == account.Id || h.Allowed?.EndsWith($" {account.Id}", StringComparison.Ordinal) == true;
        return next with { Hosts = [.. next.Hosts.Select(h => h.Id == host ? h with { Allowed = next.AllowanceFor(h) } : IsOfAccount(h) ? h with { Allowed = null } : h)] };
    }

    public ServerState StateOf(KnownServer server)
    {
        var there = Servers.Where(s => s.IsAt(server.Host, server.Port)).ToArray();
        return there.Length == 0 ? ServerState.New : there.All(s => s.Kind == server.Kind && s.Fingerprint == server.Fingerprint) ? ServerState.Known : ServerState.Changed;
    }

    /// <summary>Adds an accepted server. One that is listed already, or that has another identity there, changes nothing.</summary>
    public Inventory WithServer(KnownServer server) => StateOf(server) == ServerState.New ? this with { Servers = [.. Servers, server] } : this;

    public Inventory WithoutServers(string host, int port) => this with { Servers = [.. Servers.Where(s => !s.IsAt(host, port))] };

    /// <summary>The list has two identities for this address, and only the person can tell which is right.</summary>
    public bool HasTwoServers(string host, int port) => Servers.Where(s => s.IsAt(host, port)).Select(s => (s.Kind, s.Fingerprint)).Distinct().Count() > 1;

    /// <summary>One server that is listed twice becomes one. Two different identities both stay.</summary>
    public Inventory WithoutRepeatedServers()
    {
        var once = Servers.DistinctBy(s => (s.Host.ToLowerInvariant(), s.Port, s.Kind, s.Fingerprint)).ToArray();
        return once.Length == Servers.Count ? this : this with { Servers = once };
    }

    /// <summary>
    /// Whether the saved password of <paramref name="account"/> may still go out for a host as it was when the attempt
    /// began. A question can have been open for a long time.
    /// </summary>
    public SavedSend StillSend(Host then, Account account)
    {
        if (Hosts.FirstOrDefault(h => h.Id == then.Id) is not { } now) return SavedSend.Gone;
        return now.Protocol == then.Protocol && now.Address == then.Address && now.RealPort == then.RealPort && AccountOf(now)?.Id == account.Id && MaySendPassword(now)
            ? SavedSend.Go : SavedSend.StartAgain;
    }

    public Place PlaceOf(Host host) => GroupsOf(host).Select(g => g.Place).FirstOrDefault(p => p != Place.None);

    public string PathOf(Host host) => string.Join(" / ", GroupsOf(host).Select(g => g.Name).Reverse());
}

[JsonSourceGenerationOptions(WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Inventory))]
internal sealed partial class InventoryJson : JsonSerializerContext;

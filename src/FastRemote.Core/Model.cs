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

public sealed record KnownServer(string Host, int Port, string Kind, string Fingerprint);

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

    public Place PlaceOf(Host host) => GroupsOf(host).Select(g => g.Place).FirstOrDefault(p => p != Place.None);

    public string PathOf(Host host) => string.Join(" / ", GroupsOf(host).Select(g => g.Name).Reverse());
}

[JsonSourceGenerationOptions(WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Inventory))]
internal sealed partial class InventoryJson : JsonSerializerContext;

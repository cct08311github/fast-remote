using System.Collections.Concurrent;

namespace FastRemote.Ssh;

/// <summary>What a server showed to prove who it is.</summary>
public sealed record HostKey(string Host, int Port, string Kind, string Fingerprint);

/// <summary>The servers that the person has accepted. Another key at the same address is never accepted here.</summary>
public sealed class HostKeys(IEnumerable<HostKey> known)
{
    private readonly ConcurrentDictionary<string, HostKey> _known = new(known.Select(k => KeyValuePair.Create(Address(k), k)));

    public IReadOnlyCollection<HostKey> All => [.. _known.Values];

    public KeyCheck Check(HostKey shown) =>
        !_known.TryGetValue(Address(shown), out var known) ? KeyCheck.New
        : known.Kind == shown.Kind && known.Fingerprint == shown.Fingerprint ? KeyCheck.Known : KeyCheck.Changed;

    /// <summary>The key that belongs to this address, or null when nobody has accepted one yet.</summary>
    public HostKey? Find(string host, int port) => _known.GetValueOrDefault(Address(new HostKey(host, port, "", "")));

    public void Accept(HostKey key)
    {
        if (!_known.TryAdd(Address(key), key) && Check(key) != KeyCheck.Known)
            throw new InvalidOperationException("Another key is known for this address.");
    }

    /// <summary>Only for when the person says that the server was reinstalled.</summary>
    public void Forget(string host, int port) => _known.TryRemove(Address(new HostKey(host, port, "", "")), out _);

    private static string Address(HostKey key) => $"{key.Host.ToLowerInvariant()}\n{key.Port}";
}

public enum KeyCheck { New, Known, Changed }

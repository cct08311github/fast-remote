using System.Net;
using System.Net.NetworkInformation;

namespace FastRemote.Core;

/// <summary>
/// Whether an address is this computer, told without asking any name server. Only to explain a connection that has failed:
/// a loopback address with another port is often a tunnel to another host, which works.
/// </summary>
public static class ThisComputer
{
    public static bool Is(string address)
    {
        try
        {
            var names = IPGlobalProperties.GetIPGlobalProperties();
            return Is(address, [Environment.MachineName, names.HostName], names.DomainName,
                NetworkInterface.GetAllNetworkInterfaces().SelectMany(i => i.GetIPProperties().UnicastAddresses).Select(a => a.Address));
        }
        // Then nothing is explained.
        catch (NetworkInformationException) { return false; }
    }

    public static bool Is(string address, IEnumerable<string> names, string domain, IEnumerable<IPAddress> own)
    {
        var text = address.Trim().TrimEnd('.');
        if (IPAddress.TryParse(text, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            // The number of the interface does not have to be written.
            return IPAddress.IsLoopback(ip) || own.Any(a => a.AddressFamily == ip.AddressFamily && a.GetAddressBytes().SequenceEqual(ip.GetAddressBytes()));
        }
        bool Same(string name) => text.Equals(name, StringComparison.OrdinalIgnoreCase);
        return Same("localhost") || text.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || names.Any(n => n.Length > 0 && (Same(n) || domain.Length > 0 && Same($"{n}.{domain}")));
    }
}

/// <summary>
/// The addresses that only mean something on the computer that uses them. A process in a container cannot reach them, so no
/// connection is started to one.
/// </summary>
public static class LoopbackRule
{
    /// <summary>Whether the address says so by itself, without asking any name server.</summary>
    public static bool IsWritten(string address)
    {
        var text = address.Trim().TrimEnd('.');
        if (text.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        // Also with the brackets of IPv6.
        return IPAddress.TryParse(text, out var ip) && Is(ip);
    }

    /// <summary>For a name: whether every address that was looked up for it is one. Without any it is not.</summary>
    public static bool IsAll(IReadOnlyList<IPAddress> addresses) => addresses.Count > 0 && addresses.All(Is);

    /// <summary>
    /// Whether a connection from a container that never was signed in ended without any connection (260, 516, 520) because
    /// the address is this computer. The computer is only asked when the rest fits.
    /// </summary>
    public static bool IsOwnUnreached(int code, bool wasIn, bool isContained, Func<bool> isThisComputer) =>
        !wasIn && code is 260 or 516 or 520 && isContained && isThisComputer();

    private static bool Is(IPAddress ip) => IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip);
}

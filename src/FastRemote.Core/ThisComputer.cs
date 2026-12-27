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

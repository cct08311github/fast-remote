using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using static SandboxTry.Native;

namespace SandboxTry;

/// <summary>AppContainer profiles, their capabilities and the exemption for loopback on the test computer.</summary>
internal static unsafe class Containers
{
    public static nint Sid(string profile)
    {
        nint sid;
        var result = DeriveAppContainerSidFromAppContainerName(profile, &sid);
        return result == 0 ? sid : throw new Win32Exception(result, $"DeriveAppContainerSidFromAppContainerName {profile}: 0x{result:X8}");
    }

    /// <summary>The well-known ones by their SID, "Capability SID Constants", the others by their name.</summary>
    public static nint Capability(string name)
    {
        var number = name switch { "internetClient" => 1, "privateNetworkClientServer" => 3, "enterpriseAuthentication" => 8, _ => 0 };
        if (number != 0) return Tokens.Sid($"S-1-15-3-{number}");
        nint* groups, capabilities;
        uint groupCount, capabilityCount;
        Tokens.Win(DeriveCapabilitySidsFromName(name, &groups, &groupCount, &capabilities, &capabilityCount), "DeriveCapabilitySidsFromName " + name);
        var sid = capabilities[0];
        for (var i = 0; i < groupCount; i++) LocalFree(groups[i]);
        LocalFree((nint)groups);
        LocalFree((nint)capabilities);
        return sid;
    }

    /// <summary>Makes the profile, or takes the one that is there. Returns its SID as text.</summary>
    public static string Create(string profile)
    {
        const int alreadyThere = unchecked((int)0x800700B7);
        nint sid;
        var result = CreateAppContainerProfile(profile, profile, "Throwaway experiment of FastRemote", null, 0, &sid);
        if (result != 0 && result != alreadyThere) throw new Win32Exception(result, $"CreateAppContainerProfile {profile}: 0x{result:X8}");
        return Tokens.SidText(Sid(profile));
    }

    public static void Delete(string profile)
    {
        var result = DeleteAppContainerProfile(profile);
        Console.WriteLine($"DeleteAppContainerProfile {profile}: 0x{result:X8}");
    }

    public static string Run(string program, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
        var errors = process.StandardError.ReadToEndAsync();
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit(30_000);
        return $"{Path.GetFileName(program)} {string.Join(' ', arguments)}: exit {(process.HasExited ? process.ExitCode.ToString() : "none")} {Report.Clean(text.Trim())} {Report.Clean(errors.Result.Trim())}";
    }

    /// <summary>Only for the test computer: lets the container reach this computer itself. Needs an administrator.</summary>
    public static string Loopback(bool add, string sid) => Run(Path.Combine(Environment.SystemDirectory, "CheckNetIsolation.exe"), "LoopbackExempt", add ? "-a" : "-d", $"-p={sid}");

    /// <summary>The first IPv4 address of a network card that has a gateway.</summary>
    public static IPAddress? OwnAddress() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Count)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses.Select(a => a.Address))
        .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a) && a.GetAddressBytes()[0] != 169);
}

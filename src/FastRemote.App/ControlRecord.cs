using System.Runtime.Versioning;
using Microsoft.Win32;

namespace FastRemote.App;

/// <summary>
/// Where the Remote Desktop control reads which certificate of a server the person accepted: CertHash, the SHA-256 of it,
/// under the name of the server, without a port. With the checked certificate there, the control does not ask again and does
/// not take another one. The key is the person's own, which a process of low integrity cannot write; its rights stay as
/// they are.
/// </summary>
/// <remarks>
/// One value for each name: two ports of one name share it. It is written right before each start. When a second one starts
/// before the first control has read it, the first finds a certificate that it was not given, and Windows warns or ends the
/// connection; connecting again writes it again. An address that is IPv6 has not been measured.
/// </remarks>
[SupportedOSPlatform("windows")]
internal static class ControlRecord
{
    private const string Servers = @"Software\Microsoft\Terminal Server Client\Servers\";

    public static void Write(string host, string fingerprint)
    {
        // It would name another key, below this one.
        if (host.Contains('\\')) throw new IOException("The address cannot be the name of a server.");
        using var key = Registry.CurrentUser.CreateSubKey(Servers + host);
        key.SetValue("CertHash", Convert.FromHexString(fingerprint), RegistryValueKind.Binary);
    }
}

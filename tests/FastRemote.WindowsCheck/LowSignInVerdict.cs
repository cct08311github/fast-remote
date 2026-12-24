namespace FastRemote.WindowsCheck;

/// <summary>
/// Whether the unchanged product was turned away by the one limit that lets the changed build stand in for it: the server
/// refuses a client whose serverSelectedProtocol is not the protocol that was negotiated, and the product does not
/// negotiate. Anything else is a failure of the product, or cannot be told from one.
///
/// FreeRDP 3.33.1 writes no line for that refusal: libfreerdp/core/gcc.c, gcc_read_client_core_data, just returns FALSE.
/// So it is told by what is written around it, with com.freerdp.core at TRACE (tools/nla-server.sh). The server begins to
/// read the client's core data, "Processing block CS_CORE", which it reaches only after CredSSP has been passed; it reads
/// no further block and does not get to "Received EarlyCapabilityFlags"; and peer.c says that
/// rdp_server_accept_mcs_connect_initial() failed. In that function every other way out before those capabilities writes
/// a line of its own (a length or a desktop size that is wrong, a name that cannot be read), or is a lack of memory.
/// </summary>
internal static class LowSignInVerdict
{
    private const string CoreData = "Processing block CS_CORE [", Failed = "rdp_server_accept_mcs_connect_initial() fail";
    private static readonly string[] OtherReasons = ["Processing block ", "Received EarlyCapabilityFlags", "invalid length", "Invalid Desktop", "failed to convert"];

    /// <param name="serverLog">What the server has written since the program was started.</param>
    /// <param name="relayed">The program began with TLS, the server took the relay's negotiation, and it closed first.</param>
    public static bool IsNotNegotiated(string serverLog, bool relayed)
    {
        if (!relayed || serverLog.Contains("client authentication failure", StringComparison.Ordinal)) return false;
        var at = serverLog.LastIndexOf(CoreData, StringComparison.Ordinal);
        if (at < 0) return false;
        var after = serverLog[(at + CoreData.Length)..];
        var end = after.IndexOf(Failed, StringComparison.Ordinal);
        return end >= 0 && !OtherReasons.Any(after[..end].Contains);
    }

    /// <summary>The answers that are meant, looked at before every run. Returns what is wrong.</summary>
    public static List<string> Test()
    {
        const string core = "[TRACE][com.freerdp.core] - Processing block CS_CORE [0xc001]\n";
        const string failed = "[ERROR][com.freerdp.core.peer] - CONNECTION_STATE_MCS_CREATE_REQUEST - rdp_server_accept_mcs_connect_initial() fail\n";
        const string warning = "[WARN][com.freerdp.core] - [gcc_read_client_core_data]: clientProductId != 1\n";
        (string Name, string Log, bool Relayed, bool Expected)[] cases =
        [
            ("the refusal", core + failed, true, true),
            ("the refusal after a warning that ends nothing", core + warning + failed, true, true),
            ("the relay did not see it that way", core + failed, false, false),
            ("nothing in the log", "", true, false),
            ("a wrong password", "[ERROR][com.freerdp.core.transport] - client authentication failure\n", true, false),
            ("a failure before the core data", failed, true, false),
            ("no failure told", core, true, false),
            ("a failure in a later block", core + "Processing block CS_SECURITY [0xc002]\n" + failed, true, false),
            ("a failure after the core data", core + "Received EarlyCapabilityFlags=x\n" + failed, true, false),
            ("core data that is too short", core + "[WARN][com.freerdp.core] - [gcc] invalid length, got 1, require at least 4\n" + failed, true, false),
        ];
        return [.. cases.Where(c => IsNotNegotiated(c.Log, c.Relayed) != c.Expected).Select(c => c.Name)];
    }
}

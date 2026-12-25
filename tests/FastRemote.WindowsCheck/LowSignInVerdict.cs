using System.Text.RegularExpressions;

namespace FastRemote.WindowsCheck;

/// <summary>
/// Whether the unchanged product was turned away by the one limit that lets the changed build stand in for it: this server
/// cannot go on with a client that does not negotiate, and the product does not. Anything else is a failure of the
/// product, or cannot be told from one. The limit shows in one of two ways.
///
/// After CredSSP the program sends its X.224 connection request inside TLS, where FreeRDP expects MCS data: seen on
/// Windows as "tpdu got code 0xe0 expected X224_TPDU_DATA" in CONNECTION_STATE_MCS_CREATE_REQUEST. That state is
/// reached, in peer.c of FreeRDP 3.33.1, only after rdp_server_accept_nego with CredSSP and the Logon callback succeeded.
///
/// Or the server refuses a client whose serverSelectedProtocol is not the protocol that was negotiated. FreeRDP 3.33.1 writes no line for that refusal: libfreerdp/core/gcc.c, gcc_read_client_core_data, just returns FALSE.
/// So it is told by what is written around it, with com.freerdp.core at TRACE (tools/nla-server.sh). The server begins to
/// read the client's core data, "Processing block CS_CORE", which it reaches only after CredSSP has been passed; it reads
/// no further block and does not get to "Received EarlyCapabilityFlags"; and peer.c says that
/// rdp_server_accept_mcs_connect_initial() failed. In that function every other way out before those capabilities writes
/// a line of its own (a length or a desktop size that is wrong, a name that cannot be read), or is a lack of memory, or an
/// unknown postBeta2ColorDepth or colorDepth, which is refused without a line as well. The product is not known to send one.
/// </summary>
internal static class LowSignInVerdict
{
    private const string CoreData = "Processing block CS_CORE [", Failed = "rdp_server_accept_mcs_connect_initial() fail";
    private const string WrongPdu = "tpdu got code 0xe0 expected X224_TPDU_DATA [0xf0]", InMcsCreate = "CONNECTION_STATE_MCS_CREATE_REQUEST - " + Failed;
    private static readonly string[] OtherReasons = ["Processing block ", "Received EarlyCapabilityFlags", "invalid length", "Invalid Desktop", "failed to convert"];

    /// <param name="serverLog">What the server has written since the program was started.</param>
    /// <param name="selected">The server selected CredSSP for the relay's negotiation.</param>
    public static bool IsRequestInsideTls(string serverLog, bool selected)
    {
        if (!selected || serverLog.Contains("client authentication failure", StringComparison.Ordinal)) return false;
        var at = serverLog.LastIndexOf(WrongPdu, StringComparison.Ordinal);
        if (at < 0) return false;
        var after = serverLog[(at + WrongPdu.Length)..];
        var end = after.IndexOf(InMcsCreate, StringComparison.Ordinal);
        return end >= 0 && !after[..end].Contains("Processing block ", StringComparison.Ordinal);
    }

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

    // Left out of what is shown of the server's log: what the parts that handle the sign-in write, lines that speak of a
    // secret, runs of bytes in hexadecimal, and lines without a header of their own, which are the rest of a dump.
    private static readonly Regex Secret = new(
        @"\[com\.(freerdp\.core\.(nla|auth|credssp\w*)|winpr\.(sspi|utils\.sam))[\].]|password|passwd|credential|hash|secret|ticket|cookie|[0-9a-f]{32}|([0-9a-f]{2}[ :]){8}",
        RegexOptions.IgnoreCase);
    private const int First = 100, Last = 200;

    /// <summary>The server's lines of one attempt, TRACE included, fit to be shown: nothing of a password or its hash.</summary>
    public static List<string> Shown(string serverLog, string password)
    {
        var all = serverLog.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
        var fit = all.Where(l => l.StartsWith('[') && !Secret.IsMatch(l) && (password.Length == 0 || !l.Contains(password, StringComparison.Ordinal))).ToList();
        var note = $"{all.Count - fit.Count} of {all.Count} lines are left out, because they could hold a password or its hash";
        return fit.Count <= First + Last ? [note, .. fit] : [note, .. fit.Take(First), $"... {fit.Count - First - Last} lines in the middle are not shown ...", .. fit.TakeLast(Last)];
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
        List<string> wrong = [.. cases.Where(c => IsNotNegotiated(c.Log, c.Relayed) != c.Expected).Select(c => c.Name)];
        const string wrongPdu = "[ERROR][com.freerdp.core] - [tpdu_read_data]: tpdu got code 0xe0 expected X224_TPDU_DATA [0xf0]\n";
        const string inMcs = "[ERROR][com.freerdp.core.peer] - [peer_recv_callback_internal]: CONNECTION_STATE_MCS_CREATE_REQUEST - rdp_server_accept_mcs_connect_initial() fail\n";
        (string Name, string Log, bool Selected, bool Expected)[] inside =
        [
            ("the request inside TLS", wrongPdu + inMcs, true, true),
            ("CredSSP was not selected", wrongPdu + inMcs, false, false),
            ("another unit than a connection request", wrongPdu.Replace("0xe0", "0x70") + inMcs, true, false),
            ("the line without the state", wrongPdu, true, false),
            ("the failure without the line", inMcs, true, false),
            ("another state", wrongPdu + inMcs.Replace("MCS_CREATE_REQUEST", "MCS_ERECT_DOMAIN"), true, false),
            ("the failure before the line", inMcs + wrongPdu, true, false),
            ("a wrong password as well", "[ERROR][com.freerdp.core.transport] - client authentication failure\n" + wrongPdu + inMcs, true, false),
        ];
        wrong.AddRange(inside.Where(c => IsRequestInsideTls(c.Log, c.Selected) != c.Expected).Select(c => c.Name));
        string[] kept = [core.TrimEnd(), "[ERROR][com.freerdp.core.transport] - client authentication failure"];
        string[] left =
        [
            "[TRACE][com.freerdp.core.nla] - state", "[DEBUG][com.winpr.sspi.NTLM] - message", "[TRACE][com.winpr.utils.sam] - line",
            "[TRACE][com.freerdp.core] - NtHash", "[TRACE][com.freerdp.core] - Password: x", "[TRACE][com.freerdp.core] - made-up-secret-value",
            "[TRACE][com.freerdp.core] - 0123456789abcdef0123456789abcdef", "0000 01 02 03",
        ];
        if (!Shown(string.Join('\n', [.. kept, .. left]), "made-up-secret-value").Skip(1).SequenceEqual(kept)) wrong.Add("what is shown of the server's log");
        return wrong;
    }
}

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
///
/// Each connection is judged by itself. The server serves each in a thread of its own, named in the header of its lines,
/// and the control also makes a connection that it gives up itself to look at the certificate. So one connection has to
/// show all of one of the two ways and no failed authentication; a failed authentication of any other counts only as
/// given up when the client closed first (ERRCONNECT_CONNECT_TRANSPORT_FAILED before it in that connection); and no line
/// anywhere says that a password did not fit.
/// </summary>
internal static class LowSignInVerdict
{
    private const string CoreData = "Processing block CS_CORE [", Failed = "rdp_server_accept_mcs_connect_initial() fail";
    private const string WrongPdu = "tpdu got code 0xe0 expected X224_TPDU_DATA [0xf0]", InMcsCreate = "CONNECTION_STATE_MCS_CREATE_REQUEST - " + Failed;
    private static readonly string[] OtherReasons = ["Processing block ", "Received EarlyCapabilityFlags", "invalid length", "Invalid Desktop", "failed to convert"];
    private const string AuthFailed = "client authentication failure", ClosedByClient = "ERRCONNECT_CONNECT_TRANSPORT_FAILED";
    private const string WrongPassword = "Message Integrity Check (MIC) verification failed!";
    // "[time] [process:thread]" at the start of a line of the server.
    private static readonly Regex Header = new(@"^\[[^\]]*\] \[([0-9a-fA-F]+:[0-9a-fA-F]+)\]");

    // A line of the protocol, with the thread that wrote it. Each connection has a thread of its own; the one that listens
    // writes as com.freerdp.core.listener, and names a client only when that is of the server's own computer.
    private static readonly Regex ProtocolLine = new(@"^\[[^\]]*\] \[([0-9a-fA-F]+:[0-9a-fA-F]+)\] \[[A-Z]+\]\[com\.freerdp\.core(\.(peer|transport|nego|rdp))?\]");

    /// <summary>
    /// How many connections have their first whole line of the protocol after this place in the server's log. One that is
    /// open writes none until it has signed in or has failed.
    /// </summary>
    /// <param name="serverLog">The whole log.</param>
    /// <param name="from">Its length at the moment that the count begins.</param>
    public static int NewConnections(string serverLog, int from)
    {
        return Threads(serverLog).Except(Threads(serverLog[..Math.Min(from, serverLog.Length)])).Count();

        // What follows the last end of a line is not written out yet.
        static IEnumerable<string> Threads(string log) =>
            log.Split('\n')[..^1].Select(line => ProtocolLine.Match(line)).Where(m => m.Success).Select(m => m.Groups[1].Value);
    }

    /// <param name="serverLog">What the server has written since the program was started.</param>
    /// <param name="selected">The server selected CredSSP for the relay's negotiation.</param>
    public static bool IsRequestInsideTls(string serverLog, bool selected)
    {
        return selected && OneConnection(serverLog, connection =>
        {
            var at = connection.LastIndexOf(WrongPdu, StringComparison.Ordinal);
            if (at < 0) return false;
            var after = connection[(at + WrongPdu.Length)..];
            var end = after.IndexOf(InMcsCreate, StringComparison.Ordinal);
            return end >= 0 && !after[..end].Contains("Processing block ", StringComparison.Ordinal);
        });
    }

    /// <param name="serverLog">What the server has written since the program was started.</param>
    /// <param name="relayed">The program began with TLS, the server took the relay's negotiation, and it closed first.</param>
    public static bool IsNotNegotiated(string serverLog, bool relayed)
    {
        return relayed && OneConnection(serverLog, connection =>
        {
            var at = connection.LastIndexOf(CoreData, StringComparison.Ordinal);
            if (at < 0) return false;
            var after = connection[(at + CoreData.Length)..];
            var end = after.IndexOf(Failed, StringComparison.Ordinal);
            return end >= 0 && !OtherReasons.Any(after[..end].Contains);
        });
    }

    /// <summary>
    /// Whether one connection shows the limit and has no failed authentication, every failed one of the others is of a
    /// connection that the client had closed, and no password did not fit.
    /// </summary>
    private static bool OneConnection(string serverLog, Func<string, bool> isLimit)
    {
        if (serverLog.Contains(WrongPassword, StringComparison.Ordinal)) return false;
        // A line without a header belongs to the line before it; those before the first header are one of their own.
        var thread = "";
        var connections = serverLog.Split('\n')
            .Select(line => (Thread: Header.Match(line) is { Success: true } header ? thread = header.Groups[1].Value : thread, Line: line))
            .GroupBy(l => l.Thread, l => l.Line).Select(lines => string.Join('\n', lines)).ToArray();
        return connections.All(GivenUp) && connections.Any(c => !c.Contains(AuthFailed, StringComparison.Ordinal) && isLimit(c));

        static bool GivenUp(string connection)
        {
            var failed = connection.IndexOf(AuthFailed, StringComparison.Ordinal);
            return failed < 0 || connection[..failed].Contains(ClosedByClient, StringComparison.Ordinal);
        }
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

        // As the server writes them, from a run on Windows: the connection that the control gave up after looking at the
        // certificate, and the one that carried on.
        static string Of(string thread, params string[] lines) => string.Concat(lines.Select(l => $"[12:43:18:018] [1204:{thread}] {l.TrimEnd('\n')}\n"));
        const string closed = "[ERROR][com.freerdp.core.peer] - [transport_read_layer]: ERRCONNECT_CONNECT_TRANSPORT_FAILED [0x0002000D]";
        string[] abandoned =
        [
            "[ERROR][com.freerdp.core.transport] - [transport_read_layer]: BIO_read retries exceeded", closed,
            "[ERROR][com.freerdp.core.nla] - [nla_server_recv_stream]: nla_recv() error: -1",
            "[ERROR][com.freerdp.core.transport] - [transport_accept_nla]: client authentication failure",
            "[ERROR][com.freerdp.core.peer] - [peer_recv_callback_internal]: CONNECTION_STATE_NEGO - rdp_server_accept_nego() fail",
        ];
        var givenUp = Of("000004df", abandoned);
        var notClosed = Of("000004df", [.. abandoned.Where(l => l != closed)]);
        var mic = Of("000004e3", "[ERROR][com.winpr.sspi.NTLM] - [ntlm_read_AuthenticateMessage]: Message Integrity Check (MIC) verification failed!");
        foreach (var (way, first, second, holds) in new (string, string, string, Func<string, bool>)[]
        {
            ("the request inside TLS", wrongPdu, inMcs, log => IsRequestInsideTls(log, true)),
            ("the refusal", core, failed, log => IsNotNegotiated(log, true)),
        })
        {
            var limit = Of("000004e1", first, second);
            (string Name, string Log, bool Expected)[] connections =
            [
                ("beside a connection that was given up", limit + givenUp, true),
                ("after a connection that was given up", givenUp + limit, true),
                ("in the connection that was given up", Of("000004df", [.. abandoned, first, second]), false),
                ("beside a failure that the client did not close", limit + notClosed, false),
                ("beside a password that does not fit", limit + givenUp + mic, false),
                ("its two lines in two connections", Of("000004e1", first) + Of("000004e2", second) + givenUp, false),
            ];
            wrong.AddRange(connections.Where(c => holds(c.Log) != c.Expected).Select(c => $"{way}, {c.Name}"));
        }
        string[] kept = [core.TrimEnd(), "[ERROR][com.freerdp.core.transport] - client authentication failure"];
        string[] left =
        [
            "[TRACE][com.freerdp.core.nla] - state", "[DEBUG][com.winpr.sspi.NTLM] - message", "[TRACE][com.winpr.utils.sam] - line",
            "[TRACE][com.freerdp.core] - NtHash", "[TRACE][com.freerdp.core] - Password: x", "[TRACE][com.freerdp.core] - made-up-secret-value",
            "[TRACE][com.freerdp.core] - 0123456789abcdef0123456789abcdef", "0000 01 02 03",
        ];
        if (!Shown(string.Join('\n', [.. kept, .. left]), "made-up-secret-value").Skip(1).SequenceEqual(kept)) wrong.Add("what is shown of the server's log");
        const string listens = "[1] [5:01] [INFO][com.freerdp.core.listener] - [freerdp_peer_set_local_and_hostname]: Accepting client from localhost\n";
        const string one = "[1] [5:02] [ERROR][com.freerdp.core.transport] - [transport_read_layer]: BIO_read retries exceeded\n";
        const string same = "[1] [5:02] [ERROR][com.freerdp.core.peer] - [transport_read_layer]: ERRCONNECT_CONNECT_TRANSPORT_FAILED\n";
        const string two = "[1] [5:03] [TRACE][com.freerdp.core] - [gcc_read_client_data_blocks]: Processing block CS_CORE [0xc001]\n";
        const string others = "[1] [5:04] [ERROR][com.freerdp.channels.audin.server] - failed\n[1] [5:05] [INFO][com.freerdp.client.shadow] - activated\nnot a line of the server\n";
        (string Name, string Log, int From, int Expected)[] counted =
        [
            ("the line of the listener", listens, 0, 0),
            ("one connection with several lines", one + same, 0, 1),
            ("two connections", listens + one + two + same, 0, 2),
            ("lines that are not of the protocol", others, 0, 0),
            ("a last line that is not written out", one + two.TrimEnd('\n'), 0, 1),
            ("one that was there before", one + same, one.Length, 0),
            ("one that came after", one + two, one.Length, 1),
        ];
        wrong.AddRange(counted.Where(c => NewConnections(c.Log, c.From) != c.Expected).Select(c => c.Name));
        return wrong;
    }
}

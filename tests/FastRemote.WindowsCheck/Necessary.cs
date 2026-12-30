namespace FastRemote.WindowsCheck;

/// <summary>
/// Everything that has to have run to its end in a run of all the checks. A check or a step that is added belongs here,
/// and one that is missing at the end fails the run by its name.
/// </summary>
internal static class Necessary
{
    public static IReadOnlyList<string> Steps { get; } = [.. Checks(), "silent hosts", .. Containers(), .. Connections(), .. SignIns(), .. Frames()];

    private const string AllMonitors = "frames: all monitors";

    /// <summary>What ran on one monitor only, which says nothing about several.</summary>
    public const string OnOneMonitor = AllMonitors + ", on one monitor";

    /// <summary>The necessary steps that are not among those that ran. All monitors also says how many there were.</summary>
    public static string[] Missing(IReadOnlyCollection<string> ran) =>
        [.. Steps.Except(ran.Select(step => step.StartsWith(AllMonitors + ", on ", StringComparison.Ordinal) ? AllMonitors : step))];

    private static string[] Checks() =>
    [
        "The members of the control are where this program expects them",
        "The published program asks for version 6 of the common controls",
        "The published program starts as a connection process at low integrity, loads the control of Windows and answers",
        "A connection process gets no handle of this program but its pipes",
        "A connection process cannot start a process",
        "Each connection has a Job of its own, and ending one leaves the other",
        "A connection process runs at low integrity, without administrator rights",
        "A connection process is refused the list, the key, the program's memory and the person's folders",
        "What a connection process can open of another is told",
        "One drive can be selected and cleared in a contained control before any connection",
        "In a container, a connection process gets no handle of this program but its pipes",
        "In a container, a connection process cannot start a process",
        "In a container, a connection process is refused the list, the key, the program's memory and the person's folders",
        "A low process does not see the keys of the main window",
        "A low process gets no hook into a program of ordinary rights",
        "A disk without labels is told apart and nothing is lost",
        "Signs in and shows the desktop",
        "A small start gets the size of the window after a slow sign-in",
        "A wrong password is sent once and reported",
        "A server cannot talk the control out of CredSSP when there is a saved password",
        "A server that answers TLS with something else gets neither the user name nor the password in readable form, and no window opens",
        "A password of another account does not open",
        "Two connections inside one window: focus, size, crash and hang",
        "The whole program: connects, switches, and survives a hang and a crash",
        "The whole program: certificate warnings and cards, and a host without an account",
        "The whole program: full screen, windows of their own and the check of certificates",
        "What a label on a connection process would do is told",
    ];

    private static string[] Containers() =>
    [
        ContainerScene.EachOwn,
        ContainerScene.NothingStays,
        ContainerScene.LeftCleaned,
        "the control reads the certificate record in the container",
        "the watch from outside sees the certificate warning of the control",
        ContainerScene.Changed,
        ContainerScene.Refused,
        "the time to make a container, as the program reports it",
    ];

    private static IEnumerable<string> Connections() => new[]
    {
        "the window without a connection",
        "VNC viewer without a connection",
        "the standby RDP process",
        "the remote desktop signs in",
        "the size of the remote desktop",
        "the search over the remote desktop",
        "SSH signs in",
        "typing goes to the tab in front",
        "a connection that asks gets no keyboard",
        "signing in behind the search",
        "a prompt needs a click",
        "the search stays under the pointer and says that a prompt waits",
        "the window of an input method",
        "the ways out of the search",
        "the keyboard comes back from a window that is gone",
        "a connection that hangs",
        "a connection that crashes",
        "a refused password",
        "a connection that keeps the keyboard",
        "the trial window over a connection",
    }.Select(step => $"connections: {step}");

    private static IEnumerable<string> SignIns() => new[]
    {
        "the remote desktop signs in",
        "the certificate warning of the control at medium, refused",
        "the certificate warning of the control at medium, accepted",
        "the certificate warning of the control at low, refused",
        "the certificate warning of the control at low, accepted",
        "the certificate warning with the accounts open",
        "the certificate warning with the search open",
        "the certificate card at medium, refused",
        "the certificate card at medium, accepted",
        "the certificate card at low, refused",
        "the certificate card at low, accepted",
        "the certificate card with the accounts open",
        "the certificate card with the search open",
        "a host without an account",
        "without a saved account, a wrong password",
        "without a saved account, an expired password",
        "without a saved account, a disabled account",
        "a wrong password was sent once",
    }.Select(step => $"sign-ins: {step}");

    private static IEnumerable<string> Frames() => new[]
    {
        "full screen",
        "leaving full screen with its key",
        "Ctrl+Alt+Space sent with RDP in front",
        "search from the full-screen bar",
        "search from a key event on the frame",
        "search from a detached full-screen bar",
        "a window of a connection does not stay on the bar",
        "a window of a connection does not stay on the status line",
        "a window of a connection does not stay on the tab strip",
        "a window of a connection behind another tab does not stay on the tab strip",
        "a prompt in full screen needs a click",
        "after a prompt without the keyboard the picture has to be pressed",
        "a prompt in full screen over the connection with the keyboard needs a click",
        "after a prompt the connection that had the keyboard has it again",
        "all monitors",
        "a window of its own",
        "two connections side by side",
        "a prompt in a window of its own needs a click",
        "a connection behind takes the focus, another tab in use",
        "a connection behind takes the focus, a password card open",
        "a connection behind takes the focus, a question of the program open",
        "closing from the bar of full screen",
        "a window that has no room ends its connection and says why",
        "the check of certificates",
    }.Select(step => $"frames: {step}");
}

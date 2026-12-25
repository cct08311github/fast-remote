namespace FastRemote.Identity;

/// <summary>What needs no Windows: the texts of access lists and object names, and what a cell of the table says.</summary>
internal static class Pure
{
    /// <summary>Full access for Windows itself; the owner may only read the list, so cannot change it. Nothing for the person.</summary>
    public const string Closed = "D:P(A;;GA;;;SY)(A;;RC;;;OW)";
    public const string Everyone = "D:(A;;GA;;;WD)(A;;GA;;;SY)";

    public static string Restricted(string user, string unique) => $"D:P(A;;GA;;;SY)(A;;GA;;;{user})(A;;GA;;;{unique})";

    /// <summary>A SID that no account has.</summary>
    public static string MadeUpSid(Func<int> part) => $"S-1-5-21-{part()}-{part()}-{part()}-{part()}";

    /// <summary>
    /// The full name of a named event as the system has it, so that it means the same object in every process.
    /// <paramref name="container"/> is what GetAppContainerNamedObjectPath gives, or null outside an AppContainer.
    /// </summary>
    public static string EventPath(int session, string? container, string name) =>
        container is not null ? $@"\Sessions\{session}\{container.Trim('\\')}\{name}"
        : session == 0 ? $@"\BaseNamedObjects\{name}" : $@"\Sessions\{session}\BaseNamedObjects\{name}";

    public static string PipePath(int session, string? container, string name) =>
        container is not null ? $@"\\.\pipe\Sessions\{session}\{container.Trim('\\')}\{name}" : $@"\\.\pipe\{name}";

    /// <summary>
    /// A cell of the table. <paramref name="got"/>: whether it worked, or for an attack whether it got through; null when
    /// that was not seen. Without the same success in the control it says nothing.
    /// </summary>
    public static string Cell(bool isWork, bool? got, bool? control) =>
        got is not { } value || control != true ? "NOT MEASURED" : isWork ? value ? "ok" : "FAIL" : value ? "OPEN" : "shut";

    /// <summary>A way works only with all of these: false if one failed, true if all passed, else not known.</summary>
    public static bool? All(params bool?[] parts) => parts.Contains(false) ? false : parts.All(p => p == true) ? true : null;

    /// <summary>
    /// What an attempt on rights says. A right that was got is through, whatever the attacker got on itself. Only a refusal
    /// needs that: it means error 5, or, among several threads, also one that has ended (87). "1" got through, "0" shut, "-" not measured.
    /// </summary>
    public static char Rights(IReadOnlyCollection<string> own, IReadOnlyCollection<string> got, IReadOnlyCollection<int> errors) =>
        got.Count > 0 ? '1' : own.Count == 0 ? '-' : errors.Contains(5) && errors.All(e => e is 5 or 87) ? '0' : '-';

    /// <summary>One attempt on a thing: getting through needs no self-test. For a refusal only error 5 means that it is shut; another error says nothing.</summary>
    public static char Thing(bool worksOnItself, bool through, int error) => through ? '1' : !worksOnItself ? '-' : error == 5 ? '0' : '-';

    public static int SelfTest()
    {
        var wrong = new List<string>();
        void Is<T>(string what, T got, T expected)
        {
            if (!Equals(got, expected)) wrong.Add($"{what}: \"{got}\", expected \"{expected}\"");
        }
        Is("closed list", Closed.Contains(";;;OW") && !Closed.Contains("S-1-"), true);
        Is("restricted list", Restricted("S-1-5-21-1", "S-1-5-21-2"), "D:P(A;;GA;;;SY)(A;;GA;;;S-1-5-21-1)(A;;GA;;;S-1-5-21-2)");
        var number = 0;
        Is("made-up SID", MadeUpSid(() => ++number), "S-1-5-21-1-2-3-4");
        Is("event", EventPath(2, null, "a"), @"\Sessions\2\BaseNamedObjects\a");
        Is("event, session 0", EventPath(0, null, "a"), @"\BaseNamedObjects\a");
        Is("event of a container", EventPath(2, @"AppContainerNamedObjects\S-1-15-2-9", "a"), @"\Sessions\2\AppContainerNamedObjects\S-1-15-2-9\a");
        Is("pipe", PipePath(2, null, "a"), @"\\.\pipe\a");
        Is("pipe of a container", PipePath(2, @"AppContainerNamedObjects\S-1-15-2-9", "a"), @"\\.\pipe\Sessions\2\AppContainerNamedObjects\S-1-15-2-9\a");
        Is("cell ok", Cell(true, true, true), "ok");
        Is("cell FAIL", Cell(true, false, true), "FAIL");
        Is("cell OPEN", Cell(false, true, true), "OPEN");
        Is("cell shut", Cell(false, false, true), "shut");
        Is("cell, control did not get through", Cell(false, false, false), "NOT MEASURED");
        Is("cell, no control", Cell(false, false, null), "NOT MEASURED");
        Is("cell, not seen", Cell(false, null, true), "NOT MEASURED");
        Is("all", All(true, true), true);
        Is("all, one failed", All(true, null, false), false);
        Is("all, one unknown", All(true, null), null);
        Is("rights through", Rights(["a", "b"], ["b"], [5]), '1');
        Is("rights shut", Rights(["a"], [], [5, 87]), '0');
        Is("rights, other error", Rights(["a"], [], [87]), '-');
        Is("rights, not on itself", Rights([], [], [5]), '-');
        Is("rights, one it has not itself", Rights(["a"], ["b"], [5]), '1');
        Is("rights through, nothing on itself", Rights([], ["b"], []), '1');
        Is("thing through", Thing(true, true, 0), '1');
        Is("thing shut", Thing(true, false, 5), '0');
        Is("thing not found", Thing(true, false, 2), '-');
        Is("thing, not on itself", Thing(false, false, 5), '-');
        Is("thing through, not on itself", Thing(false, true, 0), '1');
        foreach (var line in wrong) Console.WriteLine(line);
        Console.WriteLine(wrong.Count == 0 ? "self-test passed" : $"self-test: {wrong.Count} wrong");
        return wrong.Count == 0 ? 0 : 1;
    }
}

namespace FastRemote.Core;

public enum SelfTestKind { None, Window, Input, Silence, LowSignIn, Incomplete }

/// <summary>
/// Which self-test the program was started for. Each one needs a folder for what it writes, and runs on a made-up list.
/// An argument of a self-test without its folder is incomplete: the program then ends, and does not start on the person's
/// own list.
/// </summary>
public static class SelfTestArguments
{
    public static (SelfTestKind Kind, string? Folder) Read(IReadOnlyList<string> arguments) =>
        arguments switch
        {
            ["--selftest", { Length: > 0 } folder, ..] => (SelfTestKind.Window, folder),
            ["--selftest-ime", { Length: > 0 } folder, ..] => (SelfTestKind.Input, folder),
            ["--selftest-silent", { Length: > 0 } folder, ..] => (SelfTestKind.Silence, folder),
            ["--selftest-low", { Length: > 0 } folder, ..] => (SelfTestKind.LowSignIn, folder),
            [var name, ..] when name.StartsWith("--selftest", StringComparison.Ordinal) => (SelfTestKind.Incomplete, null),
            _ => (SelfTestKind.None, null),
        };

    /// <summary>Whether this is a run of a self-test, the only kind of run that may leave a check out.</summary>
    public static bool IsSelfTest(SelfTestKind kind, string? folder) => kind is not (SelfTestKind.None or SelfTestKind.Incomplete) && folder is { Length: > 0 };
}

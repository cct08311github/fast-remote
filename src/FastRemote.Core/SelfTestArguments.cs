namespace FastRemote.Core;

public enum SelfTestKind { None, Window, Input, Silence, LowSignIn, Incomplete }

/// <summary>
/// The window self-test with a real connection is started in parts, so that each start has its own time limit. All is every
/// part in one start.
/// </summary>
public enum SelfTestPart { All, Connections, SignIns, Frames }

/// <summary>
/// Which self-test the program was started for. Each one needs a folder for what it writes, and runs on a made-up list.
/// An argument of a self-test without its folder is incomplete: the program then ends, and does not start on the person's
/// own list.
/// </summary>
public static class SelfTestArguments
{
    public static (SelfTestKind Kind, string? Folder) Read(IReadOnlyList<string> arguments) =>
        WithoutLoopback(arguments) switch
        {
            ["--selftest", { Length: > 0 } folder] => (SelfTestKind.Window, folder),
            ["--selftest", { Length: > 0 } folder, "--part", _] when Part(arguments) != SelfTestPart.All => (SelfTestKind.Window, folder),
            // Anything else behind the folder, such as a part that is not known, ends the program as the last line but one says,
            // so that a start never runs other checks than it was asked for.
            ["--selftest-ime", { Length: > 0 } folder, ..] => (SelfTestKind.Input, folder),
            ["--selftest-silent", { Length: > 0 } folder, ..] => (SelfTestKind.Silence, folder),
            ["--selftest-low", { Length: > 0 } folder, ..] => (SelfTestKind.LowSignIn, folder),
            [var name, ..] when name.StartsWith("--selftest", StringComparison.Ordinal) => (SelfTestKind.Incomplete, null),
            _ => (SelfTestKind.None, null),
        };

    /// <summary>Every part that can be asked for, with its name behind --part. The Windows checks start each of them.</summary>
    public static IReadOnlyList<(SelfTestPart Part, string Name)> Parts { get; } =
        [(SelfTestPart.Connections, "connections"), (SelfTestPart.SignIns, "sign-ins"), (SelfTestPart.Frames, "frames")];

    /// <summary>The part that was asked for. Only a window self-test has parts, so anything else is All.</summary>
    public static SelfTestPart Part(IReadOnlyList<string> arguments) =>
        WithoutLoopback(arguments) is ["--selftest", { Length: > 0 }, "--part", var name] ? Parts.FirstOrDefault(p => p.Name == name).Part : SelfTestPart.All;

    private const string Loopback = "--loopback-containers";

    /// <summary>
    /// Whether the connection processes get the fixed container names, which a loopback exemption of the checks can name.
    /// Only a self-test can ask for that; anywhere else the argument means nothing.
    /// </summary>
    public static bool AsksForLoopbackContainers(IReadOnlyList<string> arguments)
    {
        var (kind, folder) = Read(arguments);
        return IsSelfTest(kind, folder) && arguments.Skip(2).Contains(Loopback);
    }

    // It comes last and goes with any self-test, so it is not one of the parts.
    private static IReadOnlyList<string> WithoutLoopback(IReadOnlyList<string> arguments) =>
        arguments is [_, _, .., Loopback] ? [.. arguments.SkipLast(1)] : arguments;

    /// <summary>Whether this is a run of a self-test, the only kind of run that may leave a check out.</summary>
    public static bool IsSelfTest(SelfTestKind kind, string? folder) => kind is not (SelfTestKind.None or SelfTestKind.Incomplete) && folder is { Length: > 0 };
}

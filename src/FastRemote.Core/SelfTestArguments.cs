namespace FastRemote.Core;

public enum SelfTestKind { None, Window, Input, Silence, LowSignIn }

/// <summary>
/// Which self-test the program was started for. Each one needs a folder for what it writes, and runs on a made-up list.
/// Without the folder there is none, and the program starts as usual, with nothing left out.
/// </summary>
public static class SelfTestArguments
{
    public static (SelfTestKind Kind, string? Folder) Read(IReadOnlyList<string> arguments) =>
        arguments is [var name, { Length: > 0 } folder, ..]
            ? name switch
            {
                "--selftest" => (SelfTestKind.Window, folder),
                "--selftest-ime" => (SelfTestKind.Input, folder),
                "--selftest-silent" => (SelfTestKind.Silence, folder),
                "--selftest-low" => (SelfTestKind.LowSignIn, folder),
                _ => (SelfTestKind.None, null),
            }
            : (SelfTestKind.None, null);
}

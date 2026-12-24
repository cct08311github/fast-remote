using FastRemote.Rdp;

namespace FastRemote.App;

internal static class Program
{
    [STAThread]
    private static int Main(string[] arguments)
    {
        ProcessHardening.Apply();
        if (arguments is ["--rdp-session", ..])
            return SessionHost.Run(Console.OpenStandardInput(), Console.OpenStandardOutput(), arguments.Contains("--for-tests"));
        // The main window comes in the next step.
        return 1;
    }
}

using FastRemote.App;
using FastRemote.Rdp;

[assembly: System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]

internal static class Program
{
    // The same start as `FastRemote.exe --rdp-session`, without anything else of the program in the file.
    [STAThread]
    private static int Main(string[] arguments)
    {
        ProcessHardening.Apply(isConnection: true);
        return SessionHost.Run(Console.OpenStandardInput(), Console.OpenStandardOutput(), arguments.Contains("--for-tests"));
    }
}

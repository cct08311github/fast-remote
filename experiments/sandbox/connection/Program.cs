using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using FastRemote.App;
using FastRemote.Rdp;

internal static class Program
{
    // The start of `FastRemote.exe --rdp-session`, with the password on the pipe and without anything else of the program.
    [STAThread]
    private static int Main(string[] arguments)
    {
        // Tells "the process does not start" from "the control is not made".
        Console.Error.WriteLine("main reached");
        try
        {
            ProcessHardening.Apply(isConnection: true);
            var input = Console.OpenStandardInput();
            FastRemote.Rdp.Secrets.Take(input);
            return SessionHost.Run(input, Console.OpenStandardOutput(), arguments.Contains("--for-tests"));
        }
        catch (Exception problem)
        {
            Console.Error.WriteLine($"{problem.GetType().Name} 0x{problem.HResult:X8}: {problem.Message}");
            return 3;
        }
    }
}

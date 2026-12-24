using FastRemote.App;
using FastRemote.Rdp;

internal static class Program
{
    // The start of `FastRemote.exe --rdp-session` without anything else of the program. The password comes with the command
    // to connect, as the product sends it.
    [STAThread]
    private static int Main(string[] arguments)
    {
        // Tells "the process does not start" from "the control is not made".
        Console.Error.WriteLine("main reached");
#if NEGOTIATE
        Console.Error.WriteLine("NOTE: built for the other server: PutNegotiateSecurity is true here, false in the product");
#endif
        try
        {
            ProcessHardening.Apply(isConnection: true);
            return SessionHost.Run(Console.OpenStandardInput(), Console.OpenStandardOutput(), arguments.Contains("--for-tests"));
        }
        catch (Exception problem)
        {
            Console.Error.WriteLine($"{problem.GetType().Name} 0x{problem.HResult:X8}: {problem.Message}");
            return 3;
        }
    }
}

using CertificateTry;

// --self-test: the relay alone, on any system. Else on a throwaway computer of GitHub, after prepare.ps1:
// the published program, the copy of it
// with AuthenticationLevel 1 (AuthLevel.targets), and a folder for the results.
if (args is ["--self-test"]) return SelfTest.Run();
// One end of the loopback test, started inside an AppContainer by Container.Measure.
if (args is ["--loop", var what, var address, var port] && OperatingSystem.IsWindows()) return Container.Child(what, address, int.Parse(port));
if (args.Length != 3 || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
{
    Console.WriteLine("This writes into the registry of the person, clicks, and signs in to servers that only a throwaway computer has. It only runs on GitHub.");
    return 2;
}
return Cases.Run(Path.GetFullPath(args[0]), Path.GetFullPath(args[1]), Directory.CreateDirectory(args[2]).FullName);

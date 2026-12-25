using CertificateTry;

// --self-test: the relay alone, on any system. Else on a throwaway computer of GitHub, after prepare.ps1:
// the published program and a folder for the results.
if (args is ["--self-test"]) return SelfTest.Run();
if (args.Length != 2 || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
{
    Console.WriteLine("This writes into the registry of the person, clicks, and signs in to servers that only a throwaway computer has. It only runs on GitHub.");
    return 2;
}
return Cases.Run(Path.GetFullPath(args[0]), Directory.CreateDirectory(args[1]).FullName);

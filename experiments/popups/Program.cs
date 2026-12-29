using System.Diagnostics;
using System.Text;
using PopupTry;

// Records which windows the connection process opens. Two ways: around any command (--record), or the scenes of
// Scenes.cs against this computer itself, after tools/prepare-loopback.ps1 and prepare.ps1.
if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
{
    Console.WriteLine("This signs in to servers that only a throwaway computer has and changes its settings. It only runs on GitHub.");
    return 2;
}
Console.OutputEncoding = Encoding.UTF8;

if (args is ["--record", var folder, var name, "--", var command, .. var rest])
{
    var into = Directory.CreateDirectory(folder).FullName;
    int code;
    Window[] seen;
    using (var recorder = new Recorder(into))
    {
        var mark = recorder.Mark();
        // Inherited input and output: the command says what it says, as without this.
        using var process = Process.Start(new ProcessStartInfo(File.Exists(command) ? Path.GetFullPath(command) : command, rest) { UseShellExecute = false })!;
        process.WaitForExit();
        code = process.ExitCode;
        Thread.Sleep(1000);
        recorder.Settle();
        seen = recorder.Since(mark);
    }
    Report.Record(into, name, $"{Path.GetFileName(command)} ended with {code}", seen);
    return code;
}

var chosen = args is [_, _, "--only", var list] ? list.Split(',') : null;
if (args.Length < 2 || args.Length != 2 && chosen is null)
{
    Console.WriteLine("PopupTry <program> <results> [--only scene,scene]\nPopupTry --record <results> <process name> -- <command> <args...>");
    return 2;
}
return Scenes.Run(Path.GetFullPath(args[0]), Directory.CreateDirectory(args[1]).FullName, chosen);

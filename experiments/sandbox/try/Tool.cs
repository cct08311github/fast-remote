using System.Diagnostics;

namespace SandboxTry;

internal static class Tool
{
    /// <summary>Runs a program and returns one line with its arguments, exit code and output.</summary>
    public static string Run(string program, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
        var errors = process.StandardError.ReadToEndAsync();
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit(30_000);
        return $"{Path.GetFileName(program)} {string.Join(' ', arguments)}: exit {(process.HasExited ? process.ExitCode.ToString() : "none")} {Report.Clean(text.Trim())} {Report.Clean(errors.Result.Trim())}";
    }
}

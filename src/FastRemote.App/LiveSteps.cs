namespace FastRemote.App;

/// <summary>
/// The steps of the checks with a real connection, each caught by itself: one that throws is a problem with its name and
/// stack, and the others still run. A problem of any kind ends the self-test with a failure.
/// </summary>
internal static class LiveSteps
{
    /// <summary>False when the step threw.</summary>
    public static async Task<bool> Run(List<string> problems, string name, Func<Task> step)
    {
        var time = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await step();
            // The Windows checks have a list of the steps that must have this line.
            Console.WriteLine($"ran: {name}");
            return true;
        }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            Console.WriteLine($"fact step \"{name}\" failed: {problem.GetType().Name}: {problem.Message.ReplaceLineEndings(" ")}");
            problems.Add($"step \"{name}\": {problem}");
            return false;
        }
        finally { Console.WriteLine($"time {time.Elapsed.TotalSeconds:0.0} s: {name}"); }
    }

    /// <summary>Asks the program that started this to do something on the screen, and waits until it has.</summary>
    public static async Task Stage(string name)
    {
        await Task.Delay(300);
        Console.WriteLine($"stage {name}");
        await Task.Run(Console.ReadLine);
    }

    public static void DidNotRun(List<string> problems, string name, string why)
    {
        Console.WriteLine($"fact step \"{name}\" did not run: {why}");
        problems.Add($"step \"{name}\": did not run, {why}.");
    }
}

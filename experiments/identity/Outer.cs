using System.Text;

namespace FastRemote.Identity;

/// <summary>The part that the script starts: it starts the parent as a normal user and keeps what that one says.</summary>
internal static class Outer
{
    public static int Run(string results)
    {
        Console.OutputEncoding = Encoding.UTF8;
        using var parent = Started.Parent(Environment.ProcessPath!, "drive", results);
        var log = new List<string>();
        void Keep(string line)
        {
            lock (log)
            {
                log.Add(line);
                Console.WriteLine(line);
                File.AppendAllText(Path.Combine(results, "log.txt"), line + "\n");
            }
        }
        foreach (var stream in new[] { parent.Output, parent.Errors }) Started.Lines(stream, Keep);
        // Above what the ways can take together, each with the time to end it; the parent writes its table after each.
        var limit = Way.All.Sum(w => w.Seconds + 30) + 90;
        var finished = Native.WaitForSingleObject(parent.Process, (uint)limit * 1000) == 0;
        Thread.Sleep(1000);
        Keep($"the parent {(finished ? parent.State : $"did not finish in {limit} s")}");
        uint code = 1;
        unsafe { if (finished) Native.GetExitCodeProcess(parent.Process, &code); }
        return (int)code;
    }
}

using System.Text;

namespace PopupTry;

/// <summary>The tables about windows.</summary>
internal static class Report
{
    public const string Columns = "process\tpid\tconnection process\thandle\tclass\ttitle\tfirst text\tstyle\texstyle\trect\towner class\towner pid\t"
        + "created ms\tshown ms\thidden ms\tdestroyed ms\tvisible for ms\tplainly visible\tin front\tpoll only\tgone before it could be read\tmoved into another window\tclass of its root then";

    public static string Cell(string text) => text.ReplaceLineEndings(" ").Replace('\t', ' ').Replace('|', '/');

    public static string Row(Window w, long mark)
    {
        string At(long? time) => time is { } t ? (t - mark).ToString() : "";
        return string.Join('\t', Cell(w.Name), w.Process, w.Connection, $"0x{w.Handle:X}", Cell(w.Class), Cell(w.Title), Cell(w.FirstText), $"0x{w.Style:X}", $"0x{w.ExtendedStyle:X}",
            $"{w.Area.Left},{w.Area.Top},{w.Area.Right},{w.Area.Bottom}", Cell(w.OwnerClass), w.OwnerProcess, At(w.Created), At(w.Shown), At(w.Hidden), At(w.Destroyed),
            w.VisibleFor, w.Plain, w.Front, !w.ByHook, w.Unread, w.Moved, Cell(w.RootClass));
    }

    private const string Head = "| process (pid) | class | title | first text | owner | plainly visible | in front | visible for ms | note |\n|---|---|---|---|---|---|---|---|---|\n";

    private static string Line(Window w) => $"| {Cell(w.Name)} ({w.Process}) | {Cell(w.Class)} | {Cell(w.Title)} | {Cell(w.FirstText)} | {Cell(w.OwnerClass)} | {(w.Plain ? "yes" : "no")} | "
        + $"{(w.Front ? "yes" : "no")} | {w.VisibleFor} | {string.Join(", ", new[] { w.Shown is null ? "never shown" : "", w.ByHook ? "" : "poll only", w.Unread ? "gone before it could be read" : "",
            w.Moved ? $"moved into another window, root {Cell(w.RootClass)}" : "" }.Where(n => n.Length > 0))} |";

    /// <summary>For --record: every window of the processes of this name, and the visible ones of all others.</summary>
    public static void Record(string folder, string name, string ended, Window[] seen)
    {
        // A process that ended at once cannot be asked for its name; a connection process is told by its window.
        bool IsOwn(Window w) => w.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || w.Name == "?" && w.Connection;
        var own = seen.Where(IsOwn).ToArray();
        var text = new StringBuilder($"Command: {ended}. Processes named {name}: {own.Select(w => w.Process).Distinct().Count()} with a window, "
            + $"{own.Where(w => w.Connection).Select(w => w.Process).Distinct().Count()} of them connection processes.\n");
        Table("Windows of connection processes", own.Where(w => w.Connection));
        Table($"Windows of other processes named {name}", own.Where(w => !w.Connection));
        Table("Plainly visible windows of other processes that appeared meanwhile", seen.Where(w => w.Plain && !IsOwn(w)));
        Table("Shown windows of processes whose name could not be read", seen.Where(w => w.Name == "?" && !IsOwn(w) && !w.Plain && w.Shown is not null));
        File.WriteAllText(Path.Combine(folder, "windows.md"), text.ToString());
        var mark = seen.Select(w => w.Created ?? w.Shown ?? 0).Where(t => t > 0).DefaultIfEmpty(0).Min();
        File.WriteAllLines(Path.Combine(folder, "windows.tsv"), [Columns, .. own.Select(w => Row(w, mark))]);

        void Table(string title, IEnumerable<Window> windows) => text.Append($"\n### {title}\n\n{Head}{string.Join('\n', windows.Select(Line))}\n");
    }
}

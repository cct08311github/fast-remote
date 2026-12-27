namespace FastRemote.WindowsCheck;

/// <summary>
/// Looks from outside, on a thread of its own, whether one connection process shows a dialog of its own: from the line that
/// names it until the sign-in is over. With the certificate written down no warning may be seen, whatever the program's
/// reports say.
/// </summary>
internal sealed class WarningWatch
{
    private const string Dialog = "#32770";
    private readonly HashSet<string> _titles = [];
    private readonly Thread _thread;
    private volatile bool _isOver;
    private int _looks;
    private Exception? _problem;

    public int Process { get; }

    /// <summary>Whether a dialog was seen. To be asked after <see cref="Stop"/>.</summary>
    public bool SawDialog => _titles.Count > 0;

    public WarningWatch(int process)
    {
        Process = process;
        _thread = new Thread(() =>
        {
            try
            {
                for (; !_isOver; Thread.Sleep(10))
                {
                    foreach (var window in MainWindow.ShownOfProcess(process))
                        if (MainWindow.ClassOf(window) == Dialog) _titles.Add(MainWindow.ReadText(window));
                    _looks++;
                }
            }
            catch (Exception problem) when (problem is not OutOfMemoryException) { _problem = problem; }
        }) { IsBackground = true, Name = "Warnings of a connection" };
        _thread.Start();
    }

    /// <summary>Ends the watch. It passes only with at least one look and no dialog.</summary>
    public (bool Passed, string Facts) Stop()
    {
        _isOver = true;
        if (!_thread.Join(5000)) return (false, $"the watch of the connection process {Process} for a warning did not end");
        var seen = _titles.Count == 0 ? "no dialog" : $"A DIALOG with the title \"{string.Join("\", \"", _titles)}\"";
        return (_problem is null && _looks > 0 && _titles.Count == 0,
            $"the connection process {Process}, seen from outside in {_looks} look(s): {seen}{(_problem is null ? "" : $"; the watch stopped: {_problem.Message}")}");
    }
}

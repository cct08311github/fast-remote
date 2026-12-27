using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace FastRemote.WindowsCheck;

/// <summary>
/// Looks from outside, on a thread of its own, whether one connection process shows a dialog of its own: from the line that
/// names it until the sign-in is over. With the certificate written down no warning may be seen, whatever the program's
/// reports say.
/// </summary>
internal sealed partial class WarningWatch
{
    private const string Dialog = "#32770";
    private readonly HashSet<string> _titles = [];
    private readonly HashSet<nint> _dialogs = [];
    private readonly Thread _thread;
    private volatile bool _isOver;
    private int _looks;
    private Exception? _problem;
    // What was seen, once the thread that writes the sets above has ended.
    private nint[] _seen = [];

    public int Process { get; }

    /// <summary>
    /// Whether the watch ran to its end: its thread ended without an error, after at least one look at the living process.
    /// To be asked after <see cref="Stop"/>, as what follows.
    /// </summary>
    public bool IsComplete { get; private set; }

    public bool SawNoDialog => _seen.Length == 0;

    public bool Saw(nint dialog) => _seen.Contains(dialog);

    /// <param name="also">The token of another user, to open that user's process where an administrator may not.</param>
    public WarningWatch(int process, SafeAccessTokenHandle? also = null)
    {
        Process = process;
        // Held from now on, so that the number cannot be that of another process as long as it is looked at.
        const uint synchronize = 0x100000;
        const int noSuchProcess = 87;
        var handle = OpenProcess(synchronize, 0, process);
        var error = Marshal.GetLastPInvokeError();
        if (handle == 0 && also is not null)
            (handle, error) = WindowsIdentity.RunImpersonated(also, () => (OpenProcess(synchronize, 0, process), Marshal.GetLastPInvokeError()));
        // One that has ended already is not looked at, which is no error of the watch.
        if (handle == 0 && error != noSuchProcess) _problem = new InvalidOperationException($"OpenProcess, error {error}");
        _thread = new Thread(() =>
        {
            try
            {
                // Waiting for no time says whether it still runs: 0 that it has ended.
                const int ended = 0, runs = 0x102;
                for (; !_isOver && handle != 0; Thread.Sleep(10))
                {
                    var waited = WaitForSingleObject(handle, 0);
                    if (waited == ended) break;
                    // Anything else says nothing, so the watch is not complete.
                    if (waited != runs)
                    {
                        _problem = new InvalidOperationException($"WaitForSingleObject returned {waited}, error {Marshal.GetLastPInvokeError()}");
                        break;
                    }
                    foreach (var window in MainWindow.ShownOfProcess(process))
                        if (MainWindow.ClassOf(window) == Dialog)
                        {
                            _dialogs.Add(window);
                            _titles.Add(MainWindow.ReadText(window));
                        }
                    _looks++;
                }
            }
            catch (Exception problem) when (problem is not OutOfMemoryException) { _problem = problem; }
            finally
            {
                if (handle != 0) CloseHandle(handle);
            }
        }) { IsBackground = true, Name = "Warnings of a connection" };
        _thread.Start();
    }

    /// <summary>Ends the watch. It passes only when it ran to its end and saw no dialog.</summary>
    public (bool Passed, string Facts) Stop()
    {
        _isOver = true;
        if (!_thread.Join(5000)) return (false, $"the watch of the connection process {Process} for a warning did not end");
        _seen = [.. _dialogs];
        IsComplete = _problem is null && _looks > 0;
        var seen = _titles.Count == 0 ? "no dialog" : $"A DIALOG with the title \"{string.Join("\", \"", _titles)}\"";
        return (IsComplete && SawNoDialog,
            $"the connection process {Process}, seen from outside in {_looks} look(s): {seen}{(_problem is null ? "" : $"; the watch stopped: {_problem.Message}")}" +
            (_looks == 0 && _problem is null ? "; there was no look at the living process, so this says nothing" : ""));
    }

    [LibraryImport("kernel32", SetLastError = true)] private static partial nint OpenProcess(uint access, int inherit, int process);
    [LibraryImport("kernel32", SetLastError = true)] private static partial int WaitForSingleObject(nint handle, uint milliseconds);
    [LibraryImport("kernel32")] private static partial int CloseHandle(nint handle);
}

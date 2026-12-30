namespace FastRemote.Core;

/// <summary>
/// At most one unused RDP process. Taking it never waits for a start. The chosen process belongs to that tab alone,
/// even if the tab goes away before it can use it. Disposing an unused process must release the caller promptly.
/// </summary>
public sealed class RdpStandby<T>(Func<CancellationToken, T> prepare, Action<Exception> failed) : IDisposable where T : class, IDisposable
{
    private readonly Lock _gate = new();
    private bool _wanted, _closed;
    private CancellationTokenSource? _starting;
    private T? _ready;

#if FASTREMOTE_CHECKS
    private Task _work = Task.CompletedTask;
    public Task Work { get { lock (_gate) return _work; } }
    public T? Ready { get { lock (_gate) return _ready; } }
#endif

    public void Want(bool needed)
    {
        lock (_gate)
        {
            if (_closed || needed == _wanted) return;
            _wanted = needed;
            if (needed) Fill();
            else Stop();
        }
    }

    public T? Take()
    {
        lock (_gate)
        {
            var next = _ready;
            _ready = null;
            Fill();
            return next;
        }
    }

    private void Fill()
    {
        if (!_wanted || _starting is not null || _ready is not null) return;
        var start = _starting = new CancellationTokenSource();
#if FASTREMOTE_CHECKS
        _work =
#else
        _ =
#endif
            Task.Run(() => Prepare(start));
    }

    private void Prepare(CancellationTokenSource start)
    {
        T? spare = null;
        try
        {
            if (!start.IsCancellationRequested) spare = prepare(start.Token);
        }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            // A later open starts its own process. No retry loop if the computer refuses a start.
            if (!start.IsCancellationRequested) failed(problem);
        }
        finally
        {
            lock (_gate)
            {
                _starting = null;
                if (start.IsCancellationRequested)
                {
                    spare?.Dispose();
                    // The last RDP host disappeared and another may have been added in the meantime.
                    Fill();
                }
                else _ready = spare;
                start.Dispose();
            }
        }
    }

    private void Stop()
    {
        _wanted = false;
        _starting?.Cancel();
        _ready?.Dispose();
        _ready = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _closed = true;
            Stop();
        }
    }
}

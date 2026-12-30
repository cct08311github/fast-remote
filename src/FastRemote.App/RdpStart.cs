using System.Diagnostics;
using System.Text;
using FastRemote.Core;
using FastRemote.Rdp;

namespace FastRemote.App;

internal sealed partial class RdpProcess
{
    /// <summary>
    /// Owns the Job until one tab takes it, with no address, account, password or right to read a server record.
    /// A process discarded here cannot go back to the standby slot.
    /// </summary>
    internal sealed class Start : IDisposable
    {
        private ConnectionProcess? _child;
        private string? _sid, _recordedHost;
        public long? PreparedAfter { get; private set; }

#if FASTREMOTE_CHECKS
        // Capture the mode of this start. The checks can change it again while the process starts.
        private readonly bool _forTests = ForTests, _signsInHere = SignsInHere, _showsErrors = ShowsErrors;
        private readonly SessionCommand? _also = AlsoSend;
        private string? _name;
        private long _containerTime;
        public SessionCommand? FirstCommand => _forTests ? _also : null;
        public bool WithErrors => _forTests || _showsErrors;
        public int Id => _child?.Id ?? 0;
        public void EndForCheck() => _child!.Kill();
#endif
        private Start() { }

        public bool Alive => _child is { } child && !child.WaitForExit(0);

        /// <summary>A spare can never be a process with ordinary integrity, including in a check.</summary>
        public static Start Prepare(CancellationToken stop)
        {
            var spare = new Start();
#if FASTREMOTE_CHECKS
            if (spare._signsInHere || spare._forTests || spare._also is not null)
                throw new InvalidOperationException("Only an ordinary low-integrity session can be prepared.");
#endif
            return spare.Launch(stop, standby: true);
        }

        /// <summary>Take a ready process without waiting or start one expressly for this attempt in the background.</summary>
        public static Task<Start> ForTab(RdpStandby<Start> standby, CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            if (standby.Take() is { } spare)
            {
                if (spare.Alive
#if FASTREMOTE_CHECKS
                    && !SignsInHere && !ForTests && AlsoSend is null && ShowsErrors == spare._showsErrors
#endif
                    ) return Task.FromResult(spare);
                spare.Dispose();
            }
            var own = new Start();
            return Task.Run(() => own.Launch(stop, standby: false), stop);
        }

        private Start Launch(CancellationToken stop, bool standby)
        {
            var clock = Stopwatch.StartNew();
            stop.ThrowIfCancellationRequested();
            // A new container for just this one process. Start takes it over, also on failure.
#if FASTREMOTE_CHECKS
            var container = _signsInHere ? null : Program.LoopbackContainers
                ? AppContainer.CreateForLoopbackTest(Program.Containers, ControlRecord.Withdraw) : Contain();
            _containerTime = clock.ElapsedMilliseconds;
            _sid = container?.SidText;
            _name = container?.Name;
            _child = ConnectionProcess.Start(Environment.ProcessPath!, _forTests ? ["--rdp-session", "--for-tests"] : ["--rdp-session"],
                errors: _forTests || _showsErrors, level: container is null ? ConnectionLevel.Medium : ConnectionLevel.Low, container: container);
#else
            var container = Contain();
            _sid = container.SidText;
            _child = ConnectionProcess.Start(Environment.ProcessPath!, ["--rdp-session"], errors: false,
                level: ConnectionLevel.Low, container: container);
#endif
            try
            {
                if (standby)
                {
                    // No control or window until "open". A spare has no watchdog yet, so bound its one exchange.
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    limit.CancelAfter(TimeSpan.FromSeconds(10));
                    using (limit.Token.Register(_child.Kill))
                    {
                        CommandPipe.Write(_child.Input, new SessionCommand("prepare"), static (_, _) => throw new InvalidOperationException());
                        using var reply = new StreamReader(_child.Output, Encoding.UTF8, leaveOpen: true);
                        if (ReadLine(reply) is not { } line || ProtocolJson.ReadEvent(line) is not { Kind: "prepared", Window: 0 })
                            throw new InvalidDataException("The spare process did not finish starting.");
                    }
                    limit.Token.ThrowIfCancellationRequested();
                    PreparedAfter = clock.ElapsedMilliseconds;
                }
                stop.ThrowIfCancellationRequested();
                return this;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        // Remember which read entry to withdraw even if adding it only partly succeeds.
        private AppContainer Contain() => AppContainer.Create(Program.Containers, Containers.NewName(),
            sid => _recordedHost is null || ControlRecord.Withdraw(sid, _recordedHost));

        /// <summary>On the window thread, only after the tab and the certificate were checked again.</summary>
        public RdpProcess Open(SessionCommand open, string? recordedHost, Action<SessionEvent> happened)
        {
            var child = _child ?? throw new ObjectDisposedException(nameof(Start));
#if FASTREMOTE_CHECKS
            var clock = Stopwatch.StartNew();
#endif
            if (recordedHost is not null && _sid is not null)
            {
                _recordedHost = recordedHost;
                ControlRecord.Allow(recordedHost, _sid);
            }
#if FASTREMOTE_CHECKS
            LastContainerMilliseconds = _containerTime + clock.ElapsedMilliseconds;
            if (_name is not null && (_forTests || _showsErrors))
                Console.WriteLine($"container {_name} made in {LastContainerMilliseconds} ms for process {child.Id}");
#endif
            var used = new RdpProcess(this, child, open, happened);
            _child = null;
            return used;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _child, null) is not { } child) return;
            child.Kill();
            // Waiting for the Job and cleaning its container never holds up the main window.
            _ = Task.Run(child.Dispose);
        }
    }
}

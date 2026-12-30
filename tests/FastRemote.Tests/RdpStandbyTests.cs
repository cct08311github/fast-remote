using FastRemote.Core;
using FastRemote.Rdp;
using Xunit;

namespace FastRemote.Tests;

public sealed class RdpStandbyTests
{
    private sealed class Child : IDisposable
    {
        public int Stops { get; private set; }
        public void Dispose() => Stops++;
    }

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task OnlyOneIsPreparedAndEachIsTakenOnce()
    {
        var starts = 0;
        using var standby = new RdpStandby<Child>(_ => { Interlocked.Increment(ref starts); return new Child(); }, ex => Assert.Fail(ex.Message));
        Assert.Null(standby.Take());
        Assert.Equal(0, starts);
        standby.Want(true);
        standby.Want(true);
        await standby.Work.WaitAsync(Limit);
        Assert.Equal(1, starts);
        using var first = Assert.IsType<Child>(standby.Take());
        await standby.Work.WaitAsync(Limit);
        using var next = Assert.IsType<Child>(standby.Take());
        Assert.NotSame(first, next);
        await standby.Work.WaitAsync(Limit);
        Assert.Equal(3, starts);
        standby.Dispose();
        Assert.Equal(0, first.Stops);
        Assert.Equal(0, next.Stops);
        Assert.Null(standby.Take());
    }

    [Fact]
    public async Task AnOpenDoesNotWaitForTheSpareOrBorrowItTwice()
    {
        using var waiting = new ManualResetEventSlim();
        using var ready = new ManualResetEventSlim();
        var starts = 0;
        using var standby = new RdpStandby<Child>(token =>
        {
            Interlocked.Increment(ref starts);
            waiting.Set();
            if (!ready.Wait(Limit, token)) throw new TimeoutException();
            return new Child();
        }, ex => Assert.Fail(ex.Message));
        standby.Want(true);
        Assert.True(waiting.Wait(Limit));
        Assert.Null(standby.Take());
        Assert.Null(standby.Take());
        Assert.Equal(1, starts);
        ready.Set();
        await standby.Work.WaitAsync(Limit);
        using var one = standby.Take();
        Assert.NotNull(one);
        await standby.Work.WaitAsync(Limit);
        Assert.Equal(2, starts);
    }

    [Fact]
    public async Task RemovingTheLastHostOrClosingStopsTheSpareExactlyOnce()
    {
        var made = new List<Child>();
        var standby = new RdpStandby<Child>(_ => { var child = new Child(); made.Add(child); return child; }, ex => Assert.Fail(ex.Message));
        standby.Want(true);
        await standby.Work.WaitAsync(Limit);
        standby.Want(false);
        Assert.Null(standby.Take());
        Assert.Equal(1, Assert.Single(made).Stops);
        standby.Want(true);
        await standby.Work.WaitAsync(Limit);
        standby.Dispose();
        standby.Dispose();
        standby.Want(true);
        Assert.Null(standby.Take());
        Assert.Equal(2, made.Count);
        Assert.All(made, child => Assert.Equal(1, child.Stops));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACancelledStartThatStillFinishesIsNeverGivenToATab(bool closing)
    {
        var late = new Child();
        var starts = 0;
        using var waiting = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        using var standby = new RdpStandby<Child>(token =>
        {
            if (Interlocked.Increment(ref starts) != 1) return new Child();
            waiting.Set();
            if (!finish.Wait(Limit)) throw new TimeoutException();
            Assert.True(token.IsCancellationRequested);
            return late;
        }, ex => Assert.Fail(ex.Message));
        standby.Want(true);
        Assert.True(waiting.Wait(Limit));
        var old = standby.Work;
        if (closing) standby.Dispose();
        else standby.Want(false);
        standby.Want(true);
        Assert.Equal(1, starts);
        finish.Set();
        await old.WaitAsync(Limit);
        await standby.Work.WaitAsync(Limit);
        Assert.Equal(1, late.Stops);
        Assert.Equal(closing ? 1 : 2, starts);
        using var child = standby.Take();
        if (closing) Assert.Null(child);
        else Assert.NotSame(late, Assert.IsType<Child>(child));
    }

    [Fact]
    public async Task AStartFailureDoesNotCauseARetryLoopOrBlockTheNextOpen()
    {
        var starts = 0;
        var errors = new List<Exception>();
        using var standby = new RdpStandby<Child>(_ => ++starts == 1 ? throw new IOException() : new Child(), errors.Add);
        standby.Want(true);
        await standby.Work.WaitAsync(Limit);
        Assert.IsType<IOException>(Assert.Single(errors));
        standby.Want(true);
        Assert.Equal(1, starts);
        Assert.Null(standby.Take());
        await standby.Work.WaitAsync(Limit);
        Assert.Equal(2, starts);
        using var available = standby.Take();
        Assert.NotNull(available);
    }

    [Fact]
    public async Task TwoConcurrentRequestsNeverAcquireTheSameProcess()
    {
        var spare = new Child();
        var starts = 0;
        using var release = new ManualResetEventSlim();
        using var standby = new RdpStandby<Child>(token =>
        {
            if (Interlocked.Increment(ref starts) == 1) return spare;
            if (!release.Wait(Limit, token)) throw new TimeoutException();
            return new Child();
        }, ex => Assert.Fail(ex.Message));
        standby.Want(true);
        await standby.Work.WaitAsync(Limit);
        var taken = await Task.WhenAll(Task.Run(standby.Take), Task.Run(standby.Take)).WaitAsync(Limit);
        Assert.Same(spare, Assert.Single(taken, child => child is not null));
        Assert.Single(taken, child => child is null);
        release.Set();
        await standby.Work.WaitAsync(Limit);
        Assert.Equal(2, starts);
        Assert.NotSame(spare, standby.Ready);
        spare.Dispose();
    }

    [Fact]
    public void OnlyAnEmptyPreparationCanPrecedeOpen()
    {
        var open = new SessionCommand("open") { Width = 900, Height = 600 };
        var prepare = new SessionCommand("prepare");
        var times = 0;
        SessionCommand? Read(params SessionCommand[] commands)
        {
            using var pipe = new MemoryStream();
            foreach (var command in commands)
                Assert.Null(CommandPipe.Write(pipe, command, (_, _) => throw new InvalidOperationException()));
            pipe.Position = 0;
            return CommandPipe.ReadOpen(pipe, () => times++);
        }
        Assert.Equal(open, Read(open));
        Assert.Null(Read(prepare with { Parent = 123 }, open));
        Assert.Null(Read(prepare with { Settings = new ConnectionSettings { Host = "" } }, open));
        Assert.Null(Read(open with { Settings = new ConnectionSettings { Host = "" } }));
        Assert.Null(Read(new SessionCommand("connect")));
        Assert.Equal(0, times);
        Assert.Equal(open, Read(prepare, open));
        Assert.Equal(1, times);
        Assert.Null(Read(prepare, prepare, open));
        Assert.Null(Read(prepare));
        Assert.Equal(3, times);
    }
}

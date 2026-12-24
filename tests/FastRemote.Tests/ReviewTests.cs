using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class ReviewTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fastremote").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private sealed class Plain : IProtection
    {
        public byte[] Protect(byte[] data, string purpose) => [.. data];
        public byte[] Open(byte[] secret, string purpose) => [.. secret];
    }

    private Store Make() => new(_folder, new Plain()) { Wait = _ => Thread.Sleep(1) };
    private string At(string name) => Path.Combine(_folder, name);
    private static Inventory With(Inventory list, string name) =>
        list with { Hosts = [.. list.Hosts, new Host { Id = Guid.NewGuid(), Name = name, Address = name, Protocol = Protocol.Rdp }] };
    private IEnumerable<string> Names() => Make().Load().Inventory.Hosts.Select(h => h.Name);

    [Fact]
    public void ASaveInTheMiddleOfAnotherIsRefusedAndNotLost()
    {
        Make().Save(With(new Inventory(), "first"));
        Store one = Make(), two = Make();
        two.Wait = _ => { };
        var (mine, theirs) = (one.Load().Inventory, two.Load().Inventory);
        Exception? refused = null;
        var isDone = false;
        one.BeforeStep = step =>
        {
            if (isDone || !step.StartsWith("write hosts.json", StringComparison.Ordinal)) return;
            isDone = true;
            refused = Record.Exception(() => two.Save(With(theirs, "theirs")));
        };
        one.Save(With(mine, "mine"));
        Assert.True(isDone);
        Assert.True(refused is IOException || Names().Contains("theirs"), "A change was lost without a word.");
    }

    [Fact]
    public async Task SavesAtTheSameTimeNeverLoseAChangeWithoutAWord()
    {
        Make().Save(new Inventory());
        var saved = new System.Collections.Concurrent.ConcurrentBag<string>();
        await Task.WhenAll(Enumerable.Range(0, 4).Select(who => Task.Run(() =>
        {
            for (var i = 0; i < 25; i++)
            {
                try
                {
                    var store = Make();
                    store.Save(With(store.Load().Inventory, $"{who}-{i}"));
                    saved.Add($"{who}-{i}");
                }
                catch (IOException) { }
            }
        }, TestContext.Current.CancellationToken)));
        Assert.NotEmpty(saved);
        Assert.Empty(saved.Except(Names()));
    }

    [Fact]
    public void AFileThatChangesJustBeforeItIsReplacedStays()
    {
        Make().Save(With(new Inventory(), "first"));
        var store = Make();
        var list = store.Load().Inventory;
        store.BeforeStep = step => { if (step == "replace hosts.json") File.WriteAllText(At("hosts.json"), "written by another"); };
        Assert.Throws<IOException>(() => store.Save(With(list, "mine")));
        Assert.Equal("written by another", File.ReadAllText(At("hosts.json")));
    }

    [Fact]
    public void NothingIsWrittenWhileAnotherHasTheLock()
    {
        Make().Save(With(new Inventory(), "first"));
        var before = File.ReadAllBytes(At("hosts.json"));
        using var held = new FileStream(At("hosts.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var store = Make();
        store.Wait = _ => { };
        Assert.Throws<IOException>(() => store.Save(With(new Inventory(), "second")));
        Assert.Equal(before, File.ReadAllBytes(At("hosts.json")));
    }

    [Fact]
    public void TheFirstSaveHasABackupToo()
    {
        Make().Save(With(new Inventory(), "first"));
        File.WriteAllText(At("hosts.json"), "damaged");
        Assert.Equal(["first"], Names());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FreshFilesThatACrashLeftAreRemoved(bool bySaving)
    {
        Make().Save(With(new Inventory(), "first"));
        string[] left = ["hosts.json.new", "hosts.json.0123456789abcdef0123456789abcdef.new", "hosts.backup.json.new", "file.key.new", "hosts.broken-20261224-120000000-000.json.new"];
        string[] others = ["notes.new", "hosts.json.old.new", "other.json.new"];
        foreach (var name in left.Concat(others)) File.WriteAllText(At(name), "{\"secret\":\"AQID\"}");
        var store = Make();
        var list = store.Load().Inventory;
        if (bySaving)
        {
            foreach (var name in left) File.WriteAllText(At(name), "again");
            store.Save(With(list, "second"));
        }
        Assert.All(left, name => Assert.False(File.Exists(At(name)), name));
        Assert.All(others, name => Assert.True(File.Exists(At(name)), name));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMoveThatThrowsDoesNotTakeTheNewerOneOrTheActionsWithIt(bool doesTheNewerThrow)
    {
        var moves = new Moves();
        var done = new List<string>();
        var thrown = Record.Exception(() => moves.Run(_ =>
        {
            moves.Then(() => done.Add("action"));
            moves.Run(_ =>
            {
                done.Add("newer");
                if (doesTheNewerThrow) throw new InvalidOperationException("newer");
            });
            throw new InvalidOperationException("older");
        }));
        Assert.Equal("older", thrown?.Message);
        Assert.Equal(["newer", "action"], done);
        // And it runs again afterwards.
        Assert.True(moves.Run(_ => done.Add("later")));
        Assert.Equal("later", done[^1]);
    }

    [Fact]
    public void MovesThatAllThrowAndAskForAnotherEnd()
    {
        var moves = new Moves();
        var (runs, acted) = (0, false);
        void Move(Func<bool> _)
        {
            if (++runs > 100) return;
            moves.Then(() => acted = true);
            moves.Run(Move);
            throw new InvalidOperationException();
        }
        Assert.Throws<InvalidOperationException>(() => moves.Run(Move));
        Assert.InRange(runs, 2, 10);
        Assert.True(acted);
    }

    [Fact]
    public void NoTextAdvisesAnAccountWithoutASavedPassword()
    {
        var (_, text, _) = RdpReasons.Explain(99999, 0, false, saved: true);
        Assert.DoesNotContain("不儲存密碼", text);
        Assert.Contains("99999", text);
    }

    [Fact]
    public void AnUnknownCodeBeforeTheSignInSaysThatNlaIsNeeded()
    {
        const string sentence = "如果這台主機沒有開啟網路層級驗證（NLA），FastRemote 也會無法連線，這是為了不讓密碼送到無法確認的主機。";
        Assert.EndsWith(sentence, RdpReasons.Explain(99999, 0, wasIn: false, saved: true).Text);
        Assert.DoesNotContain(sentence, RdpReasons.Explain(99999, 0, wasIn: true, saved: true).Text);
        // A code with a known meaning says only that.
        Assert.DoesNotContain(sentence, RdpReasons.Explain(2055, 0, wasIn: false, saved: true).Text);
        Assert.DoesNotContain(sentence, RdpReasons.Explain(264, 0, wasIn: false, saved: true).Text);
    }
}

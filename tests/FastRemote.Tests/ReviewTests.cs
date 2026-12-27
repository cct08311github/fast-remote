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
            if (isDone || !step.StartsWith("write hosts2.json", StringComparison.Ordinal)) return;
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
        store.BeforeStep = step => { if (step == "replace hosts2.json") File.WriteAllText(At("hosts2.json"), "written by another"); };
        Assert.Throws<IOException>(() => store.Save(With(list, "mine")));
        Assert.Equal("written by another", File.ReadAllText(At("hosts2.json")));
    }

    [Fact]
    public void NothingIsWrittenWhileAnotherHasTheLock()
    {
        Make().Save(With(new Inventory(), "first"));
        var before = File.ReadAllBytes(At("hosts2.json"));
        using var held = new FileStream(At("hosts.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var store = Make();
        store.Wait = _ => { };
        Assert.Throws<IOException>(() => store.Save(With(new Inventory(), "second")));
        Assert.Equal(before, File.ReadAllBytes(At("hosts2.json")));
    }

    [Fact]
    public void TheFirstSaveHasABackupToo()
    {
        Make().Save(With(new Inventory(), "first"));
        File.WriteAllText(At("hosts2.json"), "damaged");
        Assert.Equal(["first"], Names());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FreshFilesThatACrashLeftAreRemoved(bool bySaving)
    {
        Make().Save(With(new Inventory(), "first"));
        string[] left = ["hosts2.json.new", "hosts2.json.0123456789abcdef0123456789abcdef.new", "hosts2.backup.json.new", "file.key.new", "hosts2.broken-20261224-120000000-000.json.new"];
        string[] others = ["notes.new", "hosts2.json.old.new", "other.json.new"];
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
    public void AReadOnlyLockFileStopsNeitherReadingNorSaving()
    {
        Make().Save(With(new Inventory(), "first"));
        File.SetAttributes(At("hosts.lock"), FileAttributes.ReadOnly);
        try
        {
            var store = Make();
            var list = store.Load().Inventory;
            Assert.Equal(["first"], list.Hosts.Select(h => h.Name));
            store.Save(With(list, "second"));
            Assert.Equal(["first", "second"], Names());
        }
        finally { File.SetAttributes(At("hosts.lock"), FileAttributes.Normal); }
    }

    [Fact]
    public void WithALockThatCannotBeOpenedTheListIsShownAndNothingIsWritten()
    {
        Make().Save(With(new Inventory(), "first"));
        File.Delete(At("hosts.lock"));
        Directory.CreateDirectory(At("hosts.lock"));
        Refused();
    }

    [Fact]
    public void InAFolderWhereNoFileCanBeMadeTheListIsShownAndNothingIsWritten()
    {
        // Windows has no such mark for a folder.
        if (OperatingSystem.IsWindows()) return;
        Make().Save(With(new Inventory(), "first"));
        File.Delete(At("hosts.lock"));
        File.SetUnixFileMode(_folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try { Refused(); }
        finally { File.SetUnixFileMode(_folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
    }

    /// <summary>The list can be read, and a save says why it does not happen.</summary>
    private void Refused()
    {
        var before = File.ReadAllBytes(At("hosts2.json"));
        var store = Make();
        var (list, trust) = store.Load();
        Assert.Equal(Trust.Intact, trust);
        Assert.Equal(["first"], list.Hosts.Select(h => h.Name));
        var refused = Assert.Throws<UnauthorizedAccessException>(() => store.Save(With(list, "second")));
        Assert.Contains("hosts.lock", refused.Message);
        Assert.Contains("沒有寫入任何資料", refused.Message);
        Assert.Equal(before, File.ReadAllBytes(At("hosts2.json")));
        Assert.Empty(Directory.GetFiles(_folder, "*.new"));
    }

    [Fact]
    public void ABusyLockAtTheStartStillShowsAListThatThisProgramSigned()
    {
        Make().Save(With(new Inventory(), "first"));
        var fresh = At("hosts2.json.0123456789abcdef0123456789abcdef.new");
        File.WriteAllText(fresh, "being written by the one that has the lock");
        using var held = new FileStream(At("hosts.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var store = Make();
        store.Wait = _ => { };
        var (list, trust) = store.Load();
        Assert.Equal(Trust.Intact, trust);
        Assert.Equal(["first"], list.Hosts.Select(h => h.Name));
        Assert.True(File.Exists(fresh));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("damaged")]
    [InlineData("changed")]
    public void ABusyLockAtTheStartAsksForANewStartWhenTheFileIsNotOurs(string? main)
    {
        Make().Save(With(new Inventory(), "first"));
        if (main is null) File.Delete(At("hosts2.json"));
        // A whole list that is not as this program signed it.
        else if (main == "changed") File.WriteAllText(At("hosts2.json"), File.ReadAllText(At("hosts2.json")).Replace("first", "other"));
        else File.WriteAllText(At("hosts2.json"), main);
        using var held = new FileStream(At("hosts.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var store = Make();
        store.Wait = _ => { };
        var refused = Assert.Throws<IOException>(() => store.Load());
        Assert.Equal(Store.BusyAtStart, refused.Message);
        Assert.Contains("重新啟動 FastRemote", refused.Message);
    }

    [Theory]
    [InlineData("written elsewhere")]
    [InlineData("the move fails")]
    public void ASaveThatFailsLeavesNoFreshFile(string how)
    {
        Make().Save(With(new Inventory(), "first"));
        var store = Make();
        var list = store.Load().Inventory;
        store.BeforeStep = step =>
        {
            if (step != "replace hosts2.json") return;
            if (how == "written elsewhere") File.WriteAllText(At("hosts2.json"), "written by another");
            else throw new IOException("the move");
        };
        Assert.Throws<IOException>(() => store.Save(With(list, "mine")));
        Assert.Empty(Directory.GetFiles(_folder, "*.new"));
    }

    [Fact]
    public void WhenTheFreshFileCannotBeRemovedTheFirstErrorIsStillTheOneThatCounts()
    {
        Make().Save(With(new Inventory(), "first"));
        var store = Make();
        var list = store.Load().Inventory;
        var tried = false;
        store.BeforeStep = step =>
        {
            if (step == "replace hosts2.json") throw new IOException("the move");
            if (!step.StartsWith("delete ", StringComparison.Ordinal)) return;
            tried = true;
            throw new IOException("the removal");
        };
        Assert.Equal("the move", Assert.Throws<IOException>(() => store.Save(With(list, "mine"))).Message);
        Assert.True(tried);
    }

    [Fact]
    public void AfterMovesThatFailSomeoneIsToldToLookAgain()
    {
        var moves = new Moves();
        var (told, runs, order) = (0, 0, new List<string>());
        void Move(Func<bool> _)
        {
            if (++runs > 100) return;
            moves.Then(() => order.Add("action"));
            moves.Run(Move);
            throw new InvalidOperationException();
        }
        Assert.Throws<InvalidOperationException>(() => moves.Run(Move, () => { told++; order.Add("told"); }));
        Assert.Equal(1, told);
        // Before what waited, so that nothing of it counts on a move that did not happen.
        Assert.Equal("told", order[0]);
        Assert.Throws<InvalidOperationException>(() => moves.Run(_ => throw new InvalidOperationException(), () => told++));
        Assert.Equal(2, told);
    }

    [Fact]
    public void NobodyIsToldToLookAgainWhenTheNewestMoveWasMade()
    {
        var moves = new Moves();
        var told = 0;
        Assert.True(moves.Run(_ => { }, () => told++));
        Assert.Throws<InvalidOperationException>(() => moves.Run(_ =>
        {
            moves.Run(_ => { });
            throw new InvalidOperationException();
        }, () => told++));
        Assert.Equal(0, told);
    }

    [Fact]
    public void AMoveThatFailsInALookDoesNotEndTheLook()
    {
        var noted = new List<string>();
        var told = new List<string>();
        var guard = new LookGuard(problem => noted.Add(problem.Message), problem => told.Add(problem.Message));
        var seen = 0;
        void Look()
        {
            guard.Move(() => throw new InvalidOperationException("first"));
            // The second move of a look is still tried.
            guard.Move(() => { seen++; throw new InvalidOperationException("second"); });
            seen++;
        }
        guard.During(Look);
        Assert.Equal(2, seen);
        Assert.Equal(["first"], noted);
        // Once for each look.
        guard.During(Look);
        Assert.Equal(["first", "first"], noted);
        // The person is told once only.
        Assert.Equal(["first"], told);
        // Outside a look the error goes on.
        Assert.Throws<InvalidOperationException>(() => guard.Move(() => throw new InvalidOperationException()));
        Assert.Equal(2, noted.Count);
    }

    [Fact]
    public void ARequestThatWaitsIsNotSentAfterAFailedMoveAndIsAskedForAgainAfterASuccessfulOne()
    {
        var moves = new Moves();
        var held = new HeldRequest<string>();
        var sent = new List<string>();
        var isStuck = false;
        Assert.Throws<InvalidOperationException>(() => moves.Run(_ =>
        {
            moves.Then(() => held.Send("front", true, isStuck, sent.Add));
            throw new InvalidOperationException();
        }, () => isStuck = true));
        Assert.Empty(sent);
        // The next look makes the move again.
        moves.Run(_ => isStuck = false);
        Assert.Equal("front", held.Take(_ => true));
        // Once only.
        Assert.Null(held.Take(_ => true));
    }

    [Fact]
    public void ARequestForTheKeyboardIsOnlyKeptWhileItIsStuckAndWanted()
    {
        var held = new HeldRequest<string>();
        var sent = new List<string>();
        held.Send("now", true, false, sent.Add);
        held.Send("unwanted", false, false, sent.Add);
        held.Send("unwanted and stuck", false, true, sent.Add);
        Assert.Equal(["now"], sent);
        Assert.Null(held.Take(_ => true));
        // The newest one counts.
        held.Send("older", true, true, sent.Add);
        held.Keep("newer");
        Assert.Equal("newer", held.Take(_ => true));
        // Not one that is not in front any more, and not one that has ended.
        held.Keep("behind");
        Assert.Null(held.Take(_ => false));
        Assert.Null(held.Take(_ => true));
        held.Keep("ended");
        held.Forget("ended");
        Assert.Null(held.Take(_ => true));
    }

    [Fact]
    public void ARequestThatWaitsIsDroppedWhenTheKeyboardIsGivenElsewhere()
    {
        var held = new HeldRequest<string>();
        held.Keep("behind the dialog");
        held.Drop();
        Assert.Null(held.Take(_ => true));
        // The next one is kept again.
        held.Keep("next");
        Assert.Equal("next", held.Take(_ => true));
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
        const string sentence = "如果這台主機不支援網路層級驗證（NLA），FastRemote 也會無法連線，這是為了不讓密碼送到無法確認的主機。";
        Assert.EndsWith(sentence, RdpReasons.Explain(99999, 0, wasIn: false, saved: true).Text);
        Assert.DoesNotContain(sentence, RdpReasons.Explain(99999, 0, wasIn: true, saved: true).Text);
        // A code with a known meaning says only that.
        Assert.DoesNotContain(sentence, RdpReasons.Explain(2055, 0, wasIn: false, saved: true).Text);
        Assert.DoesNotContain(sentence, RdpReasons.Explain(264, 0, wasIn: false, saved: true).Text);
    }
}

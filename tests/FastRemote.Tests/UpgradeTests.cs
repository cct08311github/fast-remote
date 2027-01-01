using System.Security.Cryptography;
using System.Text;
using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

/// <summary>Format 2 has its own files. The files of version 0.1 stay for the old program.</summary>
public sealed class UpgradeTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fastremote").FullName;
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);
    public void Dispose() => Directory.Delete(_folder, true);
    private Store Store() => new(_folder, new FakeProtection()) { Wait = _ => { } };
    private string At(string name) => Path.Combine(_folder, name);
    private byte[] Bytes(string name) => File.ReadAllBytes(At(name));
    private string Text(string name) => File.ReadAllText(At(name));

    private const string Old = """
        {"hosts":[{"id":"00000000-0000-0000-0000-000000000001","name":"NAME","address":"192.0.2.1","note":"","allowed":"Rdp 9:192.0.2.1 3389 1:u 0: 00000000-0000-0000-0000-000000000002","account":"00000000-0000-0000-0000-000000000002"}],
         "groups":[],"accounts":[{"id":"00000000-0000-0000-0000-000000000002","name":"n","user":"u","domain":"","secret":"AQID"}],"servers":[]}
        """;

    private byte[] Signed(string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        return [.. "FastRemote 1 "u8, .. Encoding.ASCII.GetBytes(Convert.ToHexString(HMACSHA256.HashData(_key, body))), (byte)'\n', .. body];
    }

    /// <summary>A file as version 0.1 wrote it.</summary>
    private void WriteOld(string name, string host)
    {
        File.WriteAllBytes(At("file.key"), new FakeProtection().Protect(_key, "FastRemote file key"));
        File.WriteAllBytes(At(name), Signed(Old.Replace("NAME", host)));
    }

    private void TwoOld()
    {
        WriteOld("hosts.backup.json", "first");
        WriteOld("hosts.json", "second");
    }

    /// <summary>What version 0.1 checks before it takes a file as its own.</summary>
    private void IsOfVersionOne(string name)
    {
        var bytes = Bytes(name);
        var line = Array.IndexOf(bytes, (byte)'\n');
        Assert.Equal("FastRemote 1 " + Convert.ToHexString(HMACSHA256.HashData(_key, bytes[(line + 1)..])), Encoding.ASCII.GetString(bytes, 0, line));
    }

    private Dictionary<string, string> Everything() =>
        Directory.GetFiles(_folder).Where(f => !f.EndsWith("hosts.lock", StringComparison.Ordinal)).ToDictionary(f => Path.GetFileName(f), f => Convert.ToBase64String(File.ReadAllBytes(f)));

    private static Inventory NoPassword(Inventory list) => list with { Accounts = [.. list.Accounts.Select(a => a with { Secret = null })] };
    private static Inventory Renamed(Inventory list, string name) => list with { Hosts = [list.Hosts[0] with { Name = name }] };
    private string Name(Store store) => store.Load().Inventory.Hosts.Single().Name;

    [Fact]
    public void TheUpgradeWritesNewFilesAndLeavesTheOldOnes()
    {
        TwoOld();
        var (old, backup) = (Bytes("hosts.json"), Bytes("hosts.backup.json"));
        var store = Store();
        var (list, trust) = store.Load();
        Assert.Equal(Trust.Intact, trust);
        Assert.True(list.MaySendPassword(list.Hosts[0]));
        Assert.True(store.Save(Renamed(list, "third")));

        Assert.Equal(old, Bytes("hosts.json"));
        Assert.Equal(backup, Bytes("hosts.backup.json"));
        Assert.StartsWith("FastRemote 2 ", Text("hosts2.json"));
        Assert.StartsWith("FastRemote 2 ", Text("hosts2.backup.json"));
        Assert.True(File.Exists(At("hosts2.mark")));
        Assert.Equal("third", Name(Store()));
    }

    // A stop, as when the program is killed: nothing after that step happens.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStopAtAnyStepOfTheUpgradeLosesNothingAndBringsNothingBack(bool forget)
    {
        var steps = 0;
        for (var at = 0; ; at++)
        {
            foreach (var file in Directory.GetFiles(_folder)) File.Delete(file);
            TwoOld();
            var store = Store();
            var next = Renamed(store.Load().Inventory, "third");
            if (forget) next = NoPassword(next);
            var step = 0;
            store.BeforeStep = _ => { if (step++ == at) throw new OperationCanceledException(); };
            var stopped = Record.Exception(() => store.Save(next)) is OperationCanceledException;

            var after = Store();
            var (list, trust) = after.Load();
            Assert.Equal(Trust.Intact, trust);
            var saved = list.Hosts.Single().Name == "third";
            Assert.True(saved || list.Hosts.Single().Name == "second", $"step {at}");
            Assert.Equal(saved && forget ? null : new byte[] { 1, 2, 3 }, list.Accounts.Single().Secret);
            Assert.True(after.Save(NoPassword(list)), $"step {at}");
            foreach (var file in Directory.GetFiles(_folder)) Assert.False(File.ReadAllText(file, Encoding.Latin1).Contains("AQID"), $"step {at}: {file}");
            IsOfVersionOne("hosts.json");
            IsOfVersionOne("hosts.backup.json");
            if (!stopped) break;
            steps++;
        }
        Assert.True(steps >= (forget ? 10 : 6), $"{steps} steps");
    }

    [Fact]
    public void ASaveOverAListThatAnotherWindowWroteFailsAtOnce()
    {
        Store().Save(Sample.Inventory());
        var (one, two) = (Store(), Store());
        var (mine, theirs) = (one.Load().Inventory, two.Load().Inventory);
        one.Save(mine with { Hosts = [] });
        var written = Bytes("hosts2.json");
        Assert.Throws<IOException>(() => two.Save(theirs));
        Assert.Equal(written, Bytes("hosts2.json"));
    }

    [Fact]
    public void OfTwoWindowsThatUpgradeOnlyTheFirstSaves()
    {
        TwoOld();
        var (one, two) = (Store(), Store());
        var (mine, theirs) = (one.Load().Inventory, two.Load().Inventory);
        one.Save(NoPassword(mine));
        Assert.Throws<IOException>(() => two.Save(theirs));
        Assert.Null(Store().Load().Inventory.Accounts.Single().Secret);
        // Also when what the first one wrote is gone by then: the old list does not come back.
        File.Delete(At("hosts2.json"));
        Assert.Throws<IOException>(() => two.Save(theirs));
        File.Delete(At("hosts2.backup.json"));
        Assert.Throws<IOException>(() => two.Save(theirs));
        Assert.False(File.Exists(At("hosts2.json")));
    }

    [Theory]
    [InlineData("write hosts2.json.new")]
    [InlineData("replace hosts2.json")]
    [InlineData("write hosts2.mark.new")]
    public void ASaveInTheMiddleOfAnUpgradeIsRefused(string at)
    {
        TwoOld();
        var (one, two) = (Store(), Store());
        var (mine, theirs) = (one.Load().Inventory, two.Load().Inventory);
        Exception? refused = null;
        one.BeforeStep = step => { if (step == at) refused ??= Record.Exception(() => two.Save(theirs)); };
        one.Save(mine);
        Assert.IsType<IOException>(refused);
    }

    private const string WrittenElsewhere = "清單已被另一個 FastRemote";

    private void NothingIsWritten(Store store, Inventory list)
    {
        var before = Everything();
        // Not one step that changes a file is begun.
        store.BeforeStep = Assert.Fail;
        Assert.StartsWith(WrittenElsewhere, Assert.Throws<IOException>(() => store.Save(list)).Message);
        store.BeforeStep = null;
        Assert.Equal(before, Everything());
        Assert.False(File.Exists(At("hosts2.json")));
        Assert.False(File.Exists(At("hosts2.mark")));
    }

    [Fact]
    public void WhatTheOldProgramSavedSinceTheListWasReadIsNotLeftOut()
    {
        TwoOld();
        var store = Store();
        var list = store.Load().Inventory;
        WriteOld("hosts.json", "added since");
        NothingIsWritten(store, list);
        // It stays refused until the list is read again.
        NothingIsWritten(store, list);

        var again = Store();
        var next = again.Load().Inventory;
        Assert.Equal("added since", next.Hosts.Single().Name);
        Assert.True(again.Save(next));
        Assert.Equal("added since", Name(Store()));
    }

    [Fact]
    public void AnOldFileThatWentAwayStopsTheUpgradeToo()
    {
        TwoOld();
        var store = Store();
        var list = store.Load().Inventory;
        File.Delete(At("hosts.json"));
        NothingIsWritten(store, list);
    }

    [Fact]
    public void AnOldFileThatCameSinceStopsTheUpgradeToo()
    {
        var store = Store();
        var list = store.Load().Inventory;
        WriteOld("hosts.json", "came since");
        NothingIsWritten(store, list);
    }

    [Theory]
    [InlineData("write hosts2.json.new")]
    [InlineData("replace hosts2.json")]
    public void AnOldFileThatChangesDuringTheFirstSaveStopsIt(string at)
    {
        TwoOld();
        var store = Store();
        var list = store.Load().Inventory;
        store.BeforeStep = step => { if (step == at) WriteOld("hosts.json", "added during"); };
        Assert.StartsWith(WrittenElsewhere, Assert.Throws<IOException>(() => store.Save(list)).Message);
        Assert.False(File.Exists(At("hosts2.json")));
        Assert.False(File.Exists(At("hosts2.mark")));
        Assert.Empty(Directory.GetFiles(_folder, "*.new"));
    }

    [Fact]
    public void AChangeOfTheOldBackupAloneStopsNoSave()
    {
        TwoOld();
        var store = Store();
        var list = store.Load().Inventory;
        WriteOld("hosts.backup.json", "other");
        Assert.True(store.Save(Renamed(list, "third")));
        Assert.Equal("third", Name(Store()));
    }

    [Fact]
    public void AfterTheUpgradeTheOldFilesStopNoSave()
    {
        TwoOld();
        var store = Store();
        var list = store.Load().Inventory;
        Assert.True(store.Save(Renamed(list, "third")));
        WriteOld("hosts.json", "old window");
        Assert.True(store.Save(Renamed(list, "fourth")));
        Assert.Equal("fourth", Name(Store()));
    }

    [Fact]
    public void WhatAnOldWindowSavesLaterIsNeverReadAndItsRemovedPasswordsAreClearedAgain()
    {
        TwoOld();
        var store = Store();
        store.Save(NoPassword(store.Load().Inventory));
        // The window of the old program that was open all along saves its list, with the password.
        WriteOld("hosts.json", "old window");
        var again = Store();
        var list = again.Load().Inventory;
        Assert.Equal("second", list.Hosts.Single().Name);
        Assert.Null(list.Accounts.Single().Secret);
        Assert.True(again.Save(list));
        Assert.DoesNotContain("AQID", Text("hosts.json"));
        Assert.Contains("old window", Text("hosts.json"));
        IsOfVersionOne("hosts.json");

        WriteOld("hosts.json", "old window");
        File.WriteAllText(At("hosts2.json"), "damaged");
        var spare = Store();
        Assert.Equal("second", Name(spare));
        Assert.True(spare.UsedBackup);
        File.Delete(At("hosts2.json"));
        File.Delete(At("hosts2.backup.json"));
        var before = Everything();
        var gone = Store();
        gone.BeforeStep = Assert.Fail;
        Assert.Throws<ListMissingException>(() => gone.Load());
        Assert.Equal(before, Everything());
        // What the message says: without the mark the old list is read again.
        File.Delete(At("hosts2.mark"));
        Assert.Equal("old window", Name(Store()));
    }

    [Fact]
    public void WithoutOnlyTheMarkNothingChangesAndTheNextSaveWritesItAgain()
    {
        TwoOld();
        var store = Store();
        store.Save(store.Load().Inventory);
        File.Delete(At("hosts2.mark"));
        var again = Store();
        var (list, trust) = again.Load();
        Assert.Equal((Trust.Intact, false), (trust, again.UsedBackup));
        Assert.True(again.Save(list));
        Assert.True(File.Exists(At("hosts2.mark")));
    }

    [Fact]
    public void AForeignMarkInAnEmptyFolderIsSaidAndCanBeRemoved()
    {
        File.WriteAllText(At("hosts2.mark"), "anything");
        Assert.Contains("hosts2.mark", Assert.Throws<ListMissingException>(() => Store().Load()).Message);
        File.Delete(At("hosts2.mark"));
        Assert.Empty(Store().Load().Inventory.Hosts);
    }

    [Fact]
    public void AnOldFileThatSomebodyChangedStaysAChangedOneAndJunkWithAPasswordGoes()
    {
        TwoOld();
        var store = Store();
        var list = store.Load().Inventory;
        store.Save(list);
        File.WriteAllText(At("hosts.json"), Text("hosts.json").Replace("192.0.2.1\"", "192.0.2.9\""));
        File.WriteAllText(At("hosts.backup.json"), "{\"secret\": \"AQID\"");
        Assert.True(store.Save(NoPassword(list)));
        Assert.StartsWith("{", Text("hosts.json"));
        Assert.DoesNotContain("AQID", Text("hosts.json"));
        Assert.False(File.Exists(At("hosts.backup.json")));
    }

    [Fact]
    public void AnOldFileThatIsHeldDoesNotStopASaveAndIsClearedLater()
    {
        TwoOld();
        var store = Store();
        var list = store.Load().Inventory;
        store.Save(list);
        using (new FileStream(At("hosts.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.False(store.Save(NoPassword(list)));
        Assert.Contains("AQID", Text("hosts.json"));
        Assert.Equal(Cleaning.Done, store.Clean(NoPassword(list)));
        Assert.DoesNotContain("AQID", Text("hosts.json"));
        IsOfVersionOne("hosts.json");
    }

    [Fact]
    public void NothingIsUpgradedWhileAnotherHasTheLock()
    {
        TwoOld();
        var store = Store();
        var list = store.Load().Inventory;
        var before = Everything();
        using (new FileStream(At("hosts.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => store.Save(list));
        Assert.Equal(before, Everything());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithoutTheKeyFileNothingIsWrittenUntilThePersonSaysSo(bool upgraded)
    {
        TwoOld();
        if (upgraded) Store().Save(Store().Load().Inventory);
        var key = Bytes("file.key");
        File.Delete(At("file.key"));
        var before = Everything();

        var store = Store();
        store.BeforeStep = Assert.Fail;
        var (list, trust) = store.Load();
        Assert.Equal(Trust.NoKey, trust);
        Assert.Null(list.Accounts.Single().Secret);
        Assert.Equal(FastRemote.Core.Store.KeyIsMissing, Assert.Throws<IOException>(() => store.Save(list)).Message);
        Assert.Equal(Cleaning.NotLooked, store.Clean(list));
        Assert.Equal(before, Everything());

        // Put back, everything is as it was.
        File.WriteAllBytes(At("file.key"), key);
        Assert.Equal([1, 2, 3], Store().Load().Inventory.Accounts.Single().Secret!);
        File.Delete(At("file.key"));

        store.BeforeStep = null;
        (list, trust) = store.Load(goOnWithoutKey: true);
        Assert.Equal(Trust.Changed, trust);
        Assert.True(list.Doubted);
        Assert.True(store.Save(list));
        Assert.True(store.Save(list with { Hosts = [] }));
        // What was there is kept as it was, and nothing writes over it.
        var kept = Directory.GetFiles(_folder, "hosts2.nokey-*").Select(f => Convert.ToBase64String(File.ReadAllBytes(f))).ToHashSet();
        Assert.All(before.Where(f => f.Key.EndsWith(".json", StringComparison.Ordinal)), f => Assert.Contains(f.Value, kept));
    }

    [Fact]
    public void GoingOnWithoutAKeyCannotReplaceAnOversizedOriginalWithAnEmptyCopy()
    {
        var store = Store();
        store.Save(Sample.Inventory());
        File.Delete(At("file.key"));
        var path = At("hosts2.backup.json");
        const int limit = 32 * 1024 * 1024;
        using (var source = File.Create(path))
        {
            source.Position = limit - 1;
            source.WriteByte(71);
            source.WriteByte(72);
        }
        var main = Bytes("hosts2.json");
        var (list, trust) = store.Load();
        Assert.Equal(Trust.NoKey, trust);
        Assert.Throws<IOException>(() => store.Load(goOnWithoutKey: true));
        Assert.Throws<IOException>(() => store.Save(list));
        Assert.Equal(Cleaning.NotLooked, store.Clean(list));
        Assert.Equal(main, Bytes("hosts2.json"));
        Assert.Equal(limit + 1, new FileInfo(path).Length);
        Assert.Empty(Directory.GetFiles(_folder, "hosts2.nokey-*-hosts2.backup.json"));

        using (var source = File.OpenWrite(path)) source.SetLength(limit);
        store.Load(goOnWithoutKey: true);
        store.Load(goOnWithoutKey: true);
        var copy = Assert.Single(Directory.GetFiles(_folder, "hosts2.nokey-*-hosts2.backup.json"));
        using var saved = File.OpenRead(copy);
        Assert.Equal(limit, saved.Length);
        saved.Position = limit - 1;
        Assert.Equal(71, saved.ReadByte());
    }

    [Fact]
    public void AnExistingOriginalIsNeverReplacedEvenWhenItsNameIsTakenDuringTheCopy()
    {
        var store = Store();
        store.Save(Sample.Inventory());
        File.Delete(At("file.key"));
        var (list, _) = store.Load();
        var main = Bytes("hosts2.json");
        string? taken = null;
        store.BeforeStep = step =>
        {
            if (taken is null && step.StartsWith("replace hosts2.nokey-", StringComparison.Ordinal))
            {
                taken = At(step["replace ".Length..]);
                File.WriteAllText(taken, "earlier");
            }
        };
        Assert.Throws<IOException>(() => store.Load(goOnWithoutKey: true));
        Assert.Throws<IOException>(() => store.Save(list));
        Assert.NotNull(taken);
        Assert.Equal("earlier", File.ReadAllText(taken));
        Assert.Empty(Directory.GetFiles(_folder, "*.new"));
        store.BeforeStep = null;
        store.Load(goOnWithoutKey: true);
        Assert.Equal("earlier", File.ReadAllText(taken));
        Assert.Contains(Directory.GetFiles(_folder, "hosts2.nokey-*"), f => File.ReadAllBytes(f).AsSpan().SequenceEqual(main));
    }

    [Fact]
    public void FailingToListOldCopiesAfterCommitLeavesTheNewListInUse()
    {
        var store = Store();
        store.Save(Sample.Inventory());
        var list = store.Load().Inventory;
        store.ListFiles = (folder, pattern) =>
            pattern == "hosts.broken-*" ? throw new UnauthorizedAccessException() : Directory.GetFiles(folder, pattern);
        Assert.False(store.Save(Renamed(list, "changed")));
        Assert.Equal("changed", Name(Store()));
        store.ListFiles = Directory.GetFiles;
        Assert.True(store.Save(Renamed(list, "again")));
        Assert.Equal("again", Name(Store()));
    }

    [Fact]
    public void ABackupThatHadToBeUsedIsSaid()
    {
        var store = Store();
        store.Save(Sample.Inventory());
        store.Save(Sample.Inventory() with { Hosts = [] });
        store.Load();
        Assert.False(store.UsedBackup);
        File.WriteAllText(At("hosts2.json"), "damaged");
        store.Load();
        Assert.True(store.UsedBackup);
        // Also with the file gone, and the next change can be saved.
        File.Delete(At("hosts2.json"));
        var list = store.Load().Inventory;
        Assert.True(store.UsedBackup);
        Assert.True(store.Save(list));
    }
}

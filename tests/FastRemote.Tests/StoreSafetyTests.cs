using System.Security.Cryptography;
using System.Text;
using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

/// <summary>That a broken, held or half written file never takes the last good list with it.</summary>
public sealed class StoreSafetyTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fastremote").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    private sealed class Protection : IProtection
    {
        public byte[] Protect(byte[] data, string purpose) => [.. SHA256.HashData(Encoding.UTF8.GetBytes(purpose)), .. data];
        public byte[] Open(byte[] secret, string purpose) =>
            secret.Length >= 32 && secret.AsSpan(0, 32).SequenceEqual(SHA256.HashData(Encoding.UTF8.GetBytes(purpose))) ? secret[32..] : throw new CryptographicException();
    }

    private Store New() => new(_folder, new Protection()) { Wait = _ => { } };
    private string At(string name) => Path.Combine(_folder, name);
    private byte[] Bytes(string name) => File.ReadAllBytes(At(name));
    private string[] Broken() => [.. Directory.GetFiles(_folder, "hosts.broken-*").Order(StringComparer.Ordinal)];

    private static Inventory List(string name, bool password = true) => new()
    {
        Accounts = password ? [new() { Id = Guid.NewGuid(), Name = "a", User = "u", Secret = [1, 2, 3] }] : [],
        Hosts = [new() { Id = Guid.NewGuid(), Name = name, Address = "192.0.2.1" }],
    };

    /// <summary>The backup holds "first" and the file holds "second".</summary>
    private void Two()
    {
        New().Save(List("first"));
        New().Save(List("second"));
    }

    private void Expect(params string[] names)
    {
        var (inventory, trust) = New().Load();
        Assert.Equal(Trust.Intact, trust);
        Assert.Contains(inventory.Hosts.Single().Name, names);
    }

    private static byte[] Damage(byte[] whole, int how) => how switch
    {
        -1 => Encoding.UTF8.GetBytes("not a list at all"),
        -2 => new byte[whole.Length],
        -3 => Encoding.UTF8.GetBytes("{\"hosts\":[null]}"),
        _ => whole[..(how >= 1000 ? whole.Length - (how - 1000) : how)],
    };

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(12)]
    [InlineData(13)]
    [InlineData(40)]
    [InlineData(77)]
    [InlineData(78)]
    [InlineData(79)]
    [InlineData(150)]
    [InlineData(1002)]
    [InlineData(1010)]
    [InlineData(-1)]
    [InlineData(-2)]
    [InlineData(-3)]
    public void ABrokenFileIsKeptAsideAndNeverGoesOverTheBackup(int how)
    {
        Two();
        var backup = Bytes("hosts.backup.json");
        var damaged = Damage(Bytes("hosts.json"), how);
        File.WriteAllBytes(At("hosts.json"), damaged);
        Expect("first");

        New().Save(List("third"));
        Assert.Equal(backup, Bytes("hosts.backup.json"));
        Expect("third");
        if (damaged.Length == 0) Assert.Empty(Broken());
        else Assert.Equal(damaged, File.ReadAllBytes(Assert.Single(Broken())));
        // From then on the backup follows as usual.
        var third = Bytes("hosts.json");
        New().Save(List("fourth"));
        Assert.Equal(third, Bytes("hosts.backup.json"));
    }

    /// <summary>Somebody else writes the file. The passwords in it stay.</summary>
    private void ChangeOutside() => File.WriteAllText(At("hosts.json"), File.ReadAllText(At("hosts.json")).Replace("192.0.2.1", "192.0.2.9"));

    private void NowhereIn(string text)
    {
        foreach (var file in Directory.GetFiles(_folder)) Assert.DoesNotContain(text, File.ReadAllText(file, Encoding.Latin1));
    }

    [Theory]
    [InlineData("whole", false)]
    [InlineData("whole", true)]
    [InlineData("broken", false)]
    [InlineData("broken", true)]
    [InlineData("changed", false)]
    [InlineData("changed", true)]
    public void WhicheverStepFailsAGoodListIsLeft(string file, bool forget)
    {
        var failed = new List<string>();
        for (var at = 0; ; at++)
        {
            foreach (var each in Directory.GetFiles(_folder)) File.Delete(each);
            Two();
            // A kept file from before, so that forgetting has something to delete.
            File.WriteAllText(At("hosts.broken-20000101-000000000-000.json"), "old");
            if (file == "broken") File.WriteAllText(At("hosts.json"), "FastRemote 1 AB");
            if (file == "changed") ChangeOutside();
            var next = New().Load().Inventory;
            next = next with { Accounts = List("x", !forget).Accounts, Hosts = [next.Hosts.Single() with { Name = "third" }] };
            var store = New();
            var steps = 0;
            var cut = false;
            store.BeforeStep = step =>
            {
                if (steps++ < at) return;
                cut = true;
                failed.Add(step);
                // As a write that the power cut in the middle would leave it.
                if (step.StartsWith("write ", StringComparison.Ordinal) || step.StartsWith("copy ", StringComparison.Ordinal)) File.WriteAllText(At(step.Split(' ')[1]), "Fast");
                throw new IOException("made to fail");
            };
            var written = true;
            bool all = false;
            try { all = store.Save(next); }
            catch (IOException) { written = false; }
            Assert.Equal(!cut, written && all);

            // One whole list is there, and it is the new one whenever Save said so.
            var (now, _) = New().Load();
            Assert.Contains(now.Hosts.Single().Name, written ? ["third"] : new[] { "first", "second", "third" });
            // Whoever saves what is there now leaves no forgotten password behind, wherever the cut was.
            Assert.True(New().Save(now with { Accounts = [] }));
            NowhereIn("AQID");
            if (!cut) break;
        }
        Assert.True(failed.Count >= 2, string.Join(", ", failed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AfterAChangedFileTheOldPasswordStaysNowhereAndTheGoodBackupIsNotLost(bool newPassword)
    {
        Two();
        ChangeOutside();
        var (inventory, trust) = New().Load();
        Assert.Equal(Trust.Changed, trust);
        if (newPassword) inventory = inventory with { Accounts = [inventory.Accounts.Single() with { Secret = [7, 7, 7] }] };

        Assert.True(New().Save(inventory));
        NowhereIn("AQID");
        // The backup is still the list from before the change, signed, with the address the person had.
        File.WriteAllText(At("hosts.json"), "FastRemote 1 AB");
        var (backup, again) = New().Load();
        Assert.Equal((Trust.Intact, "first", "192.0.2.1"), (again, backup.Hosts.Single().Name, backup.Hosts.Single().Address));
    }

    [Theory]
    [InlineData("hosts.backup.json")]
    [InlineData("hosts.broken-20000101-000000000-000.json")]
    public void APasswordThatOnlyAnOldFileHasIsForgottenToo(string name)
    {
        Two();
        File.Copy(At("hosts.json"), At(name), true);
        // The file itself has no password any more, as after a cut.
        New().Save(List("third", password: false));
        File.Copy(At("hosts.json"), At("hosts.backup.json"), true);
        File.WriteAllBytes(At(name), WithPassword());

        Assert.True(New().Save(List("fourth", password: false)));
        NowhereIn("AQID");
        Expect("fourth");
    }

    private byte[] WithPassword()
    {
        var other = Directory.CreateTempSubdirectory("fastremote").FullName;
        try
        {
            new Store(other, new Protection()).Save(List("old"));
            return File.ReadAllBytes(Path.Combine(other, "hosts.json"));
        }
        finally { Directory.Delete(other, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ABrokenFileThatCannotBeReadStaysUnlessSomethingWasForgotten(bool forget)
    {
        Two();
        File.WriteAllText(At("hosts.broken-20000101-000000000-000.json"), "old");
        New().Save(List("third", password: !forget));
        Assert.Equal(forget ? 0 : 1, Broken().Length);
    }

    [Fact]
    public void WhenTheBackupCannotBeWrittenTheCallerIsToldAndTheNextSaveDoesIt()
    {
        Two();
        var next = List("third", password: false);
        var refused = New();
        refused.BeforeStep = step => { if (step == "write hosts.backup.json.new") throw new UnauthorizedAccessException(); };
        Assert.False(refused.Save(next));
        Expect("third");
        Assert.Contains("AQID", File.ReadAllText(At("hosts.backup.json")));

        Assert.True(New().Save(next));
        NowhereIn("AQID");
    }

    /// <summary>A kept file that is no list, cut after the password, made by the store itself.</summary>
    private void KeptWithPassword()
    {
        Two();
        var text = File.ReadAllText(At("hosts.json"));
        File.WriteAllText(At("hosts.json"), text[..(text.IndexOf("AQID", StringComparison.Ordinal) + 6)]);
        Assert.True(New().Save(List("third")));
        Assert.Single(Broken());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AKeptFileWhoseDeleteFailedOrWasCutIsTriedUntilItIsGone(bool cut)
    {
        KeptWithPassword();
        var store = New();
        store.BeforeStep = step =>
        {
            if (step.StartsWith("delete ", StringComparison.Ordinal)) throw cut ? new InvalidOperationException("power cut") : new IOException("held");
        };
        var gone = List("fourth", password: false);
        if (cut) Assert.Throws<InvalidOperationException>(() => store.Save(gone));
        else Assert.False(store.Save(gone));
        Assert.Single(Broken());
        // Said again as long as it is there.
        var again = New();
        again.BeforeStep = step =>
        {
            if (step.StartsWith("delete ", StringComparison.Ordinal)) throw new IOException("held");
        };
        Assert.False(again.Save(gone));

        Assert.True(New().Save(gone));
        Assert.Empty(Broken());
        NowhereIn("AQID");
    }

    [Theory]
    [InlineData("\"AQID\"", false, false)]
    [InlineData("\"AQ", false, false)]
    [InlineData("\"AQ\\u00", false, false)]
    [InlineData("\"AQ\"", false, true)]
    [InlineData("\"Zm9v", false, true)]
    [InlineData("\"AQID\"", true, true)]
    public void TheTextOfAKeptFileSaysWhetherItHasAForgottenPassword(string value, bool removed, bool goes)
    {
        Two();
        File.WriteAllText(At("hosts.broken-20000101-000000000-000.json"), "{ broken \"secret\": " + value);
        Assert.True(New().Save(List("third", password: !removed)));
        Assert.Equal(goes ? 0 : 1, Broken().Length);
    }

    [Fact]
    public void ADeleteIsTriedAgainAndAReadOnlyMarkIsTakenOff()
    {
        KeptWithPassword();
        var kept = Broken().Single();
        File.SetAttributes(kept, FileAttributes.ReadOnly);
        var (tries, marked) = (0, true);
        var store = New();
        store.BeforeStep = step =>
        {
            if (!step.StartsWith("delete ", StringComparison.Ordinal)) return;
            marked = (File.GetAttributes(kept) & FileAttributes.ReadOnly) != 0;
            if (++tries <= 2) throw new IOException("held");
        };
        Assert.True(store.Save(List("fourth", password: false)));
        Assert.Equal((3, false), (tries, marked));
        Assert.Empty(Broken());
    }

    [Theory]
    [InlineData("hosts.broken-mine.json")]
    [InlineData("hosts.broken-20000101-000000000-000.json.bak")]
    public void AFileThatTheStoreDidNotNameIsLeftAlone(string name)
    {
        KeptWithPassword();
        File.Copy(Broken().Single(), At(name));
        Assert.True(New().Save(List("fourth", password: false)));
        Assert.True(File.Exists(At(name)));
        Assert.Single(Broken());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOlderListIsNotWrittenOverOneFromAnotherWindow(bool startedEmpty)
    {
        if (!startedEmpty) New().Save(List("old"));
        var mine = New();
        var (inventory, _) = mine.Load();
        var other = New();
        other.Load();
        other.Save(List("theirs"));
        var before = Everything();
        mine.BeforeStep = step => Assert.Fail(step);

        var problem = Assert.Throws<IOException>(() => mine.Save(inventory));
        Assert.Contains("另一個 FastRemote 視窗", problem.Message);
        Assert.Equal(before, Everything());
        // The window that wrote it goes on.
        Assert.True(other.Save(List("theirs again")));
    }

    [Theory]
    [InlineData("broken")]
    [InlineData("changed")]
    [InlineData("gone")]
    public void AFileThatIsBrokenChangedOrGoneDoesNotStopTheSave(string how)
    {
        Two();
        var store = New();
        store.Load();
        if (how == "broken") File.WriteAllText(At("hosts.json"), "FastRemote 1 AB");
        if (how == "changed") ChangeOutside();
        if (how == "gone") File.Delete(At("hosts.json"));
        store.Save(List("third"));
        Expect("third");
        store.Save(List("fourth"));
        Expect("fourth");
    }

    [Fact]
    public void AStartFromTheBackupGoesOn()
    {
        Two();
        File.WriteAllText(At("hosts.json"), "FastRemote 1 AB");
        var store = New();
        var (inventory, _) = store.Load();
        Assert.Equal("first", inventory.Hosts.Single().Name);
        store.Save(inventory);
        store.Save(List("third"));
        Expect("third");
    }

    private sealed class Shutting : IProtection
    {
        private readonly Protection _inner = new();
        public Exception? Shut { get; set; }
        public byte[] Protect(byte[] data, string purpose) => _inner.Protect(data, purpose);
        public byte[] Open(byte[] secret, string purpose) => Shut is { } no ? throw no : _inner.Open(secret, purpose);
    }

    [Theory]
    [InlineData("refused")]
    [InlineData("win32")]
    [InlineData("empty")]
    [InlineData("cut")]
    public void AKeyThatCannotBeOpenedNowLosesNoPassword(string how)
    {
        Two();
        var key = Bytes("file.key");
        var protection = new Shutting();
        if (how == "refused") protection.Shut = new CryptographicException();
        if (how == "win32") protection.Shut = new System.ComponentModel.Win32Exception(5);
        if (how == "empty") File.WriteAllBytes(At("file.key"), []);
        if (how == "cut") File.WriteAllBytes(At("file.key"), key[..40]);
        var before = Everything();

        var store = new Store(_folder, protection) { BeforeStep = step => Assert.Fail(step) };
        var (inventory, trust) = store.Load();
        Assert.Equal(Trust.Locked, trust);
        Assert.Equal("second", inventory.Hosts.Single().Name);
        Assert.Null(inventory.Accounts.Single().Secret);
        Assert.Equal(Store.KeyCannotBeOpened, Assert.Throws<IOException>(() => store.Save(inventory)).Message);
        Assert.Equal(before, Everything());

        File.WriteAllBytes(At("file.key"), key);
        var (back, again) = New().Load();
        Assert.Equal(Trust.Intact, again);
        Assert.Equal([1, 2, 3], back.Accounts.Single().Secret!);
    }

    [Fact]
    public void AListThatIsTooLargeToReadBackIsNotWritten()
    {
        var huge = List("huge") with { Hosts = [new() { Id = Guid.NewGuid(), Name = "huge", Address = "192.0.2.1", Note = new string('n', 33 * 1024 * 1024) }] };
        var store = New();
        store.BeforeStep = step => Assert.Fail(step);
        Assert.Throws<IOException>(() => store.Save(huge));
        Assert.Empty(Directory.GetFiles(_folder));

        Two();
        var before = Everything();
        Assert.Throws<IOException>(() => store.Save(huge));
        Assert.Equal(before, Everything());
    }

    [Theory]
    [InlineData(false, "hosts.json.new")]
    [InlineData(true, "hosts.json.new")]
    [InlineData(false, "hosts.backup.json.new")]
    public void AWriteThatTheSystemRefusesLeavesAGoodList(bool broken, string inTheWay)
    {
        Two();
        if (broken) File.WriteAllText(At("hosts.json"), "FastRemote 1 AB");
        var store = New();
        store.BeforeStep = step => { if (step == $"write {inTheWay}") throw new UnauthorizedAccessException(); };
        Assert.ThrowsAny<Exception>(() => store.Save(List("third")));
        Expect(broken ? "first" : "second");
    }

    [Theory]
    [InlineData("hosts.json")]
    [InlineData("file.key")]
    public void AHeldFileIsAnErrorAndNothingChanges(string name)
    {
        Two();
        var before = Directory.GetFiles(_folder).Order().Select(f => (f, Convert.ToBase64String(File.ReadAllBytes(f)))).ToArray();
        using (Hold(name))
        {
            // Not the older backup, and not a list that counts as changed and loses its passwords.
            Assert.Throws<IOException>(() => New().Load());
            Assert.Throws<IOException>(() => New().Save(List("third")));
            Assert.Throws<IOException>(() => New().Save(List("third", password: false)));
        }
        Assert.Equal(before, Directory.GetFiles(_folder).Order().Select(f => (f, Convert.ToBase64String(File.ReadAllBytes(f)))).ToArray());
        Expect("second");
    }

    [Fact]
    public void AChangedFileIsKeptAsideAndTheGoodBackupStays()
    {
        New().Save(List("first", password: false));
        New().Save(List("second", password: false));
        var backup = Bytes("hosts.backup.json");
        File.WriteAllText(At("hosts.json"), File.ReadAllText(At("hosts.json")).Replace("192.0.2.1", "192.0.2.9"));
        var changed = Bytes("hosts.json");
        var (inventory, trust) = New().Load();
        Assert.Equal(Trust.Changed, trust);
        New().Save(inventory);
        Assert.Equal(backup, Bytes("hosts.backup.json"));
        Assert.Equal(changed, File.ReadAllBytes(Assert.Single(Broken())));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AForgottenPasswordStaysInNoKeptFile(bool brokenNow)
    {
        Two();
        // Cut after the password, which can still be read.
        var cut = Encoding.UTF8.GetString(Bytes("hosts.json"));
        Assert.Contains("AQID", cut);
        cut = cut[..(cut.IndexOf("AQID", StringComparison.Ordinal) + 6)];
        File.WriteAllText(At("hosts.json"), cut);
        New().Save(List("third"));
        Assert.Single(Broken());
        New().Save(List("fourth"));
        Assert.Single(Broken());
        if (brokenNow) File.WriteAllText(At("hosts.json"), cut);
        File.WriteAllText(At("hosts.broken-20000101-000000000-000.json.new"), cut);

        New().Save(List("fifth", password: false));
        Assert.Empty(Broken());
        foreach (var file in Directory.GetFiles(_folder)) Assert.DoesNotContain("AQID", File.ReadAllText(file, Encoding.Latin1));
        Assert.Equal(Bytes("hosts.json"), Bytes("hosts.backup.json"));
        Expect("fifth");
    }

    // How the encrypted password of the made-up lists reads in a file.
    private const string Removed = "AQID";

    /// <summary>A save that removes the password and is stopped before it gets to the backup.</summary>
    private Store StoppedBeforeTheBackup()
    {
        New().Save(List("first"));
        var store = New();
        store.BeforeStep = step => { if (step == "write hosts.backup.json.new") throw new IOException("made to fail"); };
        Assert.False(store.Save(List("second", password: false)));
        store.BeforeStep = null;
        return store;
    }

    [Fact]
    public void AHeldBackupIsCleanedWhenItIsFree()
    {
        var store = StoppedBeforeTheBackup();
        var list = New().Load().Inventory;
        using (Hold("hosts.backup.json")) Assert.Equal(Cleaning.Left, store.Clean(list));
        Assert.Equal(Cleaning.Done, store.Clean(list));
        NowhereIn(Removed);
    }

    [Fact]
    public void AStopBetweenTheFileAndTheBackupIsCleanedAfterTheNextStart()
    {
        StoppedBeforeTheBackup();
        var main = Bytes("hosts.json");
        var store = New();
        var (list, trust) = store.Load();
        Assert.Equal(Trust.Intact, trust);
        Assert.Equal(Cleaning.Done, store.Clean(list));
        NowhereIn(Removed);
        Assert.Equal(main, Bytes("hosts.json"));
        // The backup is still a list of this program, the one from before without the password.
        File.Delete(At("hosts.json"));
        Expect("first");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NothingIsCleanedAfterSomebodyElseWroteTheFile(bool loadedBefore)
    {
        StoppedBeforeTheBackup();
        var store = New();
        var list = store.Load().Inventory;
        if (!loadedBefore) store = New();
        ChangeOutside();
        var backup = Bytes("hosts.backup.json");
        store.BeforeStep = step => Assert.Fail(step);
        Assert.Equal(Cleaning.NotLooked, store.Clean(list));
        Assert.Equal(backup, Bytes("hosts.backup.json"));
    }

    [Fact]
    public void NothingIsCleanedAfterAnotherWindowWroteTheFile()
    {
        var store = StoppedBeforeTheBackup();
        var list = New().Load().Inventory;
        var other = New();
        other.Load();
        other.BeforeStep = step => { if (step == "write hosts.backup.json.new") throw new IOException("made to fail"); };
        Assert.False(other.Save(List("third", password: false)));
        store.BeforeStep = step => Assert.Fail(step);
        Assert.Equal(Cleaning.NotLooked, store.Clean(list));
    }

    [Fact]
    public void AnOrdinaryListIsNotWrittenAtAll()
    {
        Two();
        var store = New();
        var list = store.Load().Inventory;
        store.BeforeStep = step => Assert.Fail(step);
        Assert.Equal(Cleaning.Done, store.Clean(list));
    }

    [Fact]
    public void AKeptFileWithARemovedPasswordIsTriedAgain()
    {
        Two();
        File.WriteAllText(At("hosts.broken-20000101-000000000-000.json"), $"{{\"secret\": \"{Removed}\"");
        var store = New();
        store.BeforeStep = step => { if (step.StartsWith("delete hosts.broken", StringComparison.Ordinal)) throw new UnauthorizedAccessException(); };
        var list = List("third", password: false);
        Assert.False(store.Save(list));
        Assert.Equal(Cleaning.Left, store.Clean(list));
        using (Hold("hosts.broken-20000101-000000000-000.json")) Assert.Equal(Cleaning.Left, store.Clean(list));
        store.BeforeStep = null;
        Assert.Equal(Cleaning.Done, store.Clean(list));
        Assert.Empty(Broken());
    }

    [Fact]
    public void AFileThatWasBeingWrittenGoesWithTheCleaning()
    {
        Two();
        File.WriteAllText(At($"hosts.json.{Guid.NewGuid():N}.new"), Removed);
        var store = New();
        Assert.Equal(Cleaning.Done, store.Clean(store.Load().Inventory));
        Assert.Empty(Directory.GetFiles(_folder, "*.new"));
    }

    [Fact]
    public void TriesByItselfStopAfterAWhileAndASaveStartsThemAgain()
    {
        var left = new Leftover();
        Assert.False(left.MayRetry);
        left.Saved(isClean: false);
        left.Tried(Cleaning.NotLooked);
        Assert.True(left is { IsLeft: true, MayRetry: true });
        for (var i = 1; i < Leftover.Tries; i++) left.Tried(Cleaning.Left);
        Assert.True(left is { IsLeft: true, MayRetry: false });
        left.Saved(isClean: false);
        Assert.True(left.MayRetry);
        left.Tried(Cleaning.Done);
        Assert.True(left is { IsLeft: false, MayRetry: false });
    }

    [Fact]
    public void WithoutTheFileAndItsBackupNoKeptFileIsDeleted()
    {
        Two();
        var kept = At("hosts.broken-20000101-000000000-000.json");
        File.WriteAllText(kept, $"{{\"secret\": \"{Removed}\"");
        File.Delete(At("hosts.json"));
        File.Delete(At("hosts.backup.json"));
        var store = New();
        store.BeforeStep = step => Assert.Fail(step);
        Assert.Equal(Cleaning.NotLooked, store.Clean(store.Load().Inventory));
        Assert.True(File.Exists(kept));
    }

    [Fact]
    public void AKeptFileThatCannotBeReadKeepsASaveFromBeingClean()
    {
        Two();
        const string name = "hosts.broken-20000101-000000000-000.json";
        File.WriteAllText(At(name), $"{{\"secret\": \"{Removed}\"");
        var store = New();
        store.Load();
        var list = List("third", password: false);
        var left = new Leftover();
        store.BeforeStep = step => { if (step.StartsWith("delete hosts.broken", StringComparison.Ordinal)) throw new UnauthorizedAccessException(); };
        using (Hold(name))
        {
            left.Saved(store.Save(list));
            // Nothing is forgotten by this one, and it cannot tell what the held file has.
            left.Saved(store.Save(list));
            Assert.True(left is { IsLeft: true, MayRetry: true });
            Assert.Equal(Cleaning.Left, store.Clean(list));
        }
        store.BeforeStep = null;
        Assert.Equal(Cleaning.Done, store.Clean(list));
        Assert.Empty(Broken());
    }

    [Fact]
    public void ATryAtTheStartThatDidNotLookIsMadeAgainWithoutANotice()
    {
        var left = new Leftover();
        left.Tried(Cleaning.NotLooked);
        Assert.True(left is { IsLeft: false, MayRetry: true });
        left.Tried(Cleaning.Done);
        Assert.True(left is { IsLeft: false, MayRetry: false });
        left = new Leftover();
        for (var i = 0; i < Leftover.Tries; i++) left.Tried(Cleaning.NotLooked);
        Assert.True(left is { IsLeft: false, MayRetry: false });
    }

    private FileStream Hold(string name) => new(At(name), FileMode.Open, FileAccess.Read, FileShare.None);

    private (string, string)[] Everything() => [.. Directory.GetFiles(_folder).Order().Select(f => (f, Convert.ToBase64String(File.ReadAllBytes(f))))];

    [Theory]
    [InlineData("hosts.json")]
    [InlineData("file.key")]
    [InlineData("hosts.backup.json")]
    public void AFileThatIsHeldForAMomentIsReadAfterAll(string name)
    {
        Two();
        // A load only reads the backup when the file is broken.
        if (name == "hosts.backup.json") File.WriteAllText(At("hosts.json"), "FastRemote 1 AB");
        var holder = Hold(name);
        var waits = new List<int>();
        var store = New();
        store.Wait = time =>
        {
            waits.Add(time);
            if (waits.Count == 2) holder.Dispose();
        };
        var (inventory, trust) = store.Load();
        Assert.Equal((Trust.Intact, 2), (trust, waits.Count));
        Assert.Equal(name == "hosts.backup.json" ? "first" : "second", inventory.Hosts.Single().Name);

        holder = Hold(name);
        waits.Clear();
        store.Save(List("third"));
        Assert.Equal(2, waits.Count);
        holder.Dispose();
        Expect("third");
    }

    [Theory]
    [InlineData("hosts.json")]
    [InlineData("file.key")]
    public void AFileThatStaysHeldIsGivenUpAfterHalfASecond(string name)
    {
        Two();
        var before = Everything();
        using (Hold(name))
        {
            var waited = 0;
            var store = New();
            store.Wait = time => waited += time;
            Assert.Throws<IOException>(() => store.Load());
            Assert.Equal(500, waited);
            waited = 0;
            Assert.Throws<IOException>(() => store.Save(List("third")));
            Assert.Equal(500, waited);
        }
        Assert.Equal(before, Everything());
    }

    [Theory]
    [InlineData("hosts.json", false)]
    [InlineData("hosts.json", true)]
    [InlineData("hosts.backup.json", false)]
    [InlineData("hosts.backup.json", true)]
    public void ARenameOntoAHeldFileIsTriedAgain(string name, bool denied)
    {
        Two();
        var (tries, waits) = (0, 0);
        var store = New();
        store.Wait = _ => waits++;
        store.BeforeStep = step =>
        {
            if (step == $"replace {name}" && ++tries <= 2) throw denied ? new UnauthorizedAccessException() : new IOException("held");
        };
        store.Save(List("third"));
        Assert.Equal((3, 2), (tries, waits));
        Expect("third");
    }

    [Theory]
    [InlineData("hosts.json")]
    [InlineData("hosts.backup.json")]
    public void ARenameThatStaysRefusedLeavesTheList(string name)
    {
        Two();
        var main = Bytes("hosts.json");
        var backup = Bytes("hosts.backup.json");
        var waited = 0;
        var store = New();
        store.Wait = time => waited += time;
        store.BeforeStep = step =>
        {
            if (step == $"replace {name}") throw new UnauthorizedAccessException();
        };
        Assert.Throws<UnauthorizedAccessException>(() => store.Save(List("third")));
        Assert.Equal(500, waited);
        Assert.Equal(main, Bytes("hosts.json"));
        // With the file itself held, the backup already has what the file has.
        Assert.Equal(name == "hosts.json" ? main : backup, Bytes("hosts.backup.json"));
        Expect("second");
    }

    [Fact]
    public void DoesNotWaitForWhatWillNotPass()
    {
        var store = New();
        store.Wait = _ => Assert.Fail("waited");
        // Nothing there yet.
        Assert.Empty(store.Load().Inventory.Hosts);
        store.Save(List("first"));
        if (OperatingSystem.IsWindows()) return;
        // Not allowed to read.
        File.SetUnixFileMode(At("hosts.json"), UnixFileMode.None);
        Assert.Throws<UnauthorizedAccessException>(() => store.Load());
        Assert.Throws<UnauthorizedAccessException>(() => store.Save(List("third")));
        File.SetUnixFileMode(At("hosts.json"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    [Fact]
    public void KeepsTheLastFewBrokenFiles()
    {
        Two();
        for (var i = 1; i <= 8; i++)
        {
            File.WriteAllText(At("hosts.json"), $"broken {i}");
            New().Save(List($"list {i}"));
            // The newest is always among them.
            Assert.Contains(Broken(), f => File.ReadAllText(f) == $"broken {i}");
        }
        Assert.Equal(["broken 6", "broken 7", "broken 8"], Broken().Select(File.ReadAllText));
        Expect("list 8");
    }

    /// <summary>Puts a list in a file as version 1 wrote it, signed with the key of the folder.</summary>
    private void WriteOld(string name, string host, bool password = true)
    {
        if (!File.Exists(At("file.key"))) New().Save(List("key"));
        var key = new FakeProtection().Open(Bytes("file.key"), "FastRemote file key");
        var secret = password ? ",\"secret\":\"AQID\"" : "";
        var body = Encoding.UTF8.GetBytes($$"""{"hosts":[{"id":"00000000-0000-0000-0000-000000000001","name":"{{host}}","address":"192.0.2.1","note":""}],"groups":[],"accounts":[{"id":"00000000-0000-0000-0000-000000000002","name":"a","user":"u","domain":""{{secret}}}],"servers":[]}""");
        File.WriteAllBytes(At(name), [.. "FastRemote 1 "u8, .. Encoding.ASCII.GetBytes(Convert.ToHexString(HMACSHA256.HashData(key, body))), (byte)'\n', .. body]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void WhicheverStepOfTheUpgradeFailsAGoodListIsLeft(bool broken, bool forget)
    {
        var failed = new List<string>();
        for (var at = 0; ; at++)
        {
            foreach (var file in Directory.GetFiles(_folder)) File.Delete(file);
            WriteOld("hosts.backup.json", "first");
            WriteOld("hosts.json", "second");
            if (broken) File.WriteAllText(At("hosts.json"), "FastRemote 1 AB");
            var store = New();
            var steps = 0;
            store.BeforeStep = step =>
            {
                if (steps++ < at) return;
                failed.Add(step);
                if (step.StartsWith("write ", StringComparison.Ordinal) || step.StartsWith("copy ", StringComparison.Ordinal)) File.WriteAllText(At(step.Split(' ')[1]), "Fast");
                throw new IOException("made to fail");
            };
            var next = List("third", password: false);
            try { store.Save(next with { Accounts = forget ? [] : New().Load().Inventory.Accounts }); }
            catch (IOException)
            {
                Expect(broken ? "first" : "second", "third");
                // Never a new file beside a backup from version 1: the older program would take that one and write over the file.
                var main = File.ReadAllText(At("hosts.json"));
                if (main.Contains("\nFastRemote 2\n", StringComparison.Ordinal) && main.Length > 100) Assert.Contains("\nFastRemote 2\n", File.ReadAllText(At("hosts.backup.json")));
                continue;
            }
            Expect("third");
            Assert.Contains("\nFastRemote 2\n", File.ReadAllText(At("hosts.backup.json")));
            break;
        }
        Assert.True(failed.Count >= 4, string.Join(", ", failed));
    }
}

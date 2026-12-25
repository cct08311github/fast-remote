using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class UpgradeTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fastremote").FullName;
    public void Dispose() => Directory.Delete(_folder, true);
    private Store Store() => new(_folder, new FakeProtection());
    private string At(string name) => Path.Combine(_folder, name);
    private string Head(string name) => Encoding.ASCII.GetString(File.ReadAllBytes(At(name)).AsSpan(0, 13));
    /// <summary>The second line of a signed file, where the format is said.</summary>
    private string SecondLine(string name) => File.ReadAllText(At(name)).Split('\n')[1];

    private const string Old = """
        {"hosts":[{"id":"00000000-0000-0000-0000-000000000001","name":"a","address":"192.0.2.1","note":"","allowed":"Rdp 9:192.0.2.1 3389 1:u 0: 00000000-0000-0000-0000-000000000002","account":"00000000-0000-0000-0000-000000000002"}],
         "groups":[],"accounts":[{"id":"00000000-0000-0000-0000-000000000002","name":"n","user":"u","domain":"","secret":"AQID"}],"servers":[]}
        """;

    /// <summary>A file as version 1 wrote it, signed with a key that this folder has.</summary>
    private byte[] WriteOld(string name = "hosts.json", string json = Old)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        File.WriteAllBytes(At("file.key"), new FakeProtection().Protect(key, "FastRemote file key"));
        var body = Encoding.UTF8.GetBytes(json);
        byte[] bytes = [.. "FastRemote 1 "u8, .. Encoding.ASCII.GetBytes(Convert.ToHexString(HMACSHA256.HashData(key, body))), (byte)'\n', .. body];
        File.WriteAllBytes(At(name), bytes);
        return bytes;
    }

    /// <summary>Signed as version 1 signs, with the passwords and without the approvals.</summary>
    private void TheCopyIsAListOfVersionOne(string name)
    {
        Assert.Equal("FastRemote 1 ", Head("hosts.v1.json"));
        Assert.DoesNotContain("allowed", File.ReadAllText(At("hosts.v1.json")));
        var other = Directory.CreateTempSubdirectory("fastremote").FullName;
        try
        {
            File.Copy(At("file.key"), Path.Combine(other, "file.key"));
            File.Copy(At("hosts.v1.json"), Path.Combine(other, "hosts.json"));
            var (copy, trust) = new Store(other, new FakeProtection()).Load();
            Assert.Equal((Trust.Intact, name), (trust, copy.Hosts.Single().Name));
            Assert.Equal([1, 2, 3], copy.Accounts.Single().Secret!);
            Assert.False(copy.MaySendPassword(copy.Hosts[0]));
        }
        finally { Directory.Delete(other, true); }
    }

    /// <summary>The copy is still a list for version 1, and the removed password is not in it.</summary>
    private void TheCopyHasNoPassword()
    {
        Assert.Equal("FastRemote 1 ", Head("hosts.v1.json"));
        Assert.DoesNotContain("AQID", File.ReadAllText(At("hosts.v1.json")));
    }

    [Fact]
    public void ASaveThatForgetsSomethingKeepsTheCopyWithoutIt()
    {
        // The file has no password, the backup has one: it was removed, so the old list is kept without it.
        WriteOld("hosts.backup.json");
        var key = new FakeProtection().Open(File.ReadAllBytes(At("file.key")), "FastRemote file key");
        var body = Encoding.UTF8.GetBytes(Old.Replace(",\"secret\":\"AQID\"", ""));
        File.WriteAllBytes(At("hosts.json"), [.. "FastRemote 1 "u8, .. Encoding.ASCII.GetBytes(Convert.ToHexString(HMACSHA256.HashData(key, body))), (byte)'\n', .. body]);
        var (inventory, trust) = Store().Load();
        Assert.Equal(Trust.Intact, trust);
        Assert.True(Store().Save(inventory));
        TheCopyHasNoPassword();
    }

    [Fact]
    public void ASaveThatForgetsAPasswordAndFailsLeftNoCopyWithIt()
    {
        WriteOld();
        var store = Store();
        var inventory = store.Load().Inventory;
        store.Wait = _ => { };
        store.BeforeStep = step => { if (step == "replace hosts.backup.json") throw new IOException("made to fail"); };
        Assert.Throws<IOException>(() => store.Save(inventory with { Accounts = [] }));
        TheCopyHasNoPassword();
    }

    [Theory]
    [InlineData("not a list")]
    [InlineData("FastRemote 1 AB")]
    [InlineData("{\"hosts\":[null]}")]
    public void ACopyThatCannotBeReadAsAListDoesNotStay(string what)
    {
        Store().Save(Sample.Inventory());
        File.WriteAllText(At("hosts.v1.json"), what);
        Assert.True(Store().Save(Sample.Inventory()));
        Assert.False(File.Exists(At("hosts.v1.json")));
    }

    [Fact]
    public void ACopyThatIsHeldDoesNotStopASave()
    {
        WriteOld();
        var inventory = Store().Load().Inventory;
        Store().Save(inventory);
        using (new FileStream(At("hosts.v1.json"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var store = Store();
            store.Wait = _ => { };
            // Saved, and said that an old file could not be looked at.
            Assert.False(store.Save(inventory with { Hosts = [] }));
        }
        Assert.True(File.Exists(At("hosts.v1.json")));
    }

    // The copy from version 1 and the upgrade come under the lock and the rules for left-over files.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFreshCopyOfVersionOneThatACrashLeftIsRemoved(bool bySaving)
    {
        Store().Save(Sample.Inventory());
        string[] left = ["hosts.v1.json.new", "hosts.v1.json.0123456789abcdef0123456789abcdef.new"];
        var store = Store();
        var list = bySaving ? store.Load().Inventory : null;
        foreach (var name in left) File.WriteAllText(At(name), "{\"secret\":\"AQID\"}");
        if (bySaving) store.Save(list!);
        else store.Load();
        Assert.All(left, name => Assert.False(File.Exists(At(name)), name));
    }

    [Fact]
    public void AFreshCopyThatCannotBeRemovedIsNotCalledDone()
    {
        Store().Save(Sample.Inventory());
        File.WriteAllText(At("hosts.v1.json.new"), "{\"secret\":\"AQID\"}");
        var store = Store();
        store.BeforeStep = step => { if (step == "delete hosts.v1.json.new") throw new UnauthorizedAccessException(); };
        Assert.False(store.Save(Sample.Inventory()));
    }

    [Fact]
    public void NothingIsUpgradedWhileAnotherHasTheLock()
    {
        var old = WriteOld();
        var store = Store();
        var list = store.Load().Inventory;
        store.Wait = _ => { };
        using (new FileStream(At("hosts.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(() => store.Save(list));
        Assert.Equal(old, File.ReadAllBytes(At("hosts.json")));
        Assert.False(File.Exists(At("hosts.v1.json")));
    }

    [Theory]
    [InlineData("write hosts.v1.json.new")]
    [InlineData("write hosts.backup.json.new")]
    [InlineData("replace hosts.json")]
    public void ASaveInTheMiddleOfAnUpgradeIsRefused(string at)
    {
        WriteOld();
        var one = Store();
        var two = Store();
        two.Wait = _ => { };
        var (mine, theirs) = (one.Load().Inventory, two.Load().Inventory);
        Exception? refused = null;
        one.BeforeStep = step => { if (step == at) refused ??= Record.Exception(() => two.Save(theirs)); };
        one.Save(mine);
        Assert.IsType<IOException>(refused);
    }

    [Fact]
    public void AnUpgradeDoesNotWriteOverAChangeThatCameMeanwhile()
    {
        var old = WriteOld();
        File.WriteAllBytes(At("hosts.backup.json"), old);
        var store = Store();
        var list = store.Load().Inventory;
        store.BeforeStep = step => { if (step == "replace hosts.v1.json") File.WriteAllText(At("hosts.json"), "written by another"); };
        Assert.Throws<IOException>(() => store.Save(list));
        Assert.Equal("written by another", File.ReadAllText(At("hosts.json")));
        Assert.Equal(old, File.ReadAllBytes(At("hosts.backup.json")));
    }

    [Fact]
    public void ReadsVersionOneAndKeepsItOnce()
    {
        var old = WriteOld();
        var (inventory, trust) = Store().Load();
        Assert.Equal(Trust.Intact, trust);
        Assert.True(inventory.MaySendPassword(inventory.Hosts[0]));
        Assert.Null(inventory.Defaults);
        Assert.Empty(inventory.Hosts[0].Tags);
        Assert.Equal(old, File.ReadAllBytes(At("hosts.json")));

        Store().Save(inventory with { Hosts = [inventory.Hosts[0] with { Note = "new" }] });
        var copy = File.ReadAllBytes(At("hosts.v1.json"));
        TheCopyIsAListOfVersionOne("a");
        Assert.Equal(("FastRemote 2", "FastRemote 2"), (SecondLine("hosts.json"), SecondLine("hosts.backup.json")));
        Assert.Equal(File.ReadAllBytes(At("hosts.json")), File.ReadAllBytes(At("hosts.backup.json")));

        Store().Save(inventory with { Hosts = [] });
        Assert.Equal(copy, File.ReadAllBytes(At("hosts.v1.json")));
        Assert.Equal(Trust.Intact, Store().Load().Trust);
    }

    [Fact]
    public void AnOldProgramFindsNothingItCouldWriteOver()
    {
        WriteOld();
        WriteOld("hosts.backup.json");
        Store().Save(Store().Load().Inventory);
        foreach (var name in new[] { "hosts.json", "hosts.backup.json" })
        {
            // The rules of version 1 (Store.cs of a1a199c). It calls a file its own when the first line is "FastRemote 1 " and
            // a signature over all that follows, and a window that has not read that file then refuses to write over it.
            var bytes = File.ReadAllBytes(At(name));
            var key = new FakeProtection().Open(File.ReadAllBytes(At("file.key")), "FastRemote file key");
            Assert.Equal("FastRemote 1 " + Convert.ToHexString(HMACSHA256.HashData(key, bytes.AsSpan(78))) + "\n", Encoding.ASCII.GetString(bytes, 0, 78));
            // It reads the list from there as JSON, which fails; with that for both files it says "cannot be read" and
            // writes nothing.
            Assert.ThrowsAny<JsonException>(() => JsonDocument.Parse(bytes.AsMemory(78)));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARemovedOrChangedPasswordStaysNowhere(bool onFirstSave)
    {
        WriteOld();
        var inventory = Store().Load().Inventory;
        if (!onFirstSave) Store().Save(inventory);
        File.WriteAllText(At("hosts.v1.json.new"), Old);
        Store().Save(inventory with { Accounts = [inventory.Accounts[0] with { Secret = [9] }] });
        TheCopyHasNoPassword();
        Assert.False(File.Exists(At("hosts.v1.json.new")));
        foreach (var file in Directory.GetFiles(_folder)) Assert.DoesNotContain("AQID", File.ReadAllText(file, Encoding.Latin1));
    }

    [Fact]
    public void TheOldCopyLosesARemovedPasswordAlsoLater()
    {
        WriteOld();
        var inventory = Store().Load().Inventory;
        Store().Save(inventory);
        Assert.True(File.Exists(At("hosts.v1.json")));
        Store().Save(inventory with { Accounts = [] });
        TheCopyHasNoPassword();
        Assert.Contains("192.0.2.1", File.ReadAllText(At("hosts.v1.json")));
    }

    [Fact]
    public void AChangedOldFileWithPasswordsIsNotKept()
    {
        WriteOld();
        File.WriteAllText(At("hosts.json"), File.ReadAllText(At("hosts.json")).Replace("192.0.2.1", "192.0.2.9"));
        var (inventory, trust) = Store().Load();
        Assert.Equal(Trust.Changed, trust);
        Store().Save(inventory);
        Assert.False(File.Exists(At("hosts.v1.json")));
    }

    [Fact]
    public void KeepsTheBackupWhenTheOldFileIsBroken()
    {
        WriteOld("hosts.backup.json");
        File.WriteAllText(At("hosts.json"), "FastRemote 1 AB");
        Store().Save(Store().Load().Inventory);
        TheCopyIsAListOfVersionOne("a");
        Assert.Equal("FastRemote 2", SecondLine("hosts.backup.json"));
    }

    // The second line says the format. A newer one there is refused like one in the first line.
    [Theory]
    [InlineData("hosts.json")]
    [InlineData("hosts.backup.json")]
    public void RefusesANewerFormatInTheSecondLine(string name)
    {
        Store().Save(Sample.Inventory());
        Store().Save(Sample.Inventory());
        Newer(name);
        var before = Snapshot();
        Assert.Throws<NewerVersionException>(() => Store().Load());
        Assert.Throws<NewerVersionException>(() => Store().Save(new Inventory()));
        Assert.Equal(before, Snapshot());
    }

    private void Newer(string name) =>
        File.WriteAllText(At(name), File.ReadAllText(At(name)).Replace("\nFastRemote 2\n", "\nFastRemote 3\n"));

    private (string, string)[] Snapshot() =>
        [.. Directory.GetFiles(_folder).Order().Select(f => (f, Convert.ToBase64String(File.ReadAllBytes(f))))];

    // Cleaning after a save must not write over, or delete, what a newer version has put there since.
    [Theory]
    [InlineData("hosts.backup.json")]
    [InlineData("hosts.json")]
    [InlineData("hosts.v1.json")]
    [InlineData("hosts.broken-20260102-000000000-000.json")]
    public void CleaningTouchesNothingWhenAFileIsNewer(string name)
    {
        var store = Store();
        var list = Sample.Inventory();
        store.Save(list);
        store.Save(list);
        // Each has a password that the list to clean for does not have, so without the refusal it would go.
        if (name != "hosts.backup.json" && name != "hosts.json") File.Copy(At("hosts.backup.json"), At(name));
        Newer(name);
        var before = Snapshot();
        // As the program calls it: with the file that it knows, or, for a newer main file, without having read one.
        var cleaner = name == "hosts.json" ? Store() : store;
        Assert.Equal(Cleaning.NotLooked, cleaner.Clean(list with { Accounts = [] }));
        Assert.Equal(before, Snapshot());
    }

    /// <summary>A list of format 2 with its backup, and then a file of version 1 in the place of the main one.</summary>
    private Inventory AVersionOneFileComesBack()
    {
        var list = Sample.Inventory();
        Store().Save(list);
        Store().Save(list);
        File.Delete(At("hosts.json"));
        var key = new FakeProtection().Open(File.ReadAllBytes(At("file.key")), "FastRemote file key");
        var body = Encoding.UTF8.GetBytes(Old);
        File.WriteAllBytes(At("hosts.json"), [.. "FastRemote 1 "u8, .. Encoding.ASCII.GetBytes(Convert.ToHexString(HMACSHA256.HashData(key, body))), (byte)'\n', .. body]);
        return list;
    }

    private string[] KeptAside() => Directory.GetFiles(_folder, "hosts.broken-*");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheBackupOfFormatTwoIsKeptAsideWhenAnOldFileIsUpgradedAgain(bool removePassword)
    {
        var list = AVersionOneFileComesBack();
        var (old, trust) = Store().Load();
        Assert.Equal((Trust.Intact, "a"), (trust, old.Hosts.Single().Name));
        var secret = Convert.ToBase64String(list.Accounts[0].Secret!);
        // The old file has the same password as the sample, so without the account it is nowhere any more.
        Assert.Equal("AQID", secret);
        Assert.True(Store().Save(removePassword ? old with { Accounts = [] } : old));
        var kept = File.ReadAllText(Assert.Single(KeptAside()));
        Assert.All(list.Hosts, h => Assert.Contains(h.Id.ToString(), kept));
        Assert.Equal(!removePassword, kept.Contains(secret));
        // Not taken into use by itself.
        Assert.Equal("a", Store().Load().Inventory.Hosts.Single().Name);
    }

    [Fact]
    public void CutsBetweenTheTwoWritesOfAnUpgradeLeaveNoPileOfCopies()
    {
        AVersionOneFileComesBack();
        var store = Store();
        var old = store.Load().Inventory;
        store.Wait = _ => { };
        store.BeforeStep = step => { if (step == "replace hosts.json") throw new IOException("made to fail"); };
        for (var i = 0; i < 4; i++) Assert.Throws<IOException>(() => store.Save(old));
        // The one copy of what the backup held before the first of them.
        Assert.Single(KeptAside());
    }

    [Fact]
    public void TheReasonForANewerListIsToldAsItIs()
    {
        Assert.Equal("這份清單是較新版本的 FastRemote 建立的，請改用較新的版本開啟。清單沒有被更改。", FastRemote.Core.Store.WhyNotRead(new NewerVersionException(), "x"));
        Assert.StartsWith("主機清單無法讀取", FastRemote.Core.Store.WhyNotRead(new IOException(), "x"));
    }

    [Theory]
    [InlineData("hosts.json", "FastRemote 3 ")]
    [InlineData("hosts.backup.json", "FastRemote 3 ")]
    [InlineData("hosts.json", "FastRemote 12 ")]
    [InlineData("hosts.json", "FastRemote 99999999999999 ")]
    public void RefusesANewerVersionAndWritesNothing(string name, string head)
    {
        Store().Save(Sample.Inventory());
        Store().Save(Sample.Inventory());
        File.WriteAllText(At(name), head + "something new");
        var before = Directory.GetFiles(_folder).Order().Select(f => (f, Convert.ToBase64String(File.ReadAllBytes(f)))).ToArray();
        Assert.Throws<NewerVersionException>(() => Store().Load());
        Assert.Throws<NewerVersionException>(() => Store().Save(new Inventory()));
        Assert.Throws<NewerVersionException>(() => Store().Save(new Inventory()));
        Assert.Equal(before, Directory.GetFiles(_folder).Order().Select(f => (f, Convert.ToBase64String(File.ReadAllBytes(f)))).ToArray());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void AFileCutAtAnyLengthGivesTheBackup(int version)
    {
        byte[] whole;
        if (version == 1) { whole = WriteOld(); File.Copy(At("hosts.json"), At("hosts.backup.json")); }
        else
        {
            Store().Save(new Inventory { Hosts = [Sample.Host("a", "a.test")] });
            Store().Save(new Inventory { Hosts = [Sample.Host("a", "a.test")] });
            whole = File.ReadAllBytes(At("hosts.json"));
        }
        for (var length = 0; length < whole.Length; length++)
        {
            File.WriteAllBytes(At("hosts.json"), whole[..length]);
            var (inventory, trust) = Store().Load();
            Assert.True(trust == Trust.Intact && inventory.Hosts.Single().Name == "a", $"cut at {length}: {trust}");
        }
        // And with no backup it is refused, never taken in part. Only the end of the JSON may be white space.
        File.Delete(At("hosts.backup.json"));
        for (var length = 0; length < whole.Length; length++)
        {
            File.WriteAllBytes(At("hosts.json"), whole[..length]);
            Assert.Throws<InvalidDataException>(() => Store().Load());
        }
    }
}

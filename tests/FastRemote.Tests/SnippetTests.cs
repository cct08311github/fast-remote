using System.Text;
using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

/// <summary>Saved commands: what is kept of them, where they are offered, and what happens to them with the list.</summary>
public sealed class SnippetTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory().FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private Store Store() => new(_folder, new FakeProtection());

    private static Snippet Command(string name, Guid? group = null, bool run = false, string text = "df -h") =>
        new() { Id = Guid.NewGuid(), Name = name, Text = text, Group = group, RunNow = run };

    private static Inventory With(params Snippet[] snippets) => Sample.Inventory() with { Snippets = snippets };

    [Fact]
    public void Keeps_only_what_can_be_seen_and_line_ends()
    {
        var snippet = Command("  a\r\nb\u202e  ", text: "ls\t-l\u0001\e[201~\u202e\r\necho 好\u2028x\r\n\r\n");
        Assert.Equal("a  b", snippet.Name);
        Assert.Equal("ls\t-l[201~\necho 好\nx", snippet.Text);
        // A line end at the end would run it at once.
        Assert.Equal("rm a", Command("a", text: "rm a\n").Text);
        Assert.Equal("rm a", Command("a", text: "rm a\n \t").Text);
        Assert.Equal("sudo ", Command("a", text: "sudo ").Text);
        Assert.Equal(100, Command(new string('n', 500)).Name.Length);
        Assert.Equal(10_000, Command("a", text: new string('t', 20_000)).Text.Length);
        Assert.Equal(500, With([.. Enumerable.Range(0, 600).Select(i => Command($"{i}"))]).Snippets.Count);
    }

    [Fact]
    public void Is_offered_for_all_or_inside_of_its_group()
    {
        var all = With(Command("all"), Command("outer", Sample.Production), Command("inner", Sample.Databases), Command("gone", Guid.NewGuid()));
        Assert.Equal(["all", "outer", "inner"], all.SnippetsFor(all.Hosts[0]).Select(s => s.Name));
        Assert.Equal(["all", "outer"], all.SnippetsFor(Sample.Host("a", "a.test", Sample.Production)).Select(s => s.Name));
        Assert.Equal(["all"], all.SnippetsFor(Sample.Host("a", "a.test")).Select(s => s.Name));
    }

    [Fact]
    public void Is_written_and_read_again()
    {
        var all = With(Command("a", Sample.Databases, true, "one\ntwo"), Command("b"));
        Store().Save(all);
        var (back, trust) = Store().Load();
        Assert.Equal(Trust.Intact, trust);
        Assert.Equal(all.Snippets, back.Snippets);
    }

    [Fact]
    public void A_list_without_any_is_written_as_before()
    {
        Store().Save(Sample.Inventory());
        var path = Path.Combine(_folder, "hosts2.json");
        Assert.DoesNotContain("snippets", File.ReadAllText(path), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Store().Load().Inventory.Snippets);
        var store = Store();
        store.Save(store.Load().Inventory with { Snippets = [] });
        Assert.DoesNotContain("snippets", File.ReadAllText(path), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("[{\"id\":\"00000000-0000-0000-0000-000000000001\",\"name\":\"a\"}]")]
    [InlineData("[{\"id\":\"00000000-0000-0000-0000-000000000001\",\"name\":\"a\",\"text\":null}]")]
    public void Refuses_a_file_with_one_that_is_not_whole(string snippets)
    {
        WriteWithSnippets(snippets);
        Assert.Throws<InvalidDataException>(() => Store().Load());
    }

    // The same file around them, so that the refusal above is about the snippet alone.
    [Theory]
    [InlineData("[]")]
    [InlineData("[{\"id\":\"00000000-0000-0000-0000-000000000001\",\"name\":\"a\",\"text\":\"b\"}]")]
    public void Takes_the_same_file_with_none_or_a_whole_one(string snippets)
    {
        WriteWithSnippets(snippets);
        Store().Load();
    }

    private void WriteWithSnippets(string snippets) =>
        File.WriteAllText(Path.Combine(_folder, "hosts2.json"), "{\"hosts\":[],\"groups\":[],\"accounts\":[],\"servers\":[],\"snippets\":" + snippets + "}");

    [Fact]
    public void A_file_that_somebody_else_changed_has_none()
    {
        Store().Save(With(Command("a", run: true), Command("b")));
        var path = Path.Combine(_folder, "hosts2.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("df -h", "rm -rf /tmp/x"));
        var (back, trust) = Store().Load();
        Assert.Equal(Trust.Changed, trust);
        Assert.True(back.Doubted);
        Assert.Empty(back.Snippets);
    }

    [Fact]
    public void Is_not_in_the_export() => Assert.DoesNotContain("df -h", Encoding.UTF8.GetString(Export.Csv(With(Command("a")))));

    [Fact]
    public void Moves_to_the_group_around_one_that_is_removed()
    {
        var all = With(Command("a", Sample.Databases, true), Command("b", Sample.Production, true), Command("c"));
        var inner = all.WithoutGroup(Sample.Databases);
        Assert.Equal((Sample.Production, true), (inner.Snippets[0].Group, inner.Snippets[0].RunNow));
        // With nothing around it, it must not run by itself on every host.
        var outer = all.WithoutGroup(Sample.Production);
        Assert.Equal((null, false), (outer.Snippets[1].Group, outer.Snippets[1].RunNow));
        Assert.Equal((Sample.Databases, true), (outer.Snippets[0].Group, outer.Snippets[0].RunNow));
        Assert.Equal(all.Snippets[2], outer.Snippets[2]);
    }

    private static Inventory Undone(Inventory before, Func<Inventory, Inventory> step, Func<Inventory, Inventory> since)
    {
        var undo = new Undo();
        var after = step(before);
        undo.Remember(before, after);
        Assert.True(undo.Can);
        return undo.Back(since(after));
    }

    [Fact]
    public void Undo_takes_back_what_was_made_changed_and_removed()
    {
        var one = Command("one", Sample.Databases, true);
        var before = With(one);
        Assert.Equal([one], Undone(before, i => i with { Snippets = [] }, i => i).Snippets);
        Assert.Equal([one], Undone(before, i => i with { Snippets = [one with { Text = "new", RunNow = false }] }, i => i).Snippets);
        Assert.Equal([one], Undone(before, i => i with { Snippets = [.. i.Snippets, Command("two")] }, i => i).Snippets);
        Assert.Equal([one], Undone(before, i => i.WithoutGroup(Sample.Databases), i => i).Snippets);
    }

    [Fact]
    public void Undo_keeps_what_was_changed_since_as_a_whole()
    {
        var one = Command("one", Sample.Databases, true);
        var since = one with { Text = "later", Group = null, RunNow = false };
        var back = Undone(With(one), i => i with { Snippets = [one with { Name = "renamed" }] }, i => i with { Snippets = [since] });
        Assert.Equal([since], back.Snippets);
    }

    [Fact]
    public void One_that_comes_back_without_its_group_does_not_run_by_itself()
    {
        var one = Command("one", Sample.Databases, true);
        var back = Undone(With(one), i => i with { Snippets = [] }, i => i with { Groups = [.. i.Groups.Where(g => g.Id != Sample.Databases)], Hosts = [] });
        var returned = Assert.Single(back.Snippets);
        Assert.Equal((null, false), (returned.Group, returned.RunNow));
    }
}

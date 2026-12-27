using System.Diagnostics;
using FastRemote.Core;
using Xunit;

namespace FastRemote.Tests;

public sealed class TimingTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fastremote").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    [Theory]
    [InlineData(1000)]
    [InlineData(5000)]
    public void StaysQuickWithManyHosts(int count)
    {
        var groups = Enumerable.Range(0, 100).Select(i => new Group { Id = Guid.NewGuid(), Name = $"g{i}", Options = new() { Sound = Sound.Here } }).ToArray();
        for (var i = 10; i < groups.Length; i++) groups[i] = groups[i] with { Parent = groups[i % 10].Id };
        var all = new Inventory
        {
            Groups = groups,
            Hosts = [.. Enumerable.Range(0, count).Select(i => Sample.Host($"server-{i:0000}", $"h{i}.test", groups[i % 100].Id) with { Tags = [$"t{i % 7}", "all"], Note = "月底備份用" })],
        };
        var store = new Store(_folder, new FakeProtection());
        store.Save(all);
        var search = new Search(all);
        var filter = new SmartGroup { Id = Guid.NewGuid(), Name = "x", Tags = ["t3"], Text = "server", Group = groups[3].Id };
        var lines = new List<string> { $"{count} hosts, file {new FileInfo(Path.Combine(_folder, "hosts2.json")).Length / 1024} KB" };

        void Time(string what, double limit, Action run)
        {
            run();
            var times = new List<double>();
            for (var i = 0; i < 11; i++)
            {
                var clock = Stopwatch.StartNew();
                run();
                times.Add(clock.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            lines.Add($"{what}: {times[5]:0.00} ms");
            Assert.True(times[5] < limit, $"{what}: {times[5]} ms");
        }

        Time("load", 2000, () => Assert.Equal(count, store.Load().Inventory.Hosts.Count));
        Time("save", 2000, () => store.Save(all));
        Time("search index", 1000, () => _ = new Search(all));
        Time("search", 100, () => search.Find("server 99"));
        Time("filter", 500, () => Assert.NotEmpty(all.Matching(filter)));
        Time("resolve every host", 2000, () => { foreach (var host in all.Hosts) _ = all.SettingsOf(host); });
        Time("resolve one host", 50, () => _ = all.SettingsOf(all.Hosts[^1]));
        Time("export", 2000, () => Export.Csv(all));
        TestContext.Current.TestOutputHelper!.WriteLine(string.Join("\n", lines));
        File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "timing.txt"), string.Join("\n", lines) + "\n");
    }
}

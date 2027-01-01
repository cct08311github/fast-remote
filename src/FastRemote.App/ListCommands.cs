using Avalonia.Controls;
using Avalonia.Media;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>What can be done with the hosts and groups that are chosen in the list. Each command is one change of the list.</summary>
internal static class ListCommands
{
    public static Task Move(MainWindow main, IReadOnlyList<Guid> hosts, Guid? group = null) => new MoveWindow(main, hosts, group).ShowDialog(main);

    public static Task<bool> Set(MainWindow main, IReadOnlyList<Guid> hosts, bool favorite) =>
        main.Change(() => main.Book.Step($"{(favorite ? "放進常用" : "移出常用")}（{hosts.Count} 台）", i => i.ChangeMany(hosts, new HostChanges { Favorite = favorite })));

    public static async Task TakeBack(MainWindow main)
    {
        if (main.Book.Undo.Last is not { } step) return;
        var now = main.Book.Now;
        var (_, held, lost) = main.Book.TakenBack();
        var text = $"只把「{step.Name}」改過的地方改回去。";
        if (lost.ChangedSince > 0) text += $"\n有 {lost.ChangedSince} 項在那之後又改過，改過的地方保留現在的樣子。";
        if (lost.GoneSince > 0) text += $"\n有 {lost.GoneSince} 項在那之後已經刪除，不會回來。";
        if (lost.ToTop > 0) text += $"\n有 {lost.ToTop} 項回不到原本的群組。";
        if (lost.NoAccount > 0) text += $"\n有 {lost.NoAccount} 項原本的帳號已經刪除。";
        if (lost.Unapproved > 0) text += $"\n有 {lost.Unapproved} 台主機的連線確認不會回來。";
        if (held.Count > 0) text += $"\n{string.Join("、", held.Take(5).Select(n => $"「{n}」"))}{(held.Count > 5 ? $"等 {held.Count} 個主機或群組" : "")}多出來的分享會維持關閉。";
        if (!await Ask.Show(main, $"復原「{step.Name}」？", text, "復原")) return;
        if (!ReferenceEquals(now, main.Book.Now)) { await Ask.Tell(main, "沒有復原", "清單剛才有變更。請再按一次復原。"); return; }
        await main.Change(main.Book.TakeBack);
    }

    public static Task Tag(MainWindow main, IReadOnlyList<Guid> hosts, bool add) => new TagWindow(main, hosts, add).ShowDialog(main);

    internal static string DeleteWarning(MainWindow main, IReadOnlyList<Guid> hosts)
    {
        var open = main.Tabs.Where(t => hosts.Contains(t.Host.Id)).ToArray();
        var text = "只從清單移除，不影響主機本身。";
        if (open.Length == 0) return text;
        text += $"\n目前開著的 {open.Length} 個分頁會保留。";
        if (open.Any(t => t.Host.Protocol == Protocol.Vnc)) text += "這些主機的 VNC 連線會停止。";
        if (open.Any(t => t.Host.Protocol != Protocol.Vnc)) text += "已連上的 RDP 和 SSH 不會中斷。正在使用儲存密碼登入的連線會取消。";
        return text;
    }

    public static async Task Delete(MainWindow main, IReadOnlyList<Guid> hosts)
    {
        const int Named = 5;
        var names = string.Join('\n', main.Book.Now.Hosts.Where(h => hosts.Contains(h.Id)).Take(Named).Select(h => $"「{h.Name}」"));
        if (hosts.Count > Named) names += $"\n另有 {hosts.Count - Named} 台";
        var text = names + "\n" + DeleteWarning(main, hosts);
        if (await Ask.Show(main, $"刪除 {hosts.Count} 台主機？", text, "刪除", danger: true)) await main.Change(() => main.Book.Step($"刪除 {hosts.Count} 台主機", i => i.WithoutHosts(hosts)));
    }

    private sealed class MoveWindow : SmallWindow
    {
        public MoveWindow(MainWindow main, IReadOnlyList<Guid> hosts, Guid? group)
        {
            var now = main.Book.Now;
            (string Name, Guid? Value)[] targets = [("最上層（不分組）", null), .. GroupList.Paths(now).Where(g => group is not { } moving || now.MayMoveGroup(moving, g.Group.Id)).Select(g => (g.Path, (Guid?)g.Group.Id))];
            var target = Choice(targets, group is { } one ? now.Groups.FirstOrDefault(g => g.Id == one)?.Parent : null);
            var good = Look.Button("搬移", () =>
            {
                var name = group is null ? $"搬移 {hosts.Count} 台主機" : "搬移群組";
                if (Try(() => main.Book.Step(name, i => i.Moved(hosts, group is { } id ? [id] : [], targets[target.SelectedIndex].Value)))) Close();
            }, "primary");
            good.IsDefault = true;
            var title = group is { } g ? $"搬移群組「{now.Groups.FirstOrDefault(x => x.Id == g)?.Name}」" : $"搬移 {hosts.Count} 台主機";
            Fill("搬到群組", 440, Look.Column(12, Look.Text(title, size: 16, weight: FontWeight.SemiBold), Field("搬到", target),
                new TextBlock { Text = SharingStays, Foreground = Look.Quiet, FontSize = 12, TextWrapping = TextWrapping.Wrap }), Look.Button("取消", Close), good);
            Opened += (_, _) => target.Focus();
        }
    }

    private sealed class TagWindow : SmallWindow
    {
        public TagWindow(MainWindow main, IReadOnlyList<Guid> hosts, bool add)
        {
            var there = main.Book.Now.Hosts.Where(h => hosts.Contains(h.Id)).SelectMany(h => h.Tags).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray();
            var typed = new TextBox { MaxLength = Tags.Longest };
            var pick = Choice([.. there.Select(t => (t, t))], there.FirstOrDefault() ?? "");
            var good = Look.Button(add ? "加上" : "移除", () =>
            {
                var tag = add ? typed.Text?.Trim() ?? "" : there.ElementAtOrDefault(pick.SelectedIndex) ?? "";
                if (Tags.Cleaned([tag]).Count == 0) { Say(add ? "請輸入標籤。" : "選取的主機沒有標籤。"); return; }
                BulkSkipped? skipped = null;
                var changes = add ? new HostChanges { AddTags = [tag] } : new HostChanges { RemoveTags = [tag] };
                if (!Try(() => main.Book.Step($"{(add ? "加上" : "移除")}標籤「{tag}」（{hosts.Count} 台）", i => i.ChangeMany(hosts, changes, out skipped)))) return;
                // A change that does less than was asked says so.
                if (skipped is { TagsNotAdded.Count: > 0 }) { Say($"{skipped.TagsNotAdded.Count} 台的標籤已滿（最多 {Tags.Most} 個），沒有加上；其他的已完成。"); return; }
                Close();
            }, "primary");
            good.IsDefault = true;
            Fill(add ? "加上標籤" : "移除標籤", 400, Look.Column(12, Look.Text($"{hosts.Count} 台主機", size: 16, weight: FontWeight.SemiBold), Field("標籤", add ? typed : pick)), Look.Button("取消", Close), good);
            Opened += (_, _) => (add ? (Control)typed : pick).Focus();
        }
    }
}

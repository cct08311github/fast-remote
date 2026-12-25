using Avalonia.Controls;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>One group that fills itself: a name and what a host has to have.</summary>
internal sealed class RuleWindow : SmallWindow
{
    public RuleWindow(MainWindow main, SmartGroup? rule)
    {
        var now = main.Book.Now;
        var name = new TextBox { Text = rule?.Name ?? "", MaxLength = 100 };
        var tags = new TextBox { Text = string.Join("; ", rule?.Tags ?? []), MaxLength = 700 };
        var text = new TextBox { Text = rule?.Text ?? "", MaxLength = 200 };
        (string Name, Protocol? Value)[] protocols = [("不限", null), ("RDP", Protocol.Rdp), ("SSH", Protocol.Ssh), ("VNC", Protocol.Vnc)];
        (string Name, Place? Value)[] places = [("不限", null), .. new[] { Place.Production, Place.Test, Place.Development, Place.None }.Select(p => (Look.Name(p), (Place?)p))];
        (string Name, Guid? Value)[] groups = [("不限", null), .. GroupList.Paths(now).Select(g => (g.Path, (Guid?)g.Group.Id))];
        (string Name, bool? Value)[] favorites = [("不限", null), ("只要常用", true), ("不要常用", false)];
        var protocol = Choice(protocols, rule?.Protocol);
        var place = Choice(places, rule?.Place);
        var group = Choice(groups, rule?.Group);
        var favorite = Choice(favorites, rule?.Favorite);

        var good = Look.Button("儲存", () =>
        {
            if (name.Text?.Trim() is not { Length: > 0 } given) { Say("請輸入名稱。"); return; }
            var next = new SmartGroup
            {
                Id = rule?.Id ?? Guid.NewGuid(), Name = given, Tags = (tags.Text ?? "").Split([';', '；', ',', '，', '、']), Text = text.Text?.Trim() is { Length: > 0 } part ? part : null,
                Protocol = protocols[protocol.SelectedIndex].Value, Place = places[place.SelectedIndex].Value, Group = groups[group.SelectedIndex].Value, Favorite = favorites[favorite.SelectedIndex].Value,
            };
            if (Try(() => main.Book.Change(i => i with { SmartGroups = rule is null || i.SmartGroups.All(s => s.Id != next.Id) ? [.. i.SmartGroups, next] : [.. i.SmartGroups.Select(s => s.Id == next.Id ? next : s)] }))) Close();
        }, "primary");
        good.IsDefault = true;
        var remove = Look.Button("刪除", async () =>
        {
            if (!await Ask.Show(this, $"刪除規則群組「{rule!.Name}」？", "主機不會刪除。", "刪除", danger: true)) return;
            if (Try(() => main.Book.Step($"刪除規則群組「{rule!.Name}」", i => i with { SmartGroups = [.. i.SmartGroups.Where(s => s.Id != rule.Id)] }))) Close();
        });
        var cancel = Look.Button("取消", Close);
        Fill("規則群組", 460, Look.Column(12, Look.Text(rule is null ? "新增規則群組" : rule.Name, size: 16, weight: Avalonia.Media.FontWeight.SemiBold),
            Field("名稱", name), Field("有這些標籤", tags, "多個標籤用分號分開，要全部都有。"), Field("名稱或位址包含", text),
            Beside((Field("連線方式", protocol), 1), (Field("環境", place), 1)), Beside((Field("在群組", group), 2), (Field("常用", favorite), 1))),
            rule is null ? [cancel, good] : [remove, cancel, good]);
        Opened += (_, _) => name.Focus();
    }
}

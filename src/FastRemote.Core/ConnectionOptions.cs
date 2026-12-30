namespace FastRemote.Core;

/// <summary>One change of the own options of a host or a group: an option set here, or taken back with <see cref="HostOptions.Without"/>.</summary>
public delegate HostOptions OptionEdit(HostOptions own);

/// <summary>What the window of the connection settings needs, apart from the window.</summary>
public sealed partial record Inventory
{
    /// <summary>
    /// The settings of something that sits in <paramref name="group"/> and says <paramref name="own"/> itself, so that what
    /// it says itself is <see cref="Layer.Host"/>. For a host as for a group, whose own group is the one around it.
    /// </summary>
    public Settings SettingsInside(Guid? group, HostOptions? own) => SettingsOf(new Host { Id = Guid.Empty, Name = "", Address = "", Group = group, Options = own });

    /// <summary>
    /// The settings for an attempt that is about to be sent, begun with the host as it was then. Its options and group are
    /// those that the list says now, because sharing can have been switched off while a question was open. A host that is
    /// no longer listed shares nothing.
    /// </summary>
    public Settings SettingsToSend(Host attempt) => Hosts.FirstOrDefault(h => h.Id == attempt.Id) is { } listed
        ? SettingsOf(listed)
        : SettingsOf(attempt with { Options = (attempt.Options ?? new()) with { Clipboard = false, Drives = "", Printers = false, SerialPorts = false, SmartCards = false } });

    /// <summary>
    /// The edits made to what the host says now, not to what it said when its window was opened, so that nothing that was
    /// written meanwhile is lost. Nothing else of the host changes. The same inventory when there is nothing to change.
    /// </summary>
    public Inventory WithHostOptions(Guid id, IReadOnlyCollection<OptionEdit> edits) =>
        Hosts.FirstOrDefault(h => h.Id == id) is { } host && Edited(host.Options, edits) is var next && !Equals(next, host.Options)
            ? this with { Hosts = [.. Hosts.Select(h => h.Id == id ? h with { Options = next } : h)] }
            : this;

    /// <inheritdoc cref="WithHostOptions"/>
    public Inventory WithGroupOptions(Guid id, IReadOnlyCollection<OptionEdit> edits) =>
        Groups.FirstOrDefault(g => g.Id == id) is { } group && Edited(group.Options, edits) is var next && !Equals(next, group.Options)
            ? this with { Groups = [.. Groups.Select(g => g.Id == id ? g with { Options = next } : g)] }
            : this;

    private static HostOptions? Edited(HostOptions? own, IReadOnlyCollection<OptionEdit> edits)
    {
        var next = own ?? new HostOptions();
        foreach (var edit in edits) next = edit(next);
        return next.IsEmpty ? null : next;
    }
}

/// <summary>Words about settings.</summary>
public static class SettingText
{
    /// <summary>Who said the value, for a window in which <see cref="Layer.Host"/> is what is being edited.</summary>
    public static string Source(Layer layer, Group? group) => layer switch
    {
        Layer.Host => "在這裡設定",
        Layer.Group => $"沿用：群組「{group!.Name}」",
        _ => "沿用：預設值",
    };

    public static string DriveNames(string letters) => letters.Length == 0 ? "關" : string.Join("、", letters.Select(letter => $"{letter}:"));

    /// <summary>What a connection offers the remote computer of this one.</summary>
    public static string Sharing(bool clipboard, bool printers, bool serialPorts, bool smartCards, string drives = "")
    {
        var shared = new[] { (clipboard, "剪貼簿"), (printers, "印表機"), (serialPorts, "序列埠"), (smartCards, "智慧卡") }.Where(s => s.Item1).Select(s => s.Item2).ToArray();
        var label = drives.Length == 0 ? "分享" : "其他分享";
        return $"{label}：{(shared.Length == 0 ? "無" : string.Join("、", shared))}　　磁碟分享：{DriveNames(drives)}";
    }
}

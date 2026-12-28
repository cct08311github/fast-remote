using System.Text.Json;
using System.Text.Json.Serialization;

namespace FastRemote.Core;

public enum Sound { Here, There, Off }

public enum ScreenMode { FollowWindow, Fixed }

/// <summary>Where Windows key combinations such as Alt+Tab go.</summary>
public enum WindowsKeys { ThisComputer, RemoteComputer, FullScreenOnly }

public sealed record ScreenSize(int Width, int Height);

/// <summary>One option of <see cref="HostOptions"/>, to name it.</summary>
public enum Option
{
    AdminSession, Screen, Size, SmartSizing, ColorDepth, Sound, WindowsKeys, Clipboard, Drives, Printers, SerialPorts, SmartCards,
    Wallpaper, Themes, DragContents, MenuAnimation, BitmapCache, Scaling, Reconnect, FontSize, ColorScheme, FontFamily,
}

/// <summary>
/// How to connect, as far as one layer says it: a host, a group or the person's defaults. Null means "from the layer above".
/// A value that makes no sense, from a file that somebody edited, is taken as not set.
/// </summary>
public sealed record HostOptions
{
    public const int SmallestSide = 200, LargestSide = 8192, SmallestFont = 6, LargestFont = 72;

    /// <summary>
    /// The colors of a remote desktop when nothing says otherwise: what 0.1.2 asked for. All built-in defaults connect as
    /// that version did, until a measurement says that another value is better.
    /// </summary>
    public const int DefaultColorDepth = 32;

    // The one place where the values are. An option is a member of Option and a property here; what goes over all of them,
    // such as Over and Without, reads this and names none.
    private object?[] _values = new object?[Enum.GetValues<Option>().Length];

    /// <summary>The options that give a server something of this computer when they are true. Drives do too.</summary>
    private static readonly Option[] Sharing = [Option.Clipboard, Option.Printers, Option.SerialPorts, Option.SmartCards];

    public bool? AdminSession { get => (bool?)_values[(int)Option.AdminSession]; init => Put(Option.AdminSession, value); }
    [JsonConverter(typeof(ScreenModeConverter))]
    public ScreenMode? Screen { get => (ScreenMode?)_values[(int)Option.Screen]; init => Put(Option.Screen, value is { } v && Enum.IsDefined(v) ? v : null); }
    /// <summary>The size for <see cref="ScreenMode.Fixed"/>.</summary>
    public ScreenSize? Size { get => (ScreenSize?)_values[(int)Option.Size]; init => Put(Option.Size, value is { Width: >= SmallestSide and <= LargestSide, Height: >= SmallestSide and <= LargestSide } ? value : null); }
    /// <summary>Shrink the picture when the server cannot change its size.</summary>
    public bool? SmartSizing { get => (bool?)_values[(int)Option.SmartSizing]; init => Put(Option.SmartSizing, value); }
    public int? ColorDepth { get => (int?)_values[(int)Option.ColorDepth]; init => Put(Option.ColorDepth, value is 16 or 24 or 32 ? value : null); }
    [JsonConverter(typeof(SoundConverter))]
    public Sound? Sound { get => (Sound?)_values[(int)Option.Sound]; init => Put(Option.Sound, value is { } v && Enum.IsDefined(v) ? v : null); }
    [JsonConverter(typeof(WindowsKeysConverter))]
    public WindowsKeys? WindowsKeys { get => (WindowsKeys?)_values[(int)Option.WindowsKeys]; init => Put(Option.WindowsKeys, value is { } v && Enum.IsDefined(v) ? v : null); }
    public bool? Clipboard { get => (bool?)_values[(int)Option.Clipboard]; init => Put(Option.Clipboard, value); }
    /// <summary>
    /// The letters of the drives that the server may use, such as "CD", or "" for none. There is no one switch for all of
    /// them, so that a drive that is plugged in later is not shared by itself.
    /// </summary>
    public string? Drives { get => (string?)_values[(int)Option.Drives]; init => Put(Option.Drives, DriveLetters(value)); }
    public bool? Printers { get => (bool?)_values[(int)Option.Printers]; init => Put(Option.Printers, value); }
    public bool? SerialPorts { get => (bool?)_values[(int)Option.SerialPorts]; init => Put(Option.SerialPorts, value); }
    public bool? SmartCards { get => (bool?)_values[(int)Option.SmartCards]; init => Put(Option.SmartCards, value); }
    public bool? Wallpaper { get => (bool?)_values[(int)Option.Wallpaper]; init => Put(Option.Wallpaper, value); }
    public bool? Themes { get => (bool?)_values[(int)Option.Themes]; init => Put(Option.Themes, value); }
    /// <summary>Show what is in a window while it is dragged.</summary>
    public bool? DragContents { get => (bool?)_values[(int)Option.DragContents]; init => Put(Option.DragContents, value); }
    public bool? MenuAnimation { get => (bool?)_values[(int)Option.MenuAnimation]; init => Put(Option.MenuAnimation, value); }
    /// <summary>Keep pictures of the screen in memory. They never go to the disk.</summary>
    public bool? BitmapCache { get => (bool?)_values[(int)Option.BitmapCache]; init => Put(Option.BitmapCache, value); }
    /// <summary>Percent from 100 to 500, or 0 for "as the screen", which is not the same as saying nothing.</summary>
    public int? Scaling { get => (int?)_values[(int)Option.Scaling]; init => Put(Option.Scaling, value is 0 or >= 100 and <= 500 ? value : null); }
    /// <summary>Connect again by itself after the network was gone.</summary>
    public bool? Reconnect { get => (bool?)_values[(int)Option.Reconnect]; init => Put(Option.Reconnect, value); }
    /// <summary>For SSH.</summary>
    public int? FontSize { get => (int?)_values[(int)Option.FontSize]; init => Put(Option.FontSize, value is >= SmallestFont and <= LargestFont ? value : null); }
    /// <summary>For SSH.</summary>
    public string? ColorScheme { get => (string?)_values[(int)Option.ColorScheme]; init => Put(Option.ColorScheme, value is not null && Clean.Text(value, 50) is { Length: > 0 } name ? name : null); }
    /// <summary>For SSH. A name of a font, or "auto"; whether it can be used is decided where it is used.</summary>
    public string? FontFamily { get => (string?)_values[(int)Option.FontFamily]; init => Put(Option.FontFamily, value is not null && Clean.Text(value, 100) is { Length: > 0 } name ? name : null); }

    internal object? this[Option option] => _values[(int)option];

    // A copy before the change: a record made with "with" starts with the same array.
    private void Put(Option option, object? value)
    {
        if (Equals(_values[(int)option], value)) return;
        _values = [.. _values];
        _values[(int)option] = value;
    }

    private HostOptions With(Func<Option, object?> value) => Of(value);

    internal static HostOptions Of(Func<Option, object?> value)
    {
        var values = new object?[Enum.GetValues<Option>().Length];
        foreach (var option in Enum.GetValues<Option>()) values[(int)option] = value(option);
        return new HostOptions { _values = values };
    }

    public bool Equals(HostOptions? other) => other is not null && _values.SequenceEqual(other._values);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var value in _values) hash.Add(value);
        return hash.ToHashCode();
    }

    [JsonIgnore]
    public bool IsEmpty => _values.All(v => v is null);

    /// <summary>With one option back to "from the layer above". Null when nothing is left.</summary>
    public HostOptions? Without(Option option)
    {
        var next = With(o => o == option ? null : this[o]);
        return next.IsEmpty ? null : next;
    }

    /// <summary>What is set here, and for the rest what <paramref name="below"/> says.</summary>
    internal HostOptions Over(HostOptions below) => With(o => this[o] ?? below[o]);

    /// <summary>
    /// Without what gives a server something of this computer. For a file that somebody else changed: what it switches off
    /// stays off, and nothing in it switches sharing on. The clipboard is on when nobody says anything, so it is for the
    /// defaults to say off.
    /// </summary>
    internal HostOptions? WithoutSharing()
    {
        var safe = With(o => Sharing.Contains(o) && this[o] is true || o == Option.Drives && Drives is { Length: > 0 } ? null : this[o]);
        return safe.IsEmpty ? null : safe;
    }

    /// <summary>With what <paramref name="from"/> did not share said here too, where nothing is said here.</summary>
    internal HostOptions KeepingUnshared(HostOptions from, HostOptions above) => With(o =>
        this[o]
        ?? (Sharing.Contains(o) && from[o] is false ? (object)false : null)
        // Drives are a list: fewer of them than above has to stay too, not only none.
        ?? (o == Option.Drives && from.Drives is { } d && (d.Length == 0 || (above.Drives ?? "").Any(c => !d.Contains(c))) ? d : null));

    // Only letters in their order, each once, as "CD". Anything else, such as "none" or "C:", shares no drive at all: read
    // letter by letter "none" would share E, N and O, and left unset it would take what the layer above shares.
    private static string? DriveLetters(string? value)
    {
        if (value is null) return null;
        var letters = value.ToUpperInvariant();
        for (var i = 0; i < letters.Length; i++)
            if (!char.IsAsciiLetter(value[i]) || i > 0 && letters[i] <= letters[i - 1]) return "";
        return letters;
    }
}

public sealed partial record Host
{
    public HostOptions? Options { get; init; }
}

public sealed partial record Group
{
    public HostOptions? Options { get; init; }
}

/// <summary>Who said a value: nobody, the person's defaults for all hosts, a group or the host itself.</summary>
public enum Layer { BuiltIn, Defaults, Group, Host }

/// <summary>What is in effect, and who said it. <paramref name="Group"/> is set when the layer is a group.</summary>
public readonly record struct Setting<T>(T Value, Layer Layer, Group? Group);

/// <summary>
/// Every option as it counts for one host: its own, else that of the nearest group that says one, else the person's default,
/// else what is written here. A scaling of null means "as the screen"; drives of "" mean none.
/// </summary>
public sealed class Settings
{
    private readonly List<(HostOptions Options, Layer Layer, Group? Group)> _layers = [];

    internal Settings(Host host, IEnumerable<Group> groups, HostOptions? defaults)
    {
        if (host.Options is { } own) _layers.Add((own, Layer.Host, null));
        foreach (var group in groups)
            if (group.Options is { } theirs) _layers.Add((theirs, Layer.Group, group));
        if (defaults is not null) _layers.Add((defaults, Layer.Defaults, null));
    }

    public Setting<bool> AdminSession => Of(Option.AdminSession, false);
    public Setting<ScreenMode> Screen => Of(Option.Screen, ScreenMode.FollowWindow);
    public Setting<ScreenSize> Size => Of(Option.Size, new ScreenSize(1920, 1080));
    public Setting<bool> SmartSizing => Of(Option.SmartSizing, false);
    public Setting<int> ColorDepth => Of(Option.ColorDepth, HostOptions.DefaultColorDepth);
    public Setting<Sound> Sound => Of(Option.Sound, Core.Sound.Here);
    public Setting<WindowsKeys> WindowsKeys => Of(Option.WindowsKeys, Core.WindowsKeys.ThisComputer);
    public Setting<bool> Clipboard => Of(Option.Clipboard, true);
    public Setting<string> Drives => Of(Option.Drives, "");
    public Setting<bool> Printers => Of(Option.Printers, false);
    public Setting<bool> SerialPorts => Of(Option.SerialPorts, false);
    public Setting<bool> SmartCards => Of(Option.SmartCards, false);
    public Setting<bool> Wallpaper => Of(Option.Wallpaper, true);
    public Setting<bool> Themes => Of(Option.Themes, true);
    public Setting<bool> DragContents => Of(Option.DragContents, true);
    public Setting<bool> MenuAnimation => Of(Option.MenuAnimation, true);
    public Setting<bool> BitmapCache => Of(Option.BitmapCache, true);
    public Setting<int?> Scaling => Of(Option.Scaling, 0) is var s ? new(s.Value == 0 ? null : s.Value, s.Layer, s.Group) : default;
    public Setting<bool> Reconnect => Of(Option.Reconnect, true);
    public Setting<int> FontSize => Of(Option.FontSize, 14);
    public Setting<string> ColorScheme => Of(Option.ColorScheme, "default");
    public Setting<string> FontFamily => Of(Option.FontFamily, "");

    private Setting<T> Of<T>(Option option, T otherwise)
    {
        foreach (var (options, layer, group) in _layers)
            if (options[option] is T value) return new(value, layer, group);
        return new(otherwise, Layer.BuiltIn, null);
    }
}

public sealed partial record Inventory
{
    /// <summary>The person's defaults for all hosts.</summary>
    public HostOptions? Defaults { get; init; }

    public Settings SettingsOf(Host host) => new(host, GroupsOf(host), Defaults);

    /// <summary>
    /// Removes a group; what was in it moves to the group around it. What the group did not share stays not shared: where a
    /// host or a group had such a value from it, and would share more without it, the value is written there.
    /// </summary>
    public Inventory WithoutGroup(Guid id)
    {
        if (Groups.FirstOrDefault(g => g.Id == id) is not { } gone) return this;
        // What counts above the removed group.
        var above = new HostOptions();
        var seen = new HashSet<Guid> { id };
        for (var next = gone.Parent; next is { } n && seen.Add(n) && Groups.FirstOrDefault(g => g.Id == n) is { } group; next = group.Parent)
            if (group.Options is { } theirs) above = above.Over(theirs);
        if (Defaults is { } usual) above = above.Over(usual);

        HostOptions? Keep(HostOptions? own)
        {
            if (gone.Options is not { } from) return own;
            var next = (own ?? new HostOptions()).KeepingUnshared(from, above);
            return next.IsEmpty ? null : next;
        }

        // A command for this group is for the one around it. With none around it, it does not run by itself anywhere else.
        var parent = gone.Parent is { } p && p != id && Groups.Any(g => g.Id == p) ? gone.Parent : null;
        return this with
        {
            Snippets = [.. Snippets.Select(s => s.Group != id ? s : parent is null ? s with { Group = null, RunNow = false } : s with { Group = parent })],
            Groups = [.. Groups.Where(g => g.Id != id).Select(g => g.Parent == id ? g with { Parent = gone.Parent, Options = Keep(g.Options) } : g)],
            Hosts = [.. Hosts.Select(h => h.Group == id ? h with { Group = gone.Parent, Options = Keep(h.Options) } : h)],
        };
    }

    /// <summary>
    /// Moving a host or a group never switches sharing on by itself. For each one that sits elsewhere than in
    /// <paramref name="before"/> and would now share more, "not shared" is written there; a move that adds nothing writes
    /// nothing. The same inventory when there is nothing to write.
    /// </summary>
    public Inventory WithoutNewSharing(Inventory before)
    {
        static HostOptions? NotMore(HostOptions? own, Settings was, Settings now)
        {
            static bool? Off(Setting<bool> was, Setting<bool> now) => !was.Value && now.Value ? false : null;
            var from = new HostOptions
            {
                Clipboard = Off(was.Clipboard, now.Clipboard), Printers = Off(was.Printers, now.Printers), SerialPorts = Off(was.SerialPorts, now.SerialPorts),
                SmartCards = Off(was.SmartCards, now.SmartCards), Drives = now.Drives.Value.Any(c => !was.Drives.Value.Contains(c)) ? was.Drives.Value : null,
            };
            return from.IsEmpty ? own : (own ?? new()).KeepingUnshared(from, new() { Drives = now.Drives.Value });
        }

        var result = this;
        // Groups first: what is written at a moved group holds for all that is inside it.
        var groups = before.Groups.DistinctBy(g => g.Id).ToDictionary(g => g.Id);
        foreach (var group in Groups)
        {
            if (!groups.TryGetValue(group.Id, out var old) || old.Parent == group.Parent) continue;
            var next = NotMore(group.Options, before.SettingsInside(old.Parent, old.Options), result.SettingsInside(group.Parent, group.Options));
            if (!Equals(next, group.Options)) result = result with { Groups = [.. result.Groups.Select(g => g.Id == group.Id ? g with { Options = next } : g)] };
        }

        var hosts = before.Hosts.DistinctBy(h => h.Id).ToDictionary(h => h.Id);
        var written = new Dictionary<Guid, HostOptions?>();
        foreach (var host in Hosts)
        {
            if (!hosts.TryGetValue(host.Id, out var old) || old.Group == host.Group) continue;
            var next = NotMore(host.Options, before.SettingsOf(old), result.SettingsOf(host));
            if (!Equals(next, host.Options)) written[host.Id] = next;
        }
        return written.Count == 0 ? result : result with { Hosts = [.. result.Hosts.Select(h => written.TryGetValue(h.Id, out var options) ? h with { Options = options } : h)] };
    }
}

/// <summary>A word that this program does not know counts as not set, and does not make the whole file unreadable.</summary>
internal abstract class KnownWord<T> : JsonConverter<T?> where T : struct, Enum
{
    public override T? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return reader.GetString() is { } text && Enum.GetNames<T>().Contains(text, StringComparer.OrdinalIgnoreCase) ? Enum.Parse<T>(text, true) : null;
        reader.Skip();
        return null;
    }

    public override void Write(Utf8JsonWriter writer, T? value, JsonSerializerOptions options)
    {
        if (value is { } known) writer.WriteStringValue(known.ToString());
        else writer.WriteNullValue();
    }
}

internal sealed class SoundConverter : KnownWord<Sound>;
internal sealed class ScreenModeConverter : KnownWord<ScreenMode>;
internal sealed class WindowsKeysConverter : KnownWord<WindowsKeys>;

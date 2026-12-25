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
    Wallpaper, Themes, DragContents, MenuAnimation, BitmapCache, Scaling, Reconnect, FontSize, ColorScheme,
}

/// <summary>
/// How to connect, as far as one layer says it: a host, a group or the person's defaults. Null means "from the layer above".
/// A value that makes no sense, from a file that somebody edited, is taken as not set.
/// </summary>
public sealed record HostOptions
{
    public const int SmallestSide = 200, LargestSide = 8192, SmallestFont = 6, LargestFont = 72;

    /// <summary>The colors of a remote desktop when nothing says otherwise. A measurement may change it.</summary>
    public const int DefaultColorDepth = 16;

    public bool? AdminSession { get; init; }
    [JsonConverter(typeof(ScreenModeConverter))]
    public ScreenMode? Screen { get; init => field = value is { } v && Enum.IsDefined(v) ? v : null; }
    /// <summary>The size for <see cref="ScreenMode.Fixed"/>.</summary>
    public ScreenSize? Size { get; init => field = value is { Width: >= SmallestSide and <= LargestSide, Height: >= SmallestSide and <= LargestSide } ? value : null; }
    /// <summary>Shrink the picture when the server cannot change its size.</summary>
    public bool? SmartSizing { get; init; }
    public int? ColorDepth { get; init => field = value is 16 or 24 or 32 ? value : null; }
    [JsonConverter(typeof(SoundConverter))]
    public Sound? Sound { get; init => field = value is { } v && Enum.IsDefined(v) ? v : null; }
    [JsonConverter(typeof(WindowsKeysConverter))]
    public WindowsKeys? WindowsKeys { get; init => field = value is { } v && Enum.IsDefined(v) ? v : null; }
    public bool? Clipboard { get; init; }
    /// <summary>
    /// The letters of the drives that the server may use, such as "CD", or "" for none. There is no one switch for all of
    /// them, so that a drive that is plugged in later is not shared by itself.
    /// </summary>
    public string? Drives { get; init => field = DriveLetters(value); }
    public bool? Printers { get; init; }
    public bool? SerialPorts { get; init; }
    public bool? SmartCards { get; init; }
    public bool? Wallpaper { get; init; }
    public bool? Themes { get; init; }
    /// <summary>Show what is in a window while it is dragged.</summary>
    public bool? DragContents { get; init; }
    public bool? MenuAnimation { get; init; }
    /// <summary>Keep pictures of the screen in memory. They never go to the disk.</summary>
    public bool? BitmapCache { get; init; }
    /// <summary>Percent from 100 to 500, or 0 for "as the screen", which is not the same as saying nothing.</summary>
    public int? Scaling { get; init => field = value is 0 or >= 100 and <= 500 ? value : null; }
    /// <summary>Connect again by itself after the network was gone.</summary>
    public bool? Reconnect { get; init; }
    /// <summary>For SSH.</summary>
    public int? FontSize { get; init => field = value is >= SmallestFont and <= LargestFont ? value : null; }
    /// <summary>For SSH.</summary>
    public string? ColorScheme { get; init => field = value is not null && Clean.Text(value, 50) is { Length: > 0 } name ? name : null; }

    [JsonIgnore]
    public bool IsEmpty => this == new HostOptions();

    /// <summary>With one option back to "from the layer above". Null when nothing is left.</summary>
    public HostOptions? Without(Option option)
    {
        var next = option switch
        {
            Option.AdminSession => this with { AdminSession = null },
            Option.Screen => this with { Screen = null },
            Option.Size => this with { Size = null },
            Option.SmartSizing => this with { SmartSizing = null },
            Option.ColorDepth => this with { ColorDepth = null },
            Option.Sound => this with { Sound = null },
            Option.WindowsKeys => this with { WindowsKeys = null },
            Option.Clipboard => this with { Clipboard = null },
            Option.Drives => this with { Drives = null },
            Option.Printers => this with { Printers = null },
            Option.SerialPorts => this with { SerialPorts = null },
            Option.SmartCards => this with { SmartCards = null },
            Option.Wallpaper => this with { Wallpaper = null },
            Option.Themes => this with { Themes = null },
            Option.DragContents => this with { DragContents = null },
            Option.MenuAnimation => this with { MenuAnimation = null },
            Option.BitmapCache => this with { BitmapCache = null },
            Option.Scaling => this with { Scaling = null },
            Option.Reconnect => this with { Reconnect = null },
            Option.FontSize => this with { FontSize = null },
            Option.ColorScheme => this with { ColorScheme = null },
            _ => this,
        };
        return next.IsEmpty ? null : next;
    }

    /// <summary>What is set here, and for the rest what <paramref name="below"/> says.</summary>
    internal HostOptions Over(HostOptions below) => new()
    {
        AdminSession = AdminSession ?? below.AdminSession, Screen = Screen ?? below.Screen, Size = Size ?? below.Size, SmartSizing = SmartSizing ?? below.SmartSizing,
        ColorDepth = ColorDepth ?? below.ColorDepth, Sound = Sound ?? below.Sound, WindowsKeys = WindowsKeys ?? below.WindowsKeys, Clipboard = Clipboard ?? below.Clipboard,
        Drives = Drives ?? below.Drives, Printers = Printers ?? below.Printers, SerialPorts = SerialPorts ?? below.SerialPorts, SmartCards = SmartCards ?? below.SmartCards,
        Wallpaper = Wallpaper ?? below.Wallpaper, Themes = Themes ?? below.Themes, DragContents = DragContents ?? below.DragContents,
        MenuAnimation = MenuAnimation ?? below.MenuAnimation, BitmapCache = BitmapCache ?? below.BitmapCache, Scaling = Scaling ?? below.Scaling,
        Reconnect = Reconnect ?? below.Reconnect, FontSize = FontSize ?? below.FontSize, ColorScheme = ColorScheme ?? below.ColorScheme,
    };

    /// <summary>
    /// Without what gives a server something of this computer. For a file that somebody else changed: what it switches off
    /// stays off, and nothing in it switches sharing on. The clipboard is on when nobody says anything, so it is for the
    /// defaults to say off.
    /// </summary>
    internal HostOptions? WithoutSharing()
    {
        var safe = this with
        {
            Clipboard = Clipboard == true ? null : Clipboard,
            Drives = Drives is { Length: > 0 } ? null : Drives,
            Printers = Printers == true ? null : Printers,
            SerialPorts = SerialPorts == true ? null : SerialPorts,
            SmartCards = SmartCards == true ? null : SmartCards,
        };
        return safe.IsEmpty ? null : safe;
    }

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

/// <summary>Every option as it counts for one host. A scaling of null means "as the screen"; drives of "" mean none.</summary>
public sealed record Settings(
    Setting<bool> AdminSession, Setting<ScreenMode> Screen, Setting<ScreenSize> Size, Setting<bool> SmartSizing, Setting<int> ColorDepth,
    Setting<Sound> Sound, Setting<WindowsKeys> WindowsKeys, Setting<bool> Clipboard, Setting<string> Drives, Setting<bool> Printers,
    Setting<bool> SerialPorts, Setting<bool> SmartCards, Setting<bool> Wallpaper, Setting<bool> Themes, Setting<bool> DragContents,
    Setting<bool> MenuAnimation, Setting<bool> BitmapCache, Setting<int?> Scaling, Setting<bool> Reconnect, Setting<int> FontSize,
    Setting<string> ColorScheme);

public sealed partial record Inventory
{
    /// <summary>The person's defaults for all hosts.</summary>
    public HostOptions? Defaults { get; init; }

    /// <summary>Every option of a host: its own, else that of the nearest group that says one, else the person's default.</summary>
    public Settings SettingsOf(Host host)
    {
        var groups = GroupsOf(host).ToArray();

        Setting<T> Of<T>(Func<HostOptions, T?> read, T otherwise) where T : struct
        {
            if (host.Options is { } own && read(own) is { } mine) return new(mine, Layer.Host, null);
            foreach (var group in groups)
                if (group.Options is { } options && read(options) is { } theirs) return new(theirs, Layer.Group, group);
            return Defaults is { } all && read(all) is { } usual ? new(usual, Layer.Defaults, null) : new(otherwise, Layer.BuiltIn, null);
        }

        Setting<T> OfClass<T>(Func<HostOptions, T?> read, T otherwise) where T : class
        {
            if (host.Options is { } own && read(own) is { } mine) return new(mine, Layer.Host, null);
            foreach (var group in groups)
                if (group.Options is { } options && read(options) is { } theirs) return new(theirs, Layer.Group, group);
            return Defaults is { } all && read(all) is { } usual ? new(usual, Layer.Defaults, null) : new(otherwise, Layer.BuiltIn, null);
        }

        var scaling = Of(o => o.Scaling, 0);
        return new Settings(
            Of(o => o.AdminSession, true), Of(o => o.Screen, ScreenMode.FollowWindow), OfClass(o => o.Size, new ScreenSize(1920, 1080)), Of(o => o.SmartSizing, true),
            Of(o => o.ColorDepth, HostOptions.DefaultColorDepth), Of(o => o.Sound, Sound.Off), Of(o => o.WindowsKeys, WindowsKeys.ThisComputer),
            Of(o => o.Clipboard, true), OfClass(o => o.Drives, ""), Of(o => o.Printers, false), Of(o => o.SerialPorts, false), Of(o => o.SmartCards, false),
            Of(o => o.Wallpaper, false), Of(o => o.Themes, false), Of(o => o.DragContents, false), Of(o => o.MenuAnimation, false), Of(o => o.BitmapCache, true),
            new(scaling.Value == 0 ? null : scaling.Value, scaling.Layer, scaling.Group),
            Of(o => o.Reconnect, true), Of(o => o.FontSize, 14), OfClass(o => o.ColorScheme, "default"));
    }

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
            var mine = own ?? new HostOptions();
            var next = mine with
            {
                Clipboard = mine.Clipboard ?? (from.Clipboard == false ? false : null),
                Printers = mine.Printers ?? (from.Printers == false ? false : null),
                SerialPorts = mine.SerialPorts ?? (from.SerialPorts == false ? false : null),
                SmartCards = mine.SmartCards ?? (from.SmartCards == false ? false : null),
                // Drives are a list: fewer of them than above has to stay too, not only none.
                Drives = mine.Drives ?? (from.Drives is { } d && (d.Length == 0 || (above.Drives ?? "").Any(c => !d.Contains(c))) ? d : null),
            };
            return next.IsEmpty ? null : next;
        }

        return this with
        {
            Groups = [.. Groups.Where(g => g.Id != id).Select(g => g.Parent == id ? g with { Parent = gone.Parent, Options = Keep(g.Options) } : g)],
            Hosts = [.. Hosts.Select(h => h.Group == id ? h with { Group = gone.Parent, Options = Keep(h.Options) } : h)],
        };
    }

    /// <summary>
    /// Makes what counts for this host the defaults for all hosts, sharing included. What nobody has said stays unsaid, so
    /// that it keeps following the program.
    /// </summary>
    public Inventory WithDefaultsFrom(Host host)
    {
        // The host first, then its groups, then the old defaults.
        var options = host.Options ?? new HostOptions();
        foreach (var group in GroupsOf(host))
            if (group.Options is { } theirs) options = options.Over(theirs);
        if (Defaults is { } usual) options = options.Over(usual);
        return this with { Defaults = options.IsEmpty ? null : options };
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

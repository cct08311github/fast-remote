using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FastRemote.Core;

namespace FastRemote.Rdp;

/// <summary>What the main window tells a session process. One JSON object per line, over the process's standard input.</summary>
public sealed record SessionCommand(string Do)
{
    /// <summary>In "open": the window of the main program that the connection's window is moved into once it is made.</summary>
    public long Parent { get; init; }
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    /// <summary>The scaling of the screen in percent, or 0 for none.</summary>
    public int Scale { get; init; }
    public ConnectionSettings? Settings { get; init; }
}

/// <summary>
/// Everything a connection needs. The main window keeps the password encrypted; over the pipe it goes opened, behind the
/// line of the command and never as part of it, see <see cref="CommandPipe"/>.
/// </summary>
public sealed record ConnectionSettings
{
    public required string Host { get; init; }
    public int Port { get; init; } = 3389;
    public string User { get; init; } = "";
    public string Domain { get; init; } = "";
    /// <summary>The password, encrypted by <see cref="FastRemote.Core.Secrets"/> for the account in <see cref="AccountId"/>.</summary>
    [JsonIgnore] public byte[]? ProtectedPassword { get; init; }
    [JsonIgnore] public string AccountId { get; init; } = "";
    public bool Clipboard { get; init; } = true;
    public string Drives { get; init; } = "";
    public bool Printers { get; init; }
    public bool SerialPorts { get; init; }
    public bool SmartCards { get; init; }
    /// <summary>
    /// The SHA-256 of the certificate that was written for the control, as 64 hex digits. The connection process connects
    /// only when it reads the same. Null when Windows itself trusts the certificate and nothing was written.
    /// </summary>
    public string? Certificate { get; init; }
    // What follows is left as the control has it, or as this program always had it, when nothing is said.
    public Sound? Sound { get; init; }
    public int? ColorDepth { get; init; }
    public bool? AdminSession { get; init; }
    public bool? SmartSizing { get; init; }
    /// <summary>The features of <see cref="Features"/> that the server is asked to leave out.</summary>
    public int? PerformanceFlags { get; init; }
    /// <summary>A remote desktop of this size, whatever the size of its window. Null follows the window.</summary>
    public int? FixedWidth { get; init; }
    public int? FixedHeight { get; init; }
    /// <summary>Percent, or 0 or null for the scaling of this screen.</summary>
    public int? Scaling { get; init; }
    /// <summary>How many bytes of password follow the line of the command. Null without a password.</summary>
    public int? PasswordLength { get; init; }
    /// <summary>In the connection process: the password in UTF-16, until it is given to the control.</summary>
    [JsonIgnore] public byte[]? Password { get; init; }

    public void Wipe() => CryptographicOperations.ZeroMemory(Password);

    /// <summary>The numbers of the control for what a server can leave out, see its PerformanceFlags.</summary>
    [Flags]
    public enum Features { None = 0, Wallpaper = 1, DragContents = 2, MenuAnimation = 4, Themes = 8 }

    /// <summary>
    /// With what counts for the host. Only individual drive letters can cross the pipe.
    /// The Windows key combinations are not handed over: nobody has shown on
    /// Windows that the protection of the keyboard still holds when the control sends them to the remote computer.
    /// </summary>
    public ConnectionSettings With(Settings settings)
    {
        var fixedSize = settings.Screen.Value == ScreenMode.Fixed ? settings.Size.Value : null;
        var without = (settings.Wallpaper.Value ? 0 : Features.Wallpaper) | (settings.DragContents.Value ? 0 : Features.DragContents)
            | (settings.MenuAnimation.Value ? 0 : Features.MenuAnimation) | (settings.Themes.Value ? 0 : Features.Themes);
        return this with
        {
            Clipboard = settings.Clipboard.Value, Drives = settings.Drives.Value, Printers = settings.Printers.Value,
            SerialPorts = settings.SerialPorts.Value, SmartCards = settings.SmartCards.Value,
            Sound = settings.Sound.Value, ColorDepth = settings.ColorDepth.Value, AdminSession = settings.AdminSession.Value,
            SmartSizing = settings.SmartSizing.Value, PerformanceFlags = (int)without, FixedWidth = fixedSize?.Width, FixedHeight = fixedSize?.Height, Scaling = settings.Scaling.Value ?? 0,
        };
    }

    /// <summary>
    /// For the connection process, which takes nothing on trust: the name of the first value that cannot be, or null.
    /// </summary>
    public string? Refusal()
    {
        static bool isSide(int value) => value is >= HostOptions.SmallestSide and <= HostOptions.LargestSide;
        if (string.IsNullOrEmpty(Host)) return nameof(Host);
        if (Port is < 1 or > 65535) return nameof(Port);
        if (!DriveSelection.Valid(Drives)) return nameof(Drives);
        if (Sound is { } sound && !Enum.IsDefined(sound)) return nameof(Sound);
        if (ColorDepth is not (null or 16 or 24 or 32)) return nameof(ColorDepth);
        if (PerformanceFlags is { } flags && (flags & ~0xF) != 0) return nameof(PerformanceFlags);
        if (FixedWidth is null != FixedHeight is null || FixedWidth is { } width && !isSide(width)) return nameof(FixedWidth);
        if (FixedHeight is { } height && !isSide(height)) return nameof(FixedHeight);
        if (Scaling is not (null or 0 or >= 100 and <= 500)) return nameof(Scaling);
        return null;
    }

    /// <summary>The remote desktop to ask for, when the window and its screen are like this.</summary>
    public DesktopSize Desktop(int width, int height, int scale) =>
        DesktopSize.Fit(FixedWidth ?? width, FixedHeight ?? height, Scaling is > 0 and var own ? own : scale);
}

/// <summary>What a session process reports. One JSON object per line, over the process's standard output.</summary>
public sealed record SessionEvent(string Kind)
{
    /// <summary>Milliseconds since the session process started.</summary>
    public long At { get; init; }
    public long Window { get; init; }
    public int Code { get; init; }
    public int Extended { get; init; }
    public string? Text { get; init; }
}

/// <summary>
/// The pipe to a connection process: one JSON line for each command, and behind a line with a password the bytes of that
/// password. So no string and no buffer of a reader, writer or serializer ever holds it.
/// </summary>
public static class CommandPipe
{
    /// <summary>In bytes. Far above what Windows takes as a password.</summary>
    public const int LongestPassword = 64 * 1024;

    /// <summary>Only an empty preparation may precede the opening. Neither command needs any settings.</summary>
    public static SessionCommand? ReadOpen(Stream pipe, Action prepared)
    {
        var first = Read(pipe);
        if (first == new SessionCommand("prepare"))
        {
            prepared();
            first = Read(pipe);
        }
        if (first is { Do: "open", Settings: null }) return first;
        first?.Settings?.Wipe();
        return null;
    }

    /// <summary>
    /// The password is opened here, just before it goes out, and wiped right after. <paramref name="pipe"/> must not keep a
    /// buffer of its own. Null when the command went out; else the report of a password that does not open, and nothing
    /// went out.
    /// </summary>
    public static SessionEvent? Write(Stream pipe, SessionCommand command, Func<byte[], string, byte[]> open)
    {
        byte[]? password = null;
        try
        {
            if (command.Settings is { } settings)
            {
                if (settings.ProtectedPassword is { } secret)
                {
                    try { password = open(secret, settings.AccountId); }
                    // The same report as when the connection process could not use it.
                    catch (Exception problem) when (problem is not OutOfMemoryException)
                    {
                        return new SessionEvent("problem") { Code = problem.HResult, Text = $"{problem.GetType().Name}: {problem.Message}" };
                    }
                }
                command = command with { Settings = settings with { PasswordLength = password?.Length } };
            }
            pipe.Write(Encoding.UTF8.GetBytes(ProtocolJson.Write(command) + "\n"));
            if (password is not null) pipe.Write(password);
            return null;
        }
        finally { CryptographicOperations.ZeroMemory(password); }
    }

    /// <summary>
    /// The next command, or null at the end of the pipe. Reads no byte more than the command has, so that no buffer holds
    /// what comes after it. The caller wipes the password.
    /// </summary>
    public static SessionCommand? Read(Stream pipe)
    {
        var line = new MemoryStream();
        Span<byte> one = stackalloc byte[1];
        while (true)
        {
            if (pipe.Read(one) == 0) return null;
            if (one[0] == '\n') break;
            line.WriteByte(one[0]);
        }
        var command = JsonSerializer.Deserialize(line.GetBuffer().AsSpan(0, (int)line.Length), ProtocolJson.Default.SessionCommand);
        if (command?.Settings is not { PasswordLength: { } length } settings) return command;
        if (length is < 0 or > LongestPassword || length % 2 != 0) throw new InvalidDataException();
        // Pinned, so that the garbage collector leaves no copy of it behind when it moves things.
        var password = GC.AllocateArray<byte>(length, pinned: true);
        var whole = false;
        try { whole = pipe.ReadAtLeast(password, length, throwOnEndOfStream: false) == length; }
        finally
        {
            if (!whole) CryptographicOperations.ZeroMemory(password);
        }
        return whole ? command with { Settings = settings with { Password = password } } : null;
    }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault)]
[JsonSerializable(typeof(SessionCommand))]
[JsonSerializable(typeof(SessionEvent))]
public sealed partial class ProtocolJson : JsonSerializerContext
{
    public static string Write(SessionCommand command) => JsonSerializer.Serialize(command, Default.SessionCommand);
    public static string Write(SessionEvent report) => JsonSerializer.Serialize(report, Default.SessionEvent);
    public static SessionCommand? ReadCommand(string line) => JsonSerializer.Deserialize(line, Default.SessionCommand);
    public static SessionEvent? ReadEvent(string line) => JsonSerializer.Deserialize(line, Default.SessionEvent);
}

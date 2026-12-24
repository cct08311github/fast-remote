using System.Text.Json;
using System.Text.Json.Serialization;

namespace FastRemote.Rdp;

/// <summary>What the main window tells a session process. One JSON object per line, over the process's standard input.</summary>
public sealed record SessionCommand(string Do)
{
    /// <summary>The window to live in, or 0 for a window of its own.</summary>
    public long Parent { get; init; }
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    /// <summary>The scaling of the screen in percent, or 0 for none.</summary>
    public int Scale { get; init; }
    public ConnectionSettings? Settings { get; init; }
}

/// <summary>Everything a connection needs. The password is only ever here in its encrypted form.</summary>
public sealed record ConnectionSettings
{
    public required string Host { get; init; }
    public int Port { get; init; } = 3389;
    public string User { get; init; } = "";
    public string Domain { get; init; } = "";
    /// <summary>The password, encrypted by <see cref="FastRemote.Core.Secrets"/> for the account in <see cref="AccountId"/>.</summary>
    public byte[]? ProtectedPassword { get; init; }
    public string AccountId { get; init; } = "";
    public bool Clipboard { get; init; } = true;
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

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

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
    /// <summary>How many bytes of password follow the line of the command. Null without a password.</summary>
    public int? PasswordLength { get; init; }
    /// <summary>In the connection process: the password in UTF-16, until it is given to the control.</summary>
    [JsonIgnore] public byte[]? Password { get; init; }

    public void Wipe() => CryptographicOperations.ZeroMemory(Password);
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

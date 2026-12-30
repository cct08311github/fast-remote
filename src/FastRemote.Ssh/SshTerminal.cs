using Renci.SshNet;

namespace FastRemote.Ssh;

public enum SshProblem { WrongSignIn, AnotherStep, ServerNotAccepted, ServerChanged, Unreachable, NoCommonSecurity, KeyFile, KeyFileLocked, Other }

public sealed class SshFailure(SshProblem problem, string message, Exception? inner = null) : Exception(message, inner)
{
    public SshProblem Problem => problem;

    /// <summary>The server's identity was accepted, so the password may have been sent.</summary>
    public bool SignInBegan { get; init; }
    /// <summary>False only when it is certain that the password did not go to the server.</summary>
    public bool PasswordSent { get; init; } = true;
}

public sealed record SshSettings
{
    public required string Host { get; init; }
    public int Port { get; init; } = 22;
    public required string User { get; init; }
    /// <summary>In UTF-8. The caller wipes it when the connection is there.</summary>
    public byte[]? Password { get; init; }
    public string? KeyFile { get; init; }
    public string? KeyPassphrase { get; init; }
    public int Columns { get; init; } = 80;
    public int Rows { get; init; } = 24;
    public TimeSpan Patience { get; init; } = TimeSpan.FromSeconds(15);
}

/// <summary>A signed-in SSH connection with one terminal. Reading and writing happen away from the main window's thread.</summary>
public sealed class SshTerminal : IDisposable
{
    private readonly SshClient _client;
    private readonly ShellStream _shell;

    private SshTerminal(SshClient client, ShellStream shell) => (_client, _shell) = (client, shell);

    /// <summary>
    /// Connects and signs in. A password is sent once. <paramref name="accept"/> is asked about a server that is seen for
    /// the first time, before anything secret is sent; it is never asked about a server whose key has changed.
    /// </summary>
    public static Task<SshTerminal> Open(SshSettings settings, HostKeys keys, Func<HostKey, bool> accept, CancellationToken stop = default) =>
        SshConnect.Open(settings, keys, accept, info => new SshClient(info), client =>
        {
            var shell = client.CreateShellStream("xterm-256color", (uint)settings.Columns, (uint)settings.Rows, 0, 0, 64 * 1024);
            client.KeepAliveInterval = TimeSpan.FromSeconds(30);
            return new SshTerminal(client, shell);
        }, stop);

    /// <summary>Waits for output. 0 means that the connection has ended.</summary>
    public int Read(byte[] buffer) => _shell.Read(buffer, 0, buffer.Length);

    public void Write(ReadOnlySpan<byte> text)
    {
        _shell.Write(text);
        _shell.Flush();
    }

    public void Resize(int columns, int rows) => _shell.ChangeWindowSize((uint)columns, (uint)rows, 0, 0);

    public string Security => $"{_client.ConnectionInfo.CurrentKeyExchangeAlgorithm}, {_client.ConnectionInfo.CurrentServerEncryption}, {_client.ConnectionInfo.CurrentHostKeyAlgorithm}";

    public void Dispose()
    {
        _shell.Dispose();
        _client.Dispose();
    }
}

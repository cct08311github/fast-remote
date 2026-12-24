using Renci.SshNet;
using Renci.SshNet.Messages.Transport;
using Renci.SshNet.Common;

namespace FastRemote.Ssh;

public enum SshProblem { WrongSignIn, ServerNotAccepted, ServerChanged, Unreachable, NoCommonSecurity, KeyFile, KeyFileLocked, Other }

public sealed class SshFailure(SshProblem problem, string message, Exception? inner = null) : Exception(message, inner)
{
    public SshProblem Problem => problem;

    /// <summary>The server's identity was accepted, so the password may have been sent.</summary>
    public bool SignInBegan { get; init; }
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
    // Methods with known weaknesses. A server that has nothing better is refused with a message that says so.
    private static readonly string[] Weak =
    [
        "diffie-hellman-group1-sha1", "diffie-hellman-group14-sha1", "diffie-hellman-group-exchange-sha1",
        "3des-cbc", "aes128-cbc", "aes192-cbc", "aes256-cbc", "ssh-dss", "ssh-rsa", "ssh-rsa-cert-v01@openssh.com", "ssh-dss-cert-v01@openssh.com",
        "hmac-md5", "hmac-md5-etm@openssh.com", "hmac-sha1", "hmac-sha1-96", "hmac-sha1-etm@openssh.com",
    ];

    private readonly SshClient _client;
    private readonly ShellStream _shell;

    private SshTerminal(SshClient client, ShellStream shell) => (_client, _shell) = (client, shell);

    /// <summary>
    /// Connects and signs in. A password is sent once. <paramref name="accept"/> is asked about a server that is seen for
    /// the first time, before anything secret is sent; it is never asked about a server whose key has changed.
    /// </summary>
    public static async Task<SshTerminal> Open(SshSettings settings, HostKeys keys, Func<HostKey, bool> accept, CancellationToken stop = default)
    {
        using var file = ReadKeyFile(settings);
        var problem = SshProblem.Other;
        ConnectionInfo info;
        try { info = new ConnectionInfo(settings.Host, settings.Port, settings.User, Methods(settings, file)) { Timeout = settings.Patience, RetryAttempts = 1 }; }
        catch (ArgumentException inner) { throw new SshFailure(SshProblem.Other, "The address or the user name cannot be used.", inner); }
        foreach (var weak in Weak)
        {
            info.KeyExchangeAlgorithms.Remove(weak);
            info.Encryptions.Remove(weak);
            info.HmacAlgorithms.Remove(weak);
            info.HostKeyAlgorithms.Remove(weak);
        }

        var signInBegan = false;
        var client = new SshClient(info);
        try
        {
            client.HostKeyReceived += (_, shown) =>
            {
                shown.CanTrust = false;
                var key = new HostKey(settings.Host, settings.Port, shown.HostKeyName, shown.FingerPrintSHA256);
                switch (keys.Check(key))
                {
                    case KeyCheck.Known: shown.CanTrust = signInBegan = true; break;
                    case KeyCheck.Changed: problem = SshProblem.ServerChanged; break;
                    default:
                        if (accept(key)) { keys.Accept(key); shown.CanTrust = signInBegan = true; }
                        else problem = SshProblem.ServerNotAccepted;
                        break;
                }
            };
            await client.ConnectAsync(stop).ConfigureAwait(false);
            var shell = client.CreateShellStream("xterm-256color", (uint)settings.Columns, (uint)settings.Rows, 0, 0, 64 * 1024);
            client.KeepAliveInterval = TimeSpan.FromSeconds(30);
            return new SshTerminal(client, shell);
        }
        catch (Exception inner) when (inner is not OperationCanceledException)
        {
            client.Dispose();
            throw Explain(problem, inner, signInBegan);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static PrivateKeyFile? ReadKeyFile(SshSettings settings)
    {
        if (settings.KeyFile is null) return null;
        try { return new PrivateKeyFile(settings.KeyFile, settings.KeyPassphrase); }
        catch (SshPassPhraseNullOrEmptyException inner) { throw new SshFailure(SshProblem.KeyFileLocked, "The key file needs its password.", inner); }
        catch (Exception inner) when (settings.KeyPassphrase is not null && inner is SshException or System.Security.Cryptography.CryptographicException)
        {
            throw new SshFailure(SshProblem.KeyFileLocked, "The key file does not open with this password.", inner);
        }
        catch (Exception inner) when (inner is not OutOfMemoryException) // A damaged file fails in many ways.
        {
            throw new SshFailure(SshProblem.KeyFile, "The key file does not open.", inner);
        }
    }

    private static AuthenticationMethod[] Methods(SshSettings settings, PrivateKeyFile? file)
    {
        var methods = new List<AuthenticationMethod>();
        if (file is not null) methods.Add(new PrivateKeyAuthenticationMethod(settings.User, file));
        if (settings.Password is { } password)
        {
            var plain = new PasswordAuthenticationMethod(settings.User, password);
            // Some servers only take the password as the answer to a question. Those that have already refused it do not
            // get it a second time, because that would count as another failed sign-in.
            var asked = new KeyboardInteractiveAuthenticationMethod(settings.User);
            var answered = false;
            asked.AuthenticationPrompt += (_, questions) =>
            {
                foreach (var question in questions.Prompts)
                {
                    if (answered || question.IsEchoed || plain.AllowedAuthentications is not null)
                        throw new SshAuthenticationException("The password was refused.");
                    answered = true;
                    question.Response = System.Text.Encoding.UTF8.GetString(password);
                }
            };
            methods.Add(plain);
            methods.Add(asked);
        }
        return methods.Count > 0 ? [.. methods] : throw new SshFailure(SshProblem.WrongSignIn, "There is no password and no key file.");
    }

    private static SshFailure Explain(SshProblem problem, Exception inner, bool signInBegan)
    {
        var (what, message) = problem switch
        {
            SshProblem.ServerChanged => (problem, "The server shows another key than before. Nothing was sent to it."),
            SshProblem.ServerNotAccepted => (problem, "The server was not accepted."),
            _ => inner switch
            {
                SshAuthenticationException => (SshProblem.WrongSignIn, "The server refused the sign-in."),
                SshConnectionException { DisconnectReason: DisconnectReason.KeyExchangeFailed } => (SshProblem.NoCommonSecurity, "The server only offers outdated encryption."),
                System.Net.Sockets.SocketException or SshOperationTimeoutException => (SshProblem.Unreachable, "The server does not answer."),
                _ => (SshProblem.Other, inner.Message),
            },
        };
        return new(what, message, inner) { SignInBegan = signInBegan };
    }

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

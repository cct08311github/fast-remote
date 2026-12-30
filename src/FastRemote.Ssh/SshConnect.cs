using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;

namespace FastRemote.Ssh;

/// <summary>Connecting and signing in, which is exactly the same for a terminal and for files.</summary>
internal static class SshConnect
{
    // Methods with known weaknesses. A server that has nothing better is refused with a message that says so.
    private static readonly string[] Weak =
    [
        "diffie-hellman-group1-sha1", "diffie-hellman-group14-sha1", "diffie-hellman-group-exchange-sha1",
        "3des-cbc", "aes128-cbc", "aes192-cbc", "aes256-cbc", "ssh-dss", "ssh-rsa", "ssh-rsa-cert-v01@openssh.com", "ssh-dss-cert-v01@openssh.com",
        "hmac-md5", "hmac-md5-etm@openssh.com", "hmac-sha1", "hmac-sha1-96", "hmac-sha1-etm@openssh.com",
    ];

    /// <summary>
    /// <paramref name="ready"/> makes what the caller wants of the signed-in client, which then owns it. A failure there is
    /// explained as a failure to connect is.
    /// </summary>
    public static async Task<TResult> Open<TClient, TResult>(SshSettings settings, HostKeys keys, Func<HostKey, bool> accept,
        Func<ConnectionInfo, TClient> create, Func<TClient, TResult> ready, CancellationToken stop) where TClient : BaseClient
    {
        using var file = ReadKeyFile(settings);
        var problem = SshProblem.Other;
        ConnectionInfo info;
        Func<bool> passwordSent = () => false;
        var anotherStep = false;
        try { info = new ConnectionInfo(settings.Host, settings.Port, settings.User, Methods(settings, file, ref passwordSent, () => anotherStep = true)) { Timeout = settings.Patience, RetryAttempts = 1 }; }
        catch (ArgumentException inner) { throw new SshFailure(SshProblem.Other, "The address or the user name cannot be used.", inner); }
        foreach (var weak in Weak)
        {
            info.KeyExchangeAlgorithms.Remove(weak);
            info.Encryptions.Remove(weak);
            info.HmacAlgorithms.Remove(weak);
            info.HostKeyAlgorithms.Remove(weak);
        }

        var signInBegan = false;
        var client = create(info);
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
            return ready(client);
        }
        catch (Exception inner) when (inner is not OperationCanceledException)
        {
            client.Dispose();
            if (anotherStep) throw new SshFailure(SshProblem.AnotherStep, "The server requires another sign-in step.", inner)
                { SignInBegan = signInBegan, PasswordSent = true };
            throw Explain(problem, inner, signInBegan, passwordSent());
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

    // A partial success is not a refusal. Never present the same password for the next factor.
    private static AuthenticationResult Checked(AuthenticationResult result, Action anotherStep)
    {
        if (result != AuthenticationResult.PartialSuccess) return result;
        anotherStep();
        throw new SshAuthenticationException("The server requires another sign-in step.");
    }

    private sealed class Password(string user, byte[] value, Action anotherStep) : PasswordAuthenticationMethod(user, value)
    {
        public override AuthenticationResult Authenticate(Session session) => Checked(base.Authenticate(session), anotherStep);
    }

    private sealed class Interactive(string user, Action anotherStep) : KeyboardInteractiveAuthenticationMethod(user)
    {
        public override AuthenticationResult Authenticate(Session session) => Checked(base.Authenticate(session), anotherStep);
    }

    /// <param name="passwordSent">Set to what tells afterwards whether the password went to the server.</param>
    private static AuthenticationMethod[] Methods(SshSettings settings, PrivateKeyFile? file, ref Func<bool> passwordSent, Action anotherStep)
    {
        var methods = new List<AuthenticationMethod>();
        if (file is not null) methods.Add(new PrivateKeyAuthenticationMethod(settings.User, file));
        if (settings.Password is { } password)
        {
            var plain = new Password(settings.User, password, anotherStep);
            // Some servers only take the password as the answer to a question. Those that have already refused it do not
            // get it a second time, because that would count as another failed sign-in.
            var asked = new Interactive(settings.User, anotherStep);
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
            // A refused sign-in comes after an answer to each method that was tried, and the answer to the password names
            // what else is allowed. So without that, and without an answered question, the password never left.
            passwordSent = () => answered || plain.AllowedAuthentications is not null;
        }
        return methods.Count > 0 ? [.. methods] : throw new SshFailure(SshProblem.WrongSignIn, "There is no password and no key file.") { PasswordSent = false };
    }

    private static SshFailure Explain(SshProblem problem, Exception inner, bool signInBegan, bool passwordSent)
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
        // Only a refusal is sure to have had every answer: a lost line can have taken the password with it.
        return new(what, message, inner) { SignInBegan = signInBegan, PasswordSent = what != SshProblem.WrongSignIn || passwordSent };
    }
}

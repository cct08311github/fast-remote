using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FastRemote.Core;
using FastRemote.Rdp;
using Microsoft.Win32;

namespace FastRemote.App;

/// <summary>
/// The part of the self-test for the check of certificates, against a server made up here: the first time, the same again,
/// and another certificate. The server counts what comes inside TLS, which is where the sign-in (TSRequest) goes.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class CertificateLiveTest
{
    public static async Task Run(MainWindow window)
    {
        using var server = new Server();
        var id = Guid.NewGuid();
        var account = new Account { Id = id, Name = "測試 憑證", User = "made-up", Domain = "TEST", Secret = Secrets.Protect("Made-up-" + Guid.NewGuid().ToString("N"), id.ToString()) };
        var host = new Host { Id = Guid.NewGuid(), Name = "憑證測試", Address = "127.0.0.2", Port = server.Port, Account = id };
        window.Book.Change(i => i with { Accounts = [.. i.Accounts, account], Hosts = [.. i.Hosts, host] });
        window.Book.Change(i => i with { Hosts = [.. i.Hosts.Select(h => h.Id == host.Id ? h with { Allowed = i.AllowanceFor(h) } : h)] });
        try
        {
            var first = Open();
            await Until(() => first.CardText.StartsWith("第一次連到這台主機", StringComparison.Ordinal), "The first connection does not ask about the certificate.");
            Require(first.ProcessId == 0 && server.Inside == 0, "Something was started or sent before the answer.");
            // A yes in the first moment does not count.
            await Task.Delay(1500);
            Click(first, "連線並記住");
            await Until(() => first.ProcessId != 0 && server.Inside > 0, "No sign-in reaches the server after the certificate was accepted.");
            window.Close(first);

            var before = server.Inside;
            var second = Open();
            await Until(() => second.ProcessId != 0 && server.Inside > before, "The same certificate again does not connect without a question.");
            window.Close(second);
            await Task.Delay(1000);

            server.Change();
            before = server.Inside;
            var connections = server.Connections;
            var third = Open();
            await Until(() => third.CardText.StartsWith("警告：", StringComparison.Ordinal), "Another certificate is not warned about.");
            await Task.Delay(3000);
            Require(third.ProcessId == 0, "A connection process was started for another certificate.");
            Require(server.Inside == before && server.Connections == connections + 1, "Something was sent to a server with another certificate.");
            Click(third, "不連線");
            await Until(() => third.State == TabState.Ended && third.CardText.StartsWith("尚未連線", StringComparison.Ordinal), "Saying no does not end the attempt.");
            window.Close(third);
            Console.WriteLine("fact certificate check: asked the first time, not the second, and nothing sent to another certificate");
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Terminal Server Client\Servers\127.0.0.2", throwOnMissingSubKey: false);
            window.Book.Change(i => i with { Hosts = [.. i.Hosts.Where(h => h.Id != host.Id)], Accounts = [.. i.Accounts.Where(a => a.Id != id)] });
        }

        RdpTab Open()
        {
            window.Open(window.Book.Now.Hosts.Single(h => h.Id == host.Id));
            return (RdpTab)window.Current!;
        }

        static void Click(RdpTab tab, string text) =>
            tab.Content.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == text).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        static async Task Until(Func<bool> done, string otherwise)
        {
            var time = Stopwatch.StartNew();
            while (!done())
            {
                Require(time.Elapsed.TotalSeconds < 60, otherwise);
                await Task.Delay(50);
            }
        }

        static void Require(bool good, string otherwise)
        {
            if (!good) throw new InvalidOperationException(otherwise);
        }
    }

    /// <summary>Answers the X.224 request, when one comes before TLS, does TLS, and then only reads.</summary>
    private sealed class Server : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Parse("127.0.0.2"), 0);
        private X509Certificate2 _certificate = Make();
        private int _inside, _connections;

        public Server()
        {
            _listener.Start();
            _ = Accept();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public int Inside => Volatile.Read(ref _inside);
        public int Connections => Volatile.Read(ref _connections);
        public void Change() => _certificate = Make();
        public void Dispose() => _listener.Stop();

        private static X509Certificate2 Make()
        {
            using var key = RSA.Create(2048);
            using var made = new CertificateRequest("CN=made-up.test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            // Windows cannot serve with a key that is only in memory.
            return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
        }

        private async Task Accept()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    Interlocked.Increment(ref _connections);
                    _ = Serve(client, _certificate);
                }
            }
            catch (Exception problem) when (problem is SocketException or ObjectDisposedException or InvalidOperationException) { }
        }

        private async Task Serve(TcpClient client, X509Certificate2 certificate)
        {
            using var mine = client;
            try
            {
                var stream = client.GetStream();
                var first = new byte[1];
                if (await client.Client.ReceiveAsync(first, SocketFlags.Peek).ConfigureAwait(false) == 0) return;
                if (first[0] == 3)
                {
                    var head = new byte[4];
                    await stream.ReadExactlyAsync(head).ConfigureAwait(false);
                    await stream.ReadExactlyAsync(new byte[Math.Max(0, (head[2] << 8 | head[3]) - 4)]).ConfigureAwait(false);
                    await stream.WriteAsync(new byte[] { 3, 0, 0, 19, 14, 0xD0, 0, 0, 0, 0, 0, 2, 0, 8, 0, 2, 0, 0, 0 }).ConfigureAwait(false);
                }
                using var tls = new SslStream(stream);
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }).ConfigureAwait(false);
                var bytes = new byte[4096];
                for (int read; (read = await tls.ReadAsync(bytes).ConfigureAwait(false)) > 0;) Interlocked.Add(ref _inside, read);
            }
            catch (Exception problem) when (problem is IOException or SocketException or System.Security.Authentication.AuthenticationException) { }
        }
    }
}

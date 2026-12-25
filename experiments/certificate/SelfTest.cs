using System.Formats.Asn1;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace CertificateTry;

/// <summary>Without Windows: the reading of TSRequests with made samples, and the relay between a made client and server.</summary>
internal static class SelfTest
{
    public static int Run()
    {
        var failed = 0;
        void Expect(string name, bool good, string told)
        {
            Console.WriteLine($"{(good ? "passed" : "FAILED")}: {name}: {told}");
            if (!good) failed++;
        }

        var first = Sample(token: 1);
        var proof = Sample(token: 3, key: true);
        var password = Sample(credentials: 1234);
        Expect("first token", TsRequest.Describe(first) == "negoTokens(NTLM NEGOTIATE, 40 bytes)", TsRequest.Describe(first));
        Expect("last token", TsRequest.Describe(proof) == "negoTokens(NTLM AUTHENTICATE, 40 bytes)+pubKeyAuth(48 bytes)+clientNonce", TsRequest.Describe(proof));
        Expect("credentials", TsRequest.Describe(password) == "authInfo(1234 bytes)", TsRequest.Describe(password));
        Expect("error", TsRequest.Describe(Sample(error: unchecked((int)0xC000006D))) == "errorCode(0xC000006D)", TsRequest.Describe(Sample(error: unchecked((int)0xC000006D))));

        List<string> found = [];
        var stream = new TsRequests((_, kinds) => found.Add(kinds));
        foreach (var one in (byte[])[.. first, .. password]) stream.Add([one]);
        stream.Add([3, 0, 0, 4]);
        stream.Add(password);
        stream.End();
        Expect("byte by byte, then other data", found.Count == 4 && found[1] == "authInfo(1234 bytes)" && found[2] == TsRequest.NotOne && found[3] == TsRequest.NotOne, string.Join(" / ", found));

        // Every byte of other data is counted, also of a message that never became whole.
        var other = 0;
        var counted = new TsRequests((length, kinds) => other += kinds == TsRequest.NotOne ? length : 0);
        counted.Add([3, 0, 0, 4]);
        counted.Add([1, 2, 3]);
        counted.End();
        var half = new TsRequests((length, kinds) => other += kinds == TsRequest.NotOne ? length : 0);
        half.Add(password.AsSpan(0, 100));
        half.End();
        Expect("other data and half a message", other == 7 + 100, $"{other} bytes");

        // The server drops the connection after the first message; what the program still sends is seen all the same.
        {
            using var key = RSA.Create(2048);
            using var real = Certificates.Make(key, "server.test");
            var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            var serving = Task.Run(async () =>
            {
                using var accepted = await server.AcceptTcpClientAsync();
                await using var tls = new SslStream(accepted.GetStream());
                await tls.AuthenticateAsServerAsync(real);
                await tls.ReadExactlyAsync(new byte[first.Length]);
                accepted.Client.LingerState = new LingerOption(true, 0);
                accepted.Close();
            });
            var relay = new Relay(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)server.LocalEndpoint, false, key.ExportSubjectPublicKeyInfo()) { Certificate = real };
            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, relay.Port);
            using (var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true))
            {
                tls.AuthenticateAsClient("server.test");
                tls.Write(first);
                serving.Wait(TimeSpan.FromSeconds(10));
                Thread.Sleep(500);
                tls.Write(proof);
                Thread.Sleep(500);
                tls.Write(password);
                tls.Write([3, 0, 0, 4]);
            }
            client.Close();
            Thread.Sleep(1000);
            server.Stop();
            var sent = relay.Connections.Single().Messages.Where(m => m.FromClient).ToArray();
            Expect("the server is gone, the program sends on", sent.Any(m => m.Kinds.StartsWith(TsRequest.Credentials, StringComparison.Ordinal)) && sent.Where(m => m.Kinds == TsRequest.NotOne).Sum(m => m.Length) == 4,
                string.Join(" / ", sent.Select(m => m.Kinds)) + $"; {relay.Connections.Single().How}");
        }

        foreach (var negotiates in (bool[])[false, true])
        {
            using var key = RSA.Create(2048);
            using var real = Certificates.Make(key, "server.test");
            using var shown = Certificates.Make(key, "other.test");
            var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            var serving = Task.Run(async () =>
            {
                using var accepted = await server.AcceptTcpClientAsync();
                var raw = accepted.GetStream();
                if (negotiates)
                {
                    await raw.ReadExactlyAsync(new byte[19]);
                    await raw.WriteAsync(new byte[] { 3, 0, 0, 19, 14, 0xD0, 0, 0, 0, 0, 0, 2, 0, 8, 0, 2, 0, 0, 0 });
                }
                await using var tls = new SslStream(raw);
                await tls.AuthenticateAsServerAsync(real);
                await tls.ReadExactlyAsync(new byte[first.Length]);
                await tls.WriteAsync(Sample(token: 2));
                await tls.ReadExactlyAsync(new byte[proof.Length + password.Length]);
                await tls.WriteAsync(Sample(key: true));
            });
            var relay = new Relay(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)server.LocalEndpoint, negotiates, key.ExportSubjectPublicKeyInfo()) { Certificate = shown };
            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, relay.Port);
            string? seen = null;
            using (var tls = new SslStream(client.GetStream(), false, (_, certificate, _, _) => { seen = certificate?.Subject; return true; }))
            {
                tls.AuthenticateAsClient("server.test");
                tls.Write(first);
                tls.ReadExactly(new byte[Sample(token: 2).Length]);
                tls.Write([.. proof, .. password]);
                tls.ReadExactly(new byte[Sample(key: true).Length]);
            }
            serving.Wait(TimeSpan.FromSeconds(10));
            server.Stop();
            var sent = relay.Connections.Single().Messages;
            var told = string.Join(" / ", sent.Select(m => $"{(m.FromClient ? "client" : "server")}: {m.Kinds}"));
            Expect($"relay{(negotiates ? " with its own X.224 negotiation" : "")}", serving.IsCompletedSuccessfully && seen == "CN=other.test" && sent.Count(m => m.FromClient) == 3
                && sent.Any(m => m.FromClient && m.Kinds.StartsWith(TsRequest.Credentials, StringComparison.Ordinal)), $"certificate {seen}; {told}");
        }

        // A server with another key than the expected one is not spoken to.
        {
            using var key = RSA.Create(2048);
            using var wrong = RSA.Create(2048);
            using var real = Certificates.Make(wrong, "server.test");
            var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            var serving = Task.Run(async () =>
            {
                using var accepted = await server.AcceptTcpClientAsync();
                await using var tls = new SslStream(accepted.GetStream());
                try { await tls.AuthenticateAsServerAsync(real); await tls.ReadExactlyAsync(new byte[1]); }
                catch (Exception problem) when (problem is IOException or System.Security.Authentication.AuthenticationException) { }
            });
            var relay = new Relay(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)server.LocalEndpoint, false, key.ExportSubjectPublicKeyInfo()) { Certificate = real };
            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, relay.Port);
            client.GetStream().WriteByte(0x16);
            serving.Wait(TimeSpan.FromSeconds(10));
            Thread.Sleep(500);
            var how = relay.Connections.Single().How;
            server.Stop();
            Expect("another key of the server", how?.Contains("TLS to the server", StringComparison.Ordinal) == true, how ?? "nothing");
        }
        Console.WriteLine(failed == 0 ? "all passed" : $"{failed} FAILED");
        return failed == 0 ? 0 : 1;
    }

    private static byte[] Sample(int token = 0, bool key = false, int credentials = 0, int? error = null)
    {
        static Asn1Tag Field(int number) => new(TagClass.ContextSpecific, number, true);
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence(Field(0))) writer.WriteInteger(6);
            if (token != 0)
                using (writer.PushSequence(Field(1)))
                using (writer.PushSequence())
                using (writer.PushSequence())
                using (writer.PushSequence(Field(0)))
                {
                    var message = new byte[40];
                    "NTLMSSP\0"u8.CopyTo(message);
                    message[8] = (byte)token;
                    writer.WriteOctetString(message);
                }
            if (credentials != 0)
                using (writer.PushSequence(Field(2))) writer.WriteOctetString(new byte[credentials]);
            if (key)
                using (writer.PushSequence(Field(3))) writer.WriteOctetString(new byte[48]);
            if (error is { } code)
                using (writer.PushSequence(Field(4))) writer.WriteInteger(code);
            if (token == 3)
                using (writer.PushSequence(Field(5))) writer.WriteOctetString(new byte[32]);
        }
        return writer.Encode();
    }
}

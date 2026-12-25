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

        Gates(Expect);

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

    private static void Gates(Action<string, bool, string> expect)
    {
        using var key = RSA.Create(2048);
        using var certificate = Certificates.Make(key, "server.test");
        var good = SHA256.HashData(key.ExportSubjectPublicKeyInfo());

        static byte[] Message(int type, byte[] body) => [(byte)type, (byte)(body.Length >> 16), (byte)(body.Length >> 8), (byte)body.Length, .. body];
        static byte[] Record(int type, byte[] body) => [(byte)type, 3, 3, (byte)(body.Length >> 8), (byte)body.Length, .. body];
        static byte[] Hello(params byte[] extensions) => Message(2, [3, 3, .. new byte[32], 0, 0xC0, 0x30, 0, (byte)(extensions.Length >> 8), (byte)extensions.Length, .. extensions]);
        var der = certificate.RawData;
        static byte[] Length(int length) => [(byte)(length >> 16), (byte)(length >> 8), (byte)length];
        var shown = Message(11, [.. Length(der.Length + 3), .. Length(der.Length), .. der]);
        byte[] messages = [.. Hello(), .. shown, .. Message(14, [])];

        // The messages over several records, the bytes one at a time.
        var whole = new Handshake();
        foreach (var one in (byte[])[.. Record(22, messages[..7]), .. Record(22, messages[7..300]), .. Record(22, messages[300..])]) whole.Add([one]);
        expect("handshake in pieces", whole.Cut is null && whole.PublicKeyHash?.AsSpan().SequenceEqual(good) == true && whole.Messages.Count == 3, $"{whole.Cut ?? "read"}: {string.Join(", ", whole.Messages)}");

        foreach (var (name, bytes, reason) in new (string, byte[], string)[]
        {
            ("TLS 1.3", Record(22, Hello(0, 43, 0, 2, 3, 4)), "TLS 1.3"),
            ("resumed", [.. Record(22, Hello()), .. Record(20, [1])], "resumed"),
            ("resumed with a ticket", Record(22, [.. Hello(), .. Message(4, new byte[20])]), "resumed"),
            ("X.224 instead", Fake.Confirm(2, 0), "not a TLS record"),
            ("an alert", Record(21, [2, 40]), "alert"),
            ("a long record", [22, 3, 3, 0xFF, 0xFF, 0], "length"),
            ("a long message", Record(22, [.. Hello(), 11, 0xFF, 0xFF, 0xFF]), "too long"),
            ("no certificate in it", Record(22, [.. Hello(), .. Message(11, [0, 0, 3, 0, 0, 0])]), "a Certificate message that cannot be read"),
            ("a broken certificate", Record(22, [.. Hello(), .. Message(11, [0, 0, 7, 0, 0, 4, 1, 2, 3, 4])]), "a certificate that cannot be read"),
            ("another message first", Record(22, Message(14, [])), "no ServerHello"),
        })
        {
            var one = new Handshake();
            one.Add(bytes);
            expect($"cut: {name}", one.PublicKeyHash is null && one.Cut?.Contains(reason, StringComparison.Ordinal) == true, one.Cut ?? "not cut");
        }

        // Random bytes and damaged handshakes, always the same ones: no exception, and no key but the one in the sample.
        var random = new Random(23);
        var sample = Record(22, messages);
        var (broken, other) = (0, 0);
        for (var run = 0; run < 3000; run++)
        {
            byte[] bytes = run % 2 == 0 ? new byte[random.Next(1, 2000)] : [.. sample];
            if (run % 2 == 0) random.NextBytes(bytes);
            else for (var i = random.Next(1, 6); i > 0; i--) bytes[random.Next(run % 4 == 1 ? 60 : bytes.Length)] = (byte)random.Next(256);
            var one = new Handshake();
            try
            {
                for (var at = 0; at < bytes.Length;)
                {
                    var take = Math.Min(random.Next(1, 700), bytes.Length - at);
                    one.Add(bytes.AsSpan(at, take));
                    at += take;
                }
                Handshake.Offer(bytes);
                if (run % 2 == 0 && one.PublicKeyHash is not null) other++;
            }
            catch (Exception problem) { if (broken++ == 0) Console.WriteLine(problem); }
        }
        expect("3000 random and damaged inputs", broken == 0 && other == 0, $"{broken} exceptions, {other} keys out of noise");

        // The gate between a real TLS client and server.
        foreach (var isRecorded in (bool[])[true, false])
        {
            var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            var inside = 0;
            var serving = Task.Run(async () =>
            {
                using var accepted = await server.AcceptTcpClientAsync();
                await using var tls = new SslStream(accepted.GetStream());
                try
                {
                    await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate, EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 });
                    inside = await tls.ReadAsync(new byte[100]);
                    await tls.WriteAsync(new byte[1]);
                }
                catch (Exception problem) when (problem is IOException or System.Security.Authentication.AuthenticationException) { }
            });
            var gate = new Gate(new IPEndPoint(IPAddress.Loopback, 0), (IPEndPoint)server.LocalEndpoint, false) { Record = isRecorded ? good : new byte[32] };
            var reached = false;
            using (var client = new TcpClient())
            {
                client.Connect(IPAddress.Loopback, gate.Port);
                using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
                try
                {
                    tls.AuthenticateAsClient(new SslClientAuthenticationOptions { TargetHost = "server.test", EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12 });
                    tls.Write(new byte[10]);
                    reached = tls.Read(new byte[1]) == 1;
                }
                catch (Exception problem) when (problem is IOException or System.Security.Authentication.AuthenticationException) { }
            }
            serving.Wait(TimeSpan.FromSeconds(10));
            Thread.Sleep(500);
            server.Stop();
            var seen = gate.Connections.Single();
            var data = seen.FromProgram.Count(r => r.Type == 23);
            expect($"gate, {(isRecorded ? "recorded key" : "another key")}",
                isRecorded ? reached && inside == 10 && seen.IsPassed && data > 0 : !reached && inside == 0 && seen.ToProgram == 0 && data == 0 && seen.Cut == Gate.NotRecorded,
                $"{seen.Offer}; {seen.Cut ?? "passed"}; {seen.ToProgram} bytes to the program, {data} data records from it");
        }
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

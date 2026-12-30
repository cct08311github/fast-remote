using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using FastRemote.Core;
using FastRemote.Ssh;

/// <summary>The file transfer against the real server, in a folder below the home of the test user that is removed again.</summary>
internal static class FileChecks
{
    private static readonly CancellationToken None = CancellationToken.None;

    public static async Task Run(Func<string, Func<Task>, Task> check, string folder, int port, string user, byte[] password, Func<int> attempts)
    {
        var keys = new HostKeys([]);
        SshSettings To(int to) => new() { Host = "127.0.0.1", Port = to, User = user, Password = password };
        Task<SftpFiles> Connect(int to) => SftpFiles.Open(To(to), keys, _ => true);

        using var files = await Connect(port);
        using var terminal = await SshTerminal.Open(To(port), keys, _ => true);
        var home = await files.Home(None);
        var root = RemotePath.Join(home, "filecheck-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)));
        var local = Directory.CreateDirectory(Path.Combine(folder, "local")).FullName;
        await files.MakeFolder(root, None);
        var asked = 0;

        void Shell(string command)
        {
            var mark = ++asked;
            terminal.Write(Encoding.UTF8.GetBytes($"cd '{root}' && {command}; echo done-$(({mark}+1000))\n"));
            var seen = new MemoryStream();
            var buffer = new byte[4096];
            var reading = Task.Run(() =>
            {
                while (terminal.Read(buffer) is > 0 and var count)
                {
                    seen.Write(buffer, 0, count);
                    if (Encoding.UTF8.GetString(seen.ToArray()).Contains($"done-{mark + 1000}")) return;
                }
            });
            Require(reading.Wait(TimeSpan.FromSeconds(30)), "The command did not end.");
        }

        string At(string name) => RemotePath.Join(root, name);
        string Here(string name) => Path.Combine(local, name);
        async Task<RemoteItem> Item(string path) => await files.Find(path, None) ?? throw new InvalidOperationException($"Nothing at {path}.");
        async Task<byte[]> Read(string path)
        {
            await using var stream = await files.OpenRead(path, None);
            var all = new MemoryStream();
            await stream.CopyToAsync(all);
            return all.ToArray();
        }
        async Task Write(string path, string text, int mode = 420)
        {
            await using var part = await files.Create(path, None);
            await part.Write(new MemoryStream(Encoding.UTF8.GetBytes(text)), 0, new Nothing(), None);
            await part.SetMode(mode, None);
        }
        async Task Fails(RemoteProblem problem, Func<Task> work)
        {
            try { await work(); }
            catch (RemoteFault fault)
            {
                Require(fault.Problem == problem, $"The problem is {fault.Problem}: {fault.Message}");
                return;
            }
            throw new InvalidOperationException("It was done.");
        }
        byte[] Hash(string path)
        {
            using var stream = File.OpenRead(path);
            return SHA256.HashData(stream);
        }
        void Random(string path, int length)
        {
            using var stream = File.Create(path);
            var block = new byte[1 << 20];
            for (var left = length; left > 0; left -= block.Length)
            {
                RandomNumberGenerator.Fill(block);
                stream.Write(block, 0, Math.Min(left, block.Length));
            }
        }
        async Task<Transfer> Up(IRemoteFiles remote, string to, Choice choice, params string[] names)
        {
            var plan = await TransferPlan.Upload(remote, [.. names.Select(Here)], to, None);
            foreach (var file in plan.Files) plan.Decide(file, choice);
            var transfer = new Transfer(plan);
            await transfer.Run(remote, None);
            return transfer;
        }
        async Task<Transfer> Down(IRemoteFiles remote, string into, params string[] paths)
        {
            var items = new List<RemoteItem>();
            foreach (var path in paths) items.Add(await remote.Find(path, None) ?? throw new InvalidOperationException("Nothing."));
            var transfer = new Transfer(await TransferPlan.Download(remote, items, into, None));
            await transfer.Run(remote, None);
            return transfer;
        }
        static void AllDone(Transfer transfer) => Require(transfer.Files.All(file => file.Status.State == FileState.Done),
            string.Join("; ", transfer.Files.Select(file => $"{file.Plan.To}: {file.Status}")));

        await check("files: lists Chinese names, and tells the four kinds of link apart without following", async () =>
        {
            await files.MakeFolder(At("清單"), None);
            await Write(At("清單/檔案 一.txt"), "一");
            Shell("cd 清單 && mkdir 子資料夾 && ln -s '檔案 一.txt' tofile && ln -s 子資料夾 tofolder && ln -s not-there dangling && ln -s /nowhere/at/all far && ln -s loop loop && mkfifo pipe");
            var list = await files.List(At("清單"), None);
            string Kinds() => string.Join(",", list.Items.OrderBy(item => item.Name, StringComparer.Ordinal).Select(item => $"{item.Name}:{item.Kind}"));
            Require(list.Path == At("清單") && list.Hidden == 0 && !list.IsCut && list.Items.Count == 8, Kinds());
            foreach (var item in list.Items)
            {
                var found = await Item(item.Path);
                Require(found.Kind == item.Kind && found.Path == item.Path && found.Name == item.Name, $"{item.Name} is found as {found.Kind} at {found.Path}.");
            }
            foreach (var name in new[] { "tofile", "tofolder", "dangling", "far", "loop" })
                Require(list.Items.Single(item => item.Name == name).Kind == RemoteKind.Link, Kinds());
            Require((await Item(At("清單/pipe"))).Kind == RemoteKind.Other, "The pipe.");
            Require(await files.Find(At("清單/nothing"), None) is null && await files.Find(At("nothing/at/all"), None) is null, "Something is there.");
            Require((await files.Follow(At("清單/tofile"), None)) is { Kind: RemoteKind.File, Size: 3 }, "The link to the file.");
            Require((await files.Follow(At("清單/tofolder"), None)) is { Kind: RemoteKind.Folder }, "The link to the folder.");
            Require(await files.Follow(At("清單/dangling"), None) is null && await files.Follow(At("清單/far"), None) is null, "A dangling link leads somewhere.");
            Require((await files.List(At("清單/tofolder"), None)).Path == At("清單/子資料夾"), "The list of a link does not say where it is.");
            var file = await Item(At("清單/檔案 一.txt"));
            Require(file is { Size: 3, Mode: 420 } && (DateTime.UtcNow - file.Modified).Duration() < TimeSpan.FromMinutes(5), $"{file}");
        });

        await check("files: deletes and renames a link itself, and never writes through one", async () =>
        {
            await files.MakeFolder(At("links"), None);
            await Write(At("links/target"), "target");
            Shell("cd links && mkdir sub && touch sub/inside && ln -s target a && ln -s sub b && ln -s gone c && ln -s gone d && ln -s target e");
            await files.Delete(await Item(At("links/a")), None);
            await files.Delete((await files.List(At("links"), None)).Items.Single(item => item.Name == "b"), None);
            await files.Delete(await Item(At("links/c")), None);
            Require(await files.Find(At("links/target"), None) is { Kind: RemoteKind.File } && await files.Find(At("links/sub/inside"), None) is not null, "A target is gone.");
            Require((await files.List(At("links"), None)).Items.Count == 4, "A link is left.");
            await files.Rename(await Item(At("links/e")), "f", None);
            Require(await files.Find(At("links/f"), None) is { Kind: RemoteKind.Link } && await files.Find(At("links/target"), None) is { Kind: RemoteKind.File }, "The target was renamed.");

            await Write(At("links/plain"), "plain");
            await Fails(RemoteProblem.Exists, async () => await files.MoveNew(At("links/plain"), At("links/d"), None));
            await Fails(RemoteProblem.Exists, async () => await files.Rename(await Item(At("links/plain")), "d", None));
            await Fails(RemoteProblem.Exists, () => files.MakeFolder(At("links/d"), None));
            await Fails(RemoteProblem.Other, async () => await (await files.Reopen(At("links/f"), None)).DisposeAsync());
            await Fails(RemoteProblem.Exists, async () => await (await files.Create(At("links/f"), None)).DisposeAsync());
            // A link at the new name is replaced itself.
            await files.Replace(At("links/plain"), At("links/f"), None);
            Require(await files.Find(At("links/f"), None) is { Kind: RemoteKind.File } && Encoding.UTF8.GetString(await Read(At("links/f"))) == "plain", "The link was not replaced.");
            Require(await files.Find(At("links/gone"), None) is null, "Something was made where a link leads to.");
            Require(Encoding.UTF8.GetString(await Read(At("links/target"))) == "target" && (await Item(At("links/target"))).Mode == 420, "The target was changed.");
        });

        await check("files: what becomes a link after it was listed is deleted or renamed as the link, or not at all", async () =>
        {
            await files.MakeFolder(At("swap"), None);
            await Write(At("swap/target"), "target");
            Shell("cd swap && mkdir sub kept && touch kept/inside one two");
            var listed = (await files.List(At("swap"), None)).Items.ToDictionary(item => item.Name);
            Shell("cd swap && ln -sfn target one && ln -sfn target two && rmdir sub && ln -s kept sub");
            await files.Delete(listed["one"], None);
            await files.Rename(listed["two"], "three", None);
            // The server says for a link where a folder was that there is no such thing.
            await Fails(RemoteProblem.Gone, () => files.Delete(listed["sub"], None));
            Require(await files.Find(At("swap/three"), None) is { Kind: RemoteKind.Link } && await files.Find(At("swap/one"), None) is null, "Not the link.");
            Require(await files.Find(At("swap/kept/inside"), None) is not null && await files.Find(At("swap/sub"), None) is { Kind: RemoteKind.Link }, "The folder was touched.");
            Require(Encoding.UTF8.GetString(await Read(At("swap/target"))) == "target", "The target was changed.");
        });

        await check("files: what is done on an open file stays on it when its path becomes a link", async () =>
        {
            await files.MakeFolder(At("held"), None);
            await Write(At("held/victim"), "victim", 416);
            await using (var part = await files.Create(At("held/part"), None))
            {
                Require(part.UsualMode == 420 && (await part.Look(None)).Mode == 384, $"Usual {part.UsualMode}.");
                Shell("cd held && test \"$(stat -c %a part)\" = 600 && mv part moved && ln -s victim part && touch was-private");
                await part.Write(new MemoryStream(Encoding.UTF8.GetBytes("content")), 0, new Nothing(), None);
                var item = await part.Look(None);
                await part.SetOwner(item.Owner, item.Group, None);
                await Fails(RemoteProblem.Denied, () => part.SetOwner(0, 0, None));
                await part.SetMode(511, None);
                var buffer = new byte[100];
                Require(Encoding.UTF8.GetString(buffer, 0, await part.Read(0, buffer, None)) == "content", "Not read back.");
                Require(await part.Read(0, buffer.AsMemory(0, 1), None) == 1, "Not read from the start.");
                await part.Write(new MemoryStream(Encoding.UTF8.GetBytes("O")), 1, new Nothing(), None);
                Require(Encoding.UTF8.GetString(buffer, 0, await part.Read(1, buffer, None)) == "Ontent", "Earlier content read after a write.");
                Require(await part.Read(1, buffer.AsMemory(0, 1), None) == 1 && buffer[0] == (byte)'O', "A later read reused old content.");
                Require(await part.Read(0, Memory<byte>.Empty, None) == 0 && await part.Read(7, buffer, None) == 0, "Unexpected data past the end.");
                await part.Complete(None);
            }
            await using (var reopened = await files.Reopen(At("held/moved"), None))
            {
                var buffer = new byte[7];
                Require(await reopened.Read(0, buffer.AsMemory(0, 1), None) == 1 && buffer[0] == (byte)'c', "Not read before writing.");
                await reopened.Write(new MemoryStream(Encoding.UTF8.GetBytes("oN")), 1, new Nothing(), None);
                Require(await reopened.Read(1, buffer.AsMemory(0, 1), None) == 1 && buffer[0] == (byte)'o', "Wrong byte after writing.");
                Require(await reopened.Read(2, buffer.AsMemory(0, 1), None) == 1 && buffer[0] == (byte)'N', "Read ahead survived the write.");
                await reopened.Complete(None);
            }
            Require(Encoding.UTF8.GetString(await Read(At("held/moved"))) == "coNtent", "Changed bytes were not saved.");
            Require(await files.Find(At("held/was-private"), None) is not null, "It was not private before the content.");
            Require(Encoding.UTF8.GetString(await Read(At("held/victim"))) == "victim" && (await Item(At("held/victim"))).Mode == 416, "The target was changed.");
            Require((await Item(At("held/moved"))) is { Size: 7, Mode: 511 }, "Not on the open file.");
        });

        // The files that a process of this machine, which the server is, holds open below a folder.
        string[] HeldOpen(string below) => [.. Directory.GetDirectories("/proc").SelectMany(process =>
        {
            try { return Directory.GetFiles(Path.Combine(process, "fd")).Select(link => new FileInfo(link).LinkTarget ?? "").ToArray(); }
            catch (Exception problem) when (problem is IOException or UnauthorizedAccessException) { return []; }
        }).Where(target => target.StartsWith(below + "/", StringComparison.Ordinal))];

        await check("files: a new file is private from the open on, and an empty one beside it shows the usual mode", async () =>
        {
            await files.MakeFolder(At("modes"), None);
            await files.MakeFolder(At("modes/setgid"), None);
            Shell("chmod g+s modes/setgid");
            // So far away that nothing more can reach the server for a second after it has made the file.
            await using var relay = new Relay(port, TimeSpan.FromMilliseconds(500));
            using var far = await Connect(relay.Port);
            foreach (var (place, usual) in new[] { ("modes", 420), ("modes/setgid", 420) })
            {
                var made = new List<string>();
                using var watcher = new FileSystemWatcher(At(place));
                watcher.Created += (_, what) => { lock (made) made.Add(what.Name!); };
                watcher.EnableRaisingEvents = true;
                var creating = far.Create(At($"{place}/first"), None);
                var watch = Stopwatch.StartNew();
                while (!File.Exists(At($"{place}/first")) && watch.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(1);
                var mode = OperatingSystem.IsWindows() ? 0 : (int)File.GetUnixFileMode(At($"{place}/first"));
                Require(mode == 384, $"It was made with {Convert.ToString(mode, 8)}.");
                await using (var part = await creating)
                {
                    Require(part.UsualMode == usual && (await part.Look(None)).Mode == 384, $"Usual {part.UsualMode} in {place}.");
                    Require(HeldOpen(At(place)).Contains(At($"{place}/first")), "The open file could not be observed.");
                    await part.Complete(None);
                }
                await using (var part = await far.Create(At($"{place}/second"), None))
                    Require(part.UsualMode == usual && (await part.Look(None)).Mode == 384, $"Usual {part.UsualMode} of the second in {place}.");
                await Task.Delay(500);
                lock (made) Require(made.Count(name => name.StartsWith(".fastremote-")) == 1 && made.Count == 3, string.Join(", ", made));
                Require((await files.List(At(place), None)).Items.All(item => !item.Name.StartsWith(".fastremote-")), "A probe is left.");
                Require(HeldOpen(At(place)).Length == 0, "A file was left open.");
            }
            using var strict = await SftpFiles.Open(To(port + 1), new HostKeys([]), _ => true);
            // The one that takes keys only also has another rule for new files.
            using var shared = await SftpFiles.Open(To(port + 3) with { Password = null, KeyFile = Path.Combine(folder, "user_ed25519") }, new HostKeys([]), _ => true);
            foreach (var (server, name, usual) in new[] { (strict, "strict", 384), (shared, "shared", 436) })
                await using (var part = await server.Create(At($"modes/{name}"), None))
                    Require(part.UsualMode == usual && (await part.Look(None)).Mode == 384, $"Usual {part.UsualMode} of the {name} server.");
        });

        await check("files: a cancel at any moment of making a file leaves nothing else there and no file open", async () =>
        {
            await using var relay = new Relay(port, TimeSpan.FromMilliseconds(100));
            using var slow = await Connect(relay.Port);
            var cancelled = 0;
            // The open, the mode through the handle, and the empty file beside it each take 200 ms there and back.
            for (var after = 50; after <= 1450; after += 100)
            {
                var place = At($"cancel-{after}");
                await files.MakeFolder(place, None);
                using var stop = new CancellationTokenSource(after);
                try { await (await slow.Create(RemotePath.Join(place, "new"), stop.Token)).DisposeAsync(); }
                catch (OperationCanceledException) { cancelled++; }
                // What the caller does, who knows this one name.
                if (await slow.Find(RemotePath.Join(place, "new"), None) is { } made) await slow.Delete(made, None);
                Require((await slow.List(place, None)).Items.Count == 0, $"Something is left after {after} ms.");
                await Task.Delay(300);
                Require(HeldOpen(place).Length == 0, $"A file is open after {after} ms.");
            }
            Require(cancelled >= 8 && !slow.IsLost, $"{cancelled} were cancelled.");
        });

        await check("files: many small files go up", async () =>
        {
            var names = Enumerable.Range(0, 200).Select(number => $"small-{number}").ToArray();
            foreach (var name in names) File.WriteAllText(Here(name), name);
            foreach (var delay in new[] { 0, 5 })
            {
                await files.MakeFolder(At($"small{delay}"), None);
                await using var relay = new Relay(port, TimeSpan.FromMilliseconds(delay));
                using var there = await Connect(relay.Port);
                var watch = Stopwatch.StartNew();
                AllDone(await Up(there, At($"small{delay}"), Choice.Skip, names));
                Console.WriteLine($"  200 small files up, {delay} ms each way: {200 / watch.Elapsed.TotalSeconds:F0} files/s ({watch.Elapsed.TotalSeconds:F2} s)");
            }
        });

        await check("files: a new file gets the mode of the server's own rules, 022 or 077", async () =>
        {
            File.WriteAllText(Here("ruled-022"), "x");
            File.WriteAllText(Here("ruled-077"), "x");
            AllDone(await Up(files, root, Choice.Skip, "ruled-022"));
            using var strict = await SftpFiles.Open(To(port + 1), new HostKeys([]), _ => true);
            AllDone(await Up(strict, root, Choice.Skip, "ruled-077"));
            Shell("test \"$(stat -c %a ruled-022 ruled-077 | tr '\\n' ' ')\" = '644 600 ' && touch ruled");
            Require(await files.Find(At("ruled"), None) is not null, "The modes are not 644 and 600.");
        });

        await check("files: an unfinished file that becomes a link while it is sent changes nothing it leads to", async () =>
        {
            await files.MakeFolder(At("raced"), None);
            await Write(At("raced/victim"), "victim", 416);
            Random(Here("raced-up"), 20 << 20);
            await using var relay = new Relay(port, TimeSpan.FromMilliseconds(5));
            using var slow = await Connect(relay.Port);
            var transfer = new Transfer(await TransferPlan.Upload(slow, [Here("raced-up")], At("raced"), None));
            var running = transfer.Run(slow, None);
            while (transfer.DoneBytes < 1 << 20 && !running.IsCompleted) await Task.Delay(5);
            Shell("cd raced && ln -sfn victim .raced-up.*.part");
            Require(!running.IsCompleted, "It had ended before the swap.");
            await running.WaitAsync(TimeSpan.FromSeconds(60));
            Require(transfer.Files[0].Status is { State: FileState.Failed, Note: "傳輸期間檔案被改過" }, $"{transfer.Files[0].Status}");
            Require(Encoding.UTF8.GetString(await Read(At("raced/victim"))) == "victim" && (await Item(At("raced/victim"))).Mode == 416, "The target was changed.");
            Require((await files.List(At("raced"), None)).Items.Single().Name == "victim", "Something is left.");
        });

        await check("files: a new file must not exist, renaming never replaces, replacing does in one step", async () =>
        {
            await Write(At("one"), "one", 384);
            await Write(At("two"), "two");
            Require((await Item(At("one"))).Mode == 384, "The mode.");
            await Fails(RemoteProblem.Exists, async () => await (await files.Create(At("one"), None)).DisposeAsync());
            await Fails(RemoteProblem.Exists, () => files.MoveNew(At("two"), At("one"), None));
            await Fails(RemoteProblem.Exists, async () => await files.Rename(await Item(At("two")), "one", None));
            Require(Encoding.UTF8.GetString(await Read(At("one"))) == "one", "It was replaced.");
            // Also when the server alone has to refuse.
            Shell("touch there");
            using var bare = new Renci.SshNet.SftpClient("127.0.0.1", port, user, Encoding.UTF8.GetString(password));
            bare.Connect();
            try
            {
                bare.RenameFile(At("two"), At("there"));
                throw new InvalidOperationException("The server replaced a file on a plain rename.");
            }
            catch (Renci.SshNet.Common.SshException) { }
            await files.Replace(At("two"), At("one"), None);
            Require(Encoding.UTF8.GetString(await Read(At("one"))) == "two" && await files.Find(At("two"), None) is null, "Not replaced.");
            var item = await Item(At("one"));
            await using (var open = await files.Reopen(At("one"), None))
            {
                await open.SetOwner(item.Owner, item.Group, None);
                await Fails(RemoteProblem.Denied, () => open.SetOwner(0, 0, None));
            }
            Require(!await files.IsFull(root, None), "The disk is said to be full.");
        });

        await check("files: a name that is not UTF-8 is marked and nothing is done with it", async () =>
        {
            await files.MakeFolder(At("bytes"), None);
            Shell("cd bytes && touch \"$(printf 'x\\377')\"");
            var item = (await files.List(At("bytes"), None)).Items.Single();
            Require(!item.IsUsable, "It is said to be usable.");
            await Fails(RemoteProblem.Other, () => files.Delete(item, None));
            await Fails(RemoteProblem.Other, async () => (await files.OpenRead(item.Path, None)).Dispose());
            var plan = await TransferPlan.Download(files, [await Item(At("bytes"))], local, None);
            Require(plan.Files.Count == 0 && plan.LeftOut.Count == 1, "It would be downloaded.");
        });

        Directory.CreateDirectory(Here("tree/深"));
        File.WriteAllBytes(Here("tree/zero"), []);
        File.WriteAllBytes(Here("tree/one"), [42]);
        Random(Here("tree/深/twenty"), 20 << 20);

        await check("files: a tree goes up and comes down as it was", async () =>
        {
            AllDone(await Up(files, root, Choice.Skip, "tree"));
            var back = Directory.CreateDirectory(Here("back")).FullName;
            AllDone(await Down(files, back, At("tree")));
            foreach (var name in new[] { "tree/zero", "tree/one", "tree/深/twenty" })
                Require(Hash(Path.Combine(back, name)).SequenceEqual(Hash(Here(name))), $"{name} differs.");
            Require(Directory.GetFiles(back, "*.part", SearchOption.AllDirectories).Length == 0, "A part is left.");
            Require((await files.List(At("tree"), None)).Items.Count == 3, "A part is left there.");
        });

        await check("files: replacing keeps the mode 0600", async () =>
        {
            File.WriteAllText(Here("private"), "first");
            AllDone(await Up(files, root, Choice.Skip, "private"));
            await using (var open = await files.Reopen(At("private"), None)) await open.SetMode(384, None);
            File.WriteAllText(Here("private"), "second, longer");
            AllDone(await Up(files, root, Choice.Replace, "private"));
            Require((await Item(At("private"))).Mode == 384, "The mode changed.");
            Require(Encoding.UTF8.GetString(await Read(At("private"))) == "second, longer", "The content.");
        });

        foreach (var up in new[] { true, false })
            await check($"files: goes on after the connection is cut in the middle of {(up ? "an upload" : "a download")}", async () =>
            {
                var name = up ? "cut-up" : "cut-down";
                Random(Here(name), 30 << 20);
                if (!up) AllDone(await Up(files, root, Choice.Skip, name));
                var into = Directory.CreateDirectory(Here("cut")).FullName;
                await using var relay = new Relay(port, TimeSpan.Zero, up ? 10 << 20 : long.MaxValue, up ? long.MaxValue : 10 << 20);
                var cut = await Connect(relay.Port);
                var told = 0;
                cut.Lost += () => Interlocked.Increment(ref told);
                var transfer = up
                    ? new Transfer(await TransferPlan.Upload(cut, [Here(name)], root, None))
                    : new Transfer(await TransferPlan.Download(cut, [await cut.Find(At(name), None) ?? throw new InvalidOperationException()], into, None));
                await transfer.Run(cut, None).WaitAsync(TimeSpan.FromSeconds(60));
                Require(transfer.Files[0].Status.State == FileState.Interrupted, $"{transfer.Files[0].Status}");
                var had = transfer.DoneBytes;
                Require(had is > 2 << 20 and < 30 << 20, $"{had} bytes are done.");
                for (var wait = 0; told == 0 && wait < 50; wait++) await Task.Delay(100);
                Require(cut.IsLost && told == 1, $"Lost was said {told} times.");
                cut.Dispose();
                Require(await files.Find(At(name), None) is not null != up && !File.Exists(Path.Combine(into, name)), "There is a half file under the name.");

                await using var counted = new Relay(port, TimeSpan.Zero);
                using var again = await Connect(counted.Port);
                await transfer.Run(again, None);
                AllDone(transfer);
                // What was there is not sent again: only the rest, the compared end and what the protocol adds.
                Require((up ? counted.Up : counted.Down) < (30 << 20) - had + (1 << 20), $"{(up ? counted.Up : counted.Down)} bytes went again after {had}.");
                if (up) await Down(files, into, At(name));
                Require(Hash(Path.Combine(into, name)).SequenceEqual(Hash(Here(name))), "It differs.");
                Require((await files.List(root, None)).Items.All(item => !item.Name.EndsWith(".part")), "A part is left.");
            });

        await check("files: a file that cannot be read is denied, and the others arrive", async () =>
        {
            await files.MakeFolder(At("some"), None);
            foreach (var name in new[] { "a", "b", "c" }) await Write(At("some/" + name), name);
            Shell("chmod 000 some/b");
            await Fails(RemoteProblem.Denied, async () => (await files.OpenRead(At("some/b"), None)).Dispose());
            var transfer = await Down(files, Directory.CreateDirectory(Here("some-back")).FullName, At("some"));
            var states = string.Join(",", transfer.Files.OrderBy(file => file.Plan.From, StringComparer.Ordinal).Select(file => file.Status.State));
            Require(states == "Done,Failed,Done", states);
            Require(Directory.GetFiles(Here("some-back"), "*", SearchOption.AllDirectories).Length == 2, "Not two files.");
        });

        await check("files: a cancel ends a transfer, and cleaning up leaves no unfinished file", async () =>
        {
            Random(Here("cancel"), 30 << 20);
            await using var relay = new Relay(port, TimeSpan.FromMilliseconds(5));
            using var slow = await Connect(relay.Port);
            var transfer = new Transfer(await TransferPlan.Upload(slow, [Here("cancel")], root, None));
            using var stop = new CancellationTokenSource();
            var running = transfer.Run(slow, stop.Token);
            while (transfer.DoneBytes < 1 << 20 && !running.IsCompleted) await Task.Delay(10);
            stop.Cancel();
            await running.WaitAsync(TimeSpan.FromSeconds(30));
            Require(transfer.Files[0].Status.State == FileState.Interrupted, $"{transfer.Files[0].Status}");
            await transfer.Clean(files);
            Require((await files.List(root, None)).Items.All(item => !item.Name.EndsWith(".part") && item.Name != "cancel"), "Something is left.");
        });

        await check("files: opens nothing on a server whose key has changed", async () =>
        {
            var first = keys.Find("127.0.0.1", port)!;
            var before = attempts();
            try
            {
                using var other = await SftpFiles.Open(To(port + 1), new HostKeys([first with { Port = port + 1 }]), _ => throw new InvalidOperationException("Asked."));
                throw new InvalidOperationException("It connected.");
            }
            catch (SshFailure failure) { Require(failure.Problem == SshProblem.ServerChanged && !failure.SignInBegan, $"{failure.Problem}"); }
            await Task.Delay(500);
            Require(attempts() == before, "The server saw a sign-in.");
        });

        await check("files: says Gone, and Unsupported where the server cannot replace in one step", async () =>
        {
            await Fails(RemoteProblem.Gone, () => files.List(At("no-such-folder"), None));
            await Fails(RemoteProblem.Gone, async () => (await files.OpenRead(At("no-such-file"), None)).Dispose());
            await Write(At("old"), "old");
            File.WriteAllText(Here("old"), "new");
            using var lesser = await SftpFiles.Open(To(port + 1), new HostKeys([]), _ => true);
            await Write(At("new"), "new");
            await Fails(RemoteProblem.Unsupported, () => lesser.Replace(At("new"), At("old"), None));
            var transfer = await Up(lesser, root, Choice.Replace, "old");
            Require(transfer.Files[0].Status is { State: FileState.Failed, Note: "這台主機不支援安全的覆寫，原本的檔案沒有改" }, $"{transfer.Files[0].Status}");
            Require(Encoding.UTF8.GetString(await Read(At("old"))) == "old", "The old file changed.");
            Require((await files.List(root, None)).Items.All(item => !item.Name.EndsWith(".part")), "A part is left.");
        });

        foreach (var up in new[] { true, false })
            await check($"files: a cancel ends {(up ? "an upload" : "a download")} to a server that has stopped answering", async () =>
            {
                var name = up ? "stall-up" : "stall-down";
                Random(Here(name), 30 << 20);
                if (!up) AllDone(await Up(files, root, Choice.Skip, name));
                var into = Directory.CreateDirectory(Here("stall")).FullName;
                await using var relay = new Relay(port, TimeSpan.Zero, up ? 5 << 20 : long.MaxValue, up ? long.MaxValue : 5 << 20, stall: true);
                using var stalled = await Connect(relay.Port);
                var lost = 0;
                stalled.Lost += () => Interlocked.Increment(ref lost);
                var transfer = up
                    ? new Transfer(await TransferPlan.Upload(stalled, [Here(name)], root, None))
                    : new Transfer(await TransferPlan.Download(stalled, [await stalled.Find(At(name), None) ?? throw new InvalidOperationException()], into, None));
                using var stop = new CancellationTokenSource();
                var running = transfer.Run(stalled, stop.Token);
                await Task.Delay(3000);
                Require(!running.IsCompleted, $"It ended by itself: {transfer.Files[0].Status}");
                var watch = Stopwatch.StartNew();
                stop.Cancel();
                await running.WaitAsync(TimeSpan.FromSeconds(90));
                Console.WriteLine($"  ended {watch.Elapsed.TotalSeconds:F1} s after the cancel");
                Require(transfer.Files[0].Status.State == FileState.Interrupted, $"{transfer.Files[0].Status}");
                // A download notices later, when the library stops waiting for its close: reads on their way cannot be seen.
                while (Volatile.Read(ref lost) == 0 && watch.Elapsed < TimeSpan.FromSeconds(45)) await Task.Delay(100);
                Console.WriteLine($"  the connection was given up {watch.Elapsed.TotalSeconds:F1} s after the cancel");
                await Task.Delay(1000);
                Require(Volatile.Read(ref lost) == 1 && stalled.IsLost, $"Lost was raised {lost} times.");
                await transfer.Clean(files);
                Require((await files.List(root, None)).Items.All(item => !item.Name.EndsWith(".part")), "A part is left.");
                Require(Directory.GetFiles(into).Length == 0, "Something is left here.");
                if (await files.Find(At(name), None) is { } there) await files.Delete(there, None);
            });

        await check("files: a cancel of an upload over a slow line keeps the connection", async () =>
        {
            Random(Here("slow"), 8 << 20);
            await using var relay = new Relay(port, TimeSpan.Zero, upPerSecond: 300_000);
            using var slow = await Connect(relay.Port);
            var lost = 0;
            slow.Lost += () => Interlocked.Increment(ref lost);
            var transfer = new Transfer(await TransferPlan.Upload(slow, [Here("slow")], root, None));
            using var stop = new CancellationTokenSource();
            var running = transfer.Run(slow, stop.Token);
            while (relay.Up < 1 << 20 && !running.IsCompleted) await Task.Delay(100);
            var watch = Stopwatch.StartNew();
            stop.Cancel();
            await running.WaitAsync(TimeSpan.FromSeconds(90));
            Console.WriteLine($"  ended {watch.Elapsed.TotalSeconds:F1} s after the cancel");
            // Longer than a server that says nothing is waited for, or this shows nothing.
            Require(watch.Elapsed > TimeSpan.FromSeconds(5.5), $"Only {watch.Elapsed.TotalSeconds:F1} s: the line is not slow enough.");
            Require(transfer.Files[0].Status.State == FileState.Interrupted, $"{transfer.Files[0].Status}");
            await transfer.Clean(slow);
            Require(!transfer.HasUnfinished && (await slow.List(root, None)).Items.All(item => !item.Name.EndsWith(".part")), "A part is left.");
            Require(!slow.IsLost && lost == 0, "The connection is said to be lost.");
            // Closing it oneself is no loss.
            slow.Dispose();
            await Task.Delay(500);
            Require(!slow.IsLost && lost == 0, "Closing is said to be a loss.");
            await Fails(RemoteProblem.Lost, () => slow.List(root, None));
            Require(!slow.IsLost && lost == 0, "Using a closed connection reported a new loss.");
        });

        await check("files: a listing is cut at 50,000 items", async () =>
        {
            await files.MakeFolder(At("many"), None);
            Shell("cd many && seq 50100 | xargs touch");
            var list = await files.List(At("many"), None);
            Require(list.IsCut && list.Items.Count == 50_000, $"{list.Items.Count}, {list.IsCut}");
            var watch = Stopwatch.StartNew();
            Require(await files.Find(At("many/nothing"), None) is null, "Something is there.");
            Console.WriteLine($"  seeing that a name is not among 50,100 takes {watch.ElapsedMilliseconds} ms");
            Require(watch.Elapsed < TimeSpan.FromSeconds(1), "The folder is looked through.");
            Shell("rm -r many");
        });

        // Only to be seen: nothing is required of the speeds.
        await check("files: speeds", async () =>
        {
            static string Rate(long bytes, TimeSpan time) => $"{bytes / 1048576.0 / time.TotalSeconds:F1} MiB/s ({bytes / 1048576.0:F1} MiB in {time.TotalSeconds:F2} s)";
            Random(Here("speed"), 200 << 20);
            var watch = Stopwatch.StartNew();
            AllDone(await Up(files, root, Choice.Skip, "speed"));
            Console.WriteLine($"  200 MiB up: {Rate(200 << 20, watch.Elapsed)}");
            var into = Directory.CreateDirectory(Here("speed-back")).FullName;
            watch.Restart();
            AllDone(await Down(files, into, At("speed")));
            Console.WriteLine($"  200 MiB down: {Rate(200 << 20, watch.Elapsed)}");
            Require(Hash(Path.Combine(into, "speed")).SequenceEqual(Hash(Here("speed"))), "It differs.");

            Random(Here("far"), 20 << 20);
            await using var relay = new Relay(port, TimeSpan.FromMilliseconds(5));
            using var far = await Connect(relay.Port);
            watch.Restart();
            AllDone(await Up(far, root, Choice.Skip, "far"));
            Console.WriteLine($"  20 MiB up, 5 ms each way: {Rate(20 << 20, watch.Elapsed)}");
            var down = Directory.CreateDirectory(Here("far-back")).FullName;
            watch.Restart();
            AllDone(await Down(far, down, At("far")));
            Console.WriteLine($"  20 MiB down, 5 ms each way: {Rate(20 << 20, watch.Elapsed)}");

            await files.Delete(await Item(At("far")), None);
            await using var cutting = new Relay(port, TimeSpan.Zero, 2 << 20);
            var cut = await Connect(cutting.Port);
            var transfer = new Transfer(await TransferPlan.Upload(cut, [Here("far")], root, None));
            await transfer.Run(cut, None);
            cut.Dispose();
            var had = (await files.List(root, None)).Items.Single(item => item.Name.StartsWith(".far.")).Size;
            watch.Restart();
            await transfer.Run(far, None);
            AllDone(transfer);
            Console.WriteLine($"  resumed up, 5 ms each way: {Rate((20 << 20) - had, watch.Elapsed)}");
        });

        await check("files: the folder of the check is removed", async () =>
        {
            var removal = await FileWork.PrepareDelete(files, [await Item(root)], None);
            var report = await removal.Delete(None);
            Require(report.Stopped is null, report.Stopped ?? "");
            // The name that is not UTF-8 cannot be said to the server, and the folders around it are left without a line.
            Require(report.Failed.Count == 1, string.Join("; ", report.Failed));
            Shell("cd .. && rm -rf '" + root + "'");
            Require(await files.Find(root, None) is null, "It is still there.");
        });
    }

    private static void Require(bool good, string otherwise)
    {
        if (!good) throw new InvalidOperationException(otherwise);
    }

    private sealed class Nothing : IProgress<long>
    {
        public void Report(long value) { }
    }

    /// <summary>
    /// Passes a connection on, later by so much in each direction, until so many bytes have gone up or down. Then the
    /// connection is closed, or with <c>stall</c> it stays open and nothing more goes that way. With <c>upPerSecond</c> no
    /// more bytes than that are taken from the client in a second, as on a slow line.
    /// </summary>
    private sealed class Relay : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _closing = new();
        private readonly Task _passing;
        private long _up, _down;

        public Relay(int to, TimeSpan delay, long mostUp = long.MaxValue, long mostDown = long.MaxValue, bool stall = false, int upPerSecond = 0)
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _passing = Task.Run(async () =>
            {
                using var near = await _listener.AcceptTcpClientAsync(_closing.Token);
                using var far = new TcpClient();
                await far.ConnectAsync(IPAddress.Loopback, to);
                near.NoDelay = far.NoDelay = true;
                await Task.WhenAny(
                    Pass(near.GetStream(), far.GetStream(), delay, stall, count => (_up += count) <= mostUp, upPerSecond),
                    Pass(far.GetStream(), near.GetStream(), delay, stall, count => (_down += count) <= mostDown, 0));
            });
        }

        public int Port { get; }
        public long Up => Interlocked.Read(ref _up);
        public long Down => Interlocked.Read(ref _down);

        private async Task Pass(Stream from, Stream to, TimeSpan delay, bool stall, Func<int, bool> count, int perSecond)
        {
            var queue = Channel.CreateBounded<(long At, byte[] Bytes)>(4096);
            var writing = Task.Run(async () =>
            {
                await foreach (var (at, bytes) in queue.Reader.ReadAllAsync(_closing.Token))
                {
                    var wait = delay - Stopwatch.GetElapsedTime(at);
                    if (wait > TimeSpan.Zero) await Task.Delay(wait, _closing.Token);
                    await to.WriteAsync(bytes, _closing.Token);
                }
            });
            var buffer = new byte[64 * 1024];
            while (await from.ReadAsync(buffer, _closing.Token) is > 0 and var read && count(read))
            {
                await queue.Writer.WriteAsync((Stopwatch.GetTimestamp(), buffer[..read]), _closing.Token);
                // The wait is before the next read, so that the sender is held back and not only what it sent.
                if (perSecond > 0) await Task.Delay(TimeSpan.FromSeconds((double)read / perSecond), _closing.Token);
            }
            if (stall) await Task.Delay(Timeout.Infinite, _closing.Token);
            queue.Writer.Complete();
            await writing;
        }

        public async ValueTask DisposeAsync()
        {
            _closing.Cancel();
            _listener.Stop();
            try { await _passing; }
            catch (Exception problem) when (problem is OperationCanceledException or IOException or SocketException) { }
            _closing.Dispose();
        }
    }
}

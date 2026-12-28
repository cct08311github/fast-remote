using System.Diagnostics;
using System.Text;
using FastRemote.Core;
using FastRemote.Ssh;

/// <summary>One command over an exec channel, against the real servers.</summary>
internal static class CommandChecks
{
    public static async Task Run(Func<string, Func<Task>, Task> check, string folder, int port, string user, byte[] password, Func<int> attempts, Func<int> failures)
    {
        var fingerprint = File.ReadAllText($"{folder}/fingerprint").Trim();
        var keys = new HostKeys([new HostKey("127.0.0.1", port, "ssh-ed25519", fingerprint)]);
        var to = new SshSettings { Host = "127.0.0.1", Port = port, User = user, Password = password };
        var minute = TimeSpan.FromMinutes(1);

        async Task<CommandOutput> Command(string text, TimeSpan? limit = null, CancellationToken stop = default)
        {
            using var link = await SshOneCommand.Open(to, keys);
            return await link.Run(text, limit ?? minute, stop).WaitAsync(TimeSpan.FromSeconds(90));
        }

        // A thread that was never started cannot be joined, which would take the place of why it was not.
        static void Join(Thread thread)
        {
            if ((thread.ThreadState & System.Threading.ThreadState.Unstarted) == 0) thread.Join();
        }

        static void Require(bool good, string otherwise)
        {
            if (!good) throw new InvalidOperationException(otherwise);
        }

        static string Short(CommandOutput o) => $"{o.End}, exit {o.Exit}, signal {o.Signal}, {o.Output.Length} and {o.Error.Length} characters: {o.Output[..Math.Min(200, o.Output.Length)]} {o.Error[..Math.Min(200, o.Error.Length)]}";

        await check("command: exit code 0 and 3, output and error output apart, lines and Chinese text as typed", async () =>
        {
            var good = await Command("echo 主機\necho 第二行 \"$((40+2))\"");
            Require(good is { End: CommandEnd.Finished, Exit: 0, Output: "主機\n第二行 42\n", Error: "" }, Short(good));
            var bad = await Command("echo to-output; echo 錯誤 >&2; exit 3");
            Require(bad is { End: CommandEnd.Finished, Exit: 3, Output: "to-output\n", Error: "錯誤\n" }, Short(bad));
            var nothing = await Command("true");
            Require(nothing is { End: CommandEnd.Finished, Exit: 0, Output: "", Error: "" }, Short(nothing));
            var broken = await Command("printf 'a\\377b'");
            Require(broken.Output == "a\ufffdb", Short(broken));
        });

        await check("command: a signal is reported", async () =>
        {
            var killed = await Command("kill -KILL $$");
            Require(killed is { End: CommandEnd.Finished, Exit: null, Signal: "KILL" }, Short(killed));
        });

        await check("command: standard input is empty and closed", async () =>
        {
            var clock = Stopwatch.StartNew();
            var read = await Command("cat; read x || echo ended; echo done", TimeSpan.FromSeconds(20));
            Require(read is { End: CommandEnd.Finished, Exit: 0, Output: "ended\ndone\n" }, Short(read));
            Require(clock.Elapsed < TimeSpan.FromSeconds(10), "It waited.");
        });

        await check("command: there is no pseudo terminal and no forwarded agent", async () =>
        {
            var seen = await Command("tty; echo \"agent=${SSH_AUTH_SOCK-none}\"; echo \"tty=${SSH_TTY-none}\"");
            Require(seen.Output == "not a tty\nagent=none\ntty=none\n", Short(seen));
        });

        foreach (var (name, text) in new[] { ("output", "yes"), ("error output", "yes >&2"), ("both", "yes & yes >&2") })
            await check($"command: output without end is cut at 1 MB and memory stays low, {name}", async () =>
            {
                using var link = await SshOneCommand.Open(to, keys);
                GC.Collect();
                var before = GC.GetTotalMemory(forceFullCollection: true);
                var peak = before;
                using var done = new CancellationTokenSource();
                var watch = new Thread(() =>
                {
                    while (!done.IsCancellationRequested)
                    {
                        peak = Math.Max(peak, GC.GetTotalMemory(false));
                        Thread.Sleep(2);
                    }
                }) { IsBackground = true };
                var clock = Stopwatch.StartNew();
                CommandOutput flood;
                try
                {
                    watch.Start();
                    flood = await link.Run(text, minute, default).WaitAsync(TimeSpan.FromSeconds(60));
                }
                finally
                {
                    done.Cancel();
                    Join(watch);
                }
                var kept = Encoding.UTF8.GetByteCount(flood.Output) + Encoding.UTF8.GetByteCount(flood.Error);
                Console.WriteLine($"  {kept} bytes kept in {clock.Elapsed.TotalMilliseconds:0} ms, managed memory {before / 1024 / 1024} MB before and {peak / 1024 / 1024} MB at most");
                Require(flood.End == CommandEnd.TooLong && kept == SshOneCommand.MostKept, $"{kept}, {flood.End}");
                Require(peak - before < 64 * 1024 * 1024, $"{(peak - before) / 1024 / 1024} MB were taken.");
            });

        await check("command: eight floods at once on a busy processor stay within their limits", async () =>
        {
            var links = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => SshOneCommand.Open(to, keys)));
            GC.Collect();
            var before = GC.GetTotalMemory(forceFullCollection: true);
            var peak = before;
            using var done = new CancellationTokenSource();
            var watch = new Thread(() =>
            {
                while (!done.IsCancellationRequested)
                {
                    peak = Math.Max(peak, GC.GetTotalMemory(false));
                    Thread.Sleep(2);
                }
            });
            // Threads that only burn time, so that the readers have to fight for theirs.
            var busy = Enumerable.Range(0, Environment.ProcessorCount * 2).Select(_ => new Thread(() => { while (!done.IsCancellationRequested) { } })).ToArray();
            CommandOutput[] floods;
            try
            {
                watch.Start();
                foreach (var thread in busy) thread.Start();
                floods = await Task.WhenAll(links.Select(link => link.Run("yes & yes >&2", minute, default))).WaitAsync(TimeSpan.FromSeconds(80));
            }
            finally
            {
                done.Cancel();
                Join(watch);
                foreach (var thread in busy) Join(thread);
                foreach (var link in links) link.Dispose();
            }
            Console.WriteLine($"  managed memory {before / 1024 / 1024} MB before and {peak / 1024 / 1024} MB at most");
            Require(floods.All(f => f.End == CommandEnd.TooLong), string.Join(", ", floods.Select(f => f.End)));
            Require(peak - before < 256 * 1024 * 1024, $"{(peak - before) / 1024 / 1024} MB were taken.");
        });

        await check("command: what eight floods hold at once is little more than what is kept of them", async () =>
        {
            var links = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => SshOneCommand.Open(to, keys)));
            var before = GC.GetTotalMemory(forceFullCollection: true);
            var (peak, live) = (before, before);
            using var done = new CancellationTokenSource();
            var watch = new Thread(() =>
            {
                while (!done.IsCancellationRequested)
                {
                    peak = Math.Max(peak, GC.GetTotalMemory(false));
                    // Without what is only waiting to be collected.
                    live = Math.Max(live, GC.GetTotalMemory(forceFullCollection: true));
                    Thread.Sleep(2);
                }
            });
            CommandOutput[] floods;
            try
            {
                watch.Start();
                floods = await Task.WhenAll(links.Select(link => link.Run("yes & yes >&2", minute, default))).WaitAsync(TimeSpan.FromSeconds(80));
            }
            finally
            {
                done.Cancel();
                Join(watch);
                foreach (var link in links) link.Dispose();
            }
            Console.WriteLine($"  held at most {(live - before) / 1024.0 / 1024:F1} MB more, {(peak - before) / 1024.0 / 1024:F1} MB with what was not yet collected");
            Require(floods.All(f => f.End == CommandEnd.TooLong && Encoding.UTF8.GetByteCount(f.Output) + Encoding.UTF8.GetByteCount(f.Error) == SshOneCommand.MostKept),
                string.Join(", ", floods.Select(f => f.End)));
            // Up to 8 MB is kept; 16 MB were measured with the buffers of the library.
            Require(live - before < 32 * 1024 * 1024, $"{(live - before) / 1024 / 1024} MB were held.");
        });

        await check("command: exactly 1 MB is not cut", async () =>
        {
            var exact = await Command($"head -c {SshOneCommand.MostKept} /dev/zero | tr '\\0' a");
            Require(exact is { End: CommandEnd.Finished, Exit: 0 } && exact.Output.Length == SshOneCommand.MostKept, $"{exact.End}, {exact.Output.Length}");
        });

        await check("command: the time limit closes the channel, and what had arrived stays", async () =>
        {
            var clock = Stopwatch.StartNew();
            var late = await Command("echo begun; sleep 30", TimeSpan.FromSeconds(2));
            Require(late is { End: CommandEnd.TimedOut, Exit: null, Output: "begun\n" }, Short(late));
            Require(clock.Elapsed < TimeSpan.FromSeconds(10), $"It took {clock.Elapsed.TotalSeconds:0} s.");
        });

        await check("command: a cancel ends the waiting", async () =>
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var clock = Stopwatch.StartNew();
            var stopped = await Command("echo begun; sleep 30", stop: stop.Token);
            Require(stopped is { End: CommandEnd.Stopped, Output: "begun\n" }, Short(stopped));
            Require(clock.Elapsed < TimeSpan.FromSeconds(10), $"It took {clock.Elapsed.TotalSeconds:0} s.");
        });

        await check("command: not run on a server whose key is not known, or has changed", async () =>
        {
            var before = attempts();
            foreach (var (known, expected) in new (HostKeys, SshProblem)[] { (new HostKeys([]), SshProblem.ServerNotAccepted), (new HostKeys([new HostKey("127.0.0.1", port, "ssh-ed25519", "another")]), SshProblem.ServerChanged) })
            {
                try
                {
                    using var link = await SshOneCommand.Open(to, known);
                    throw new InvalidOperationException("It connected.");
                }
                catch (SshFailure failure) { Require(failure.Problem == expected && !failure.SignInBegan, $"{failure.Problem}"); }
                Require(known.Find("127.0.0.1", port) is null or { Fingerprint: "another" }, "The key was accepted.");
            }
            await Task.Delay(500);
            Require(attempts() == before, "The server saw a sign-in.");
        });

        await check("command: a wrong password is one attempt", async () =>
        {
            var before = failures();
            try
            {
                using var link = await SshOneCommand.Open(to with { Password = "wrong"u8.ToArray() }, keys);
                throw new InvalidOperationException("It connected.");
            }
            catch (SshFailure failure) { Require(failure.Problem == SshProblem.WrongSignIn && failure.SignInBegan && failure.PasswordSent, $"{failure.Problem}"); }
            await Task.Delay(3000);
            Require(failures() - before == 1, $"The server counted {failures() - before} failed sign-ins.");
        });

        await check("command: a key file needs no password, and one with a passphrase is told apart", async () =>
        {
            Require(SshOneCommand.StateOfKeyFile($"{folder}/user_ed25519") == KeyFileState.Fine, "A plain key.");
            Require(SshOneCommand.StateOfKeyFile($"{folder}/user_locked") == KeyFileState.NeedsPassphrase, "A locked key.");
            Require(SshOneCommand.StateOfKeyFile($"{folder}/fingerprint") == KeyFileState.Unreadable, "Not a key.");
            using var link = await SshOneCommand.Open(to with { Password = null, KeyFile = $"{folder}/user_ed25519" }, keys);
            var done = await link.Run("echo key", minute, default);
            Require(done is { Exit: 0, Output: "key\n" }, Short(done));
        });

        await check("command: eight at a time", async () =>
        {
            var all = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Command($"sleep 1; echo {i}")));
            Require(all.Select((o, i) => o is { Exit: 0 } && o.Output == $"{i}\n").All(x => x), string.Join(", ", all.Select(Short)));
        });
    }
}

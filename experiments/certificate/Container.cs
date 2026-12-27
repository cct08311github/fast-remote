using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace CertificateTry;

/// <summary>
/// Whether a listener and a client reach each other over loopback inside one AppContainer of a plain CreateProcess, as a
/// relay in or beside the connection process would have to. Nothing of the computer's network isolation is changed.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Container
{
    // Exit codes of the child: 0 a byte came through, this plus the socket error if not. Anything else: it did not run.
    private const int Failed = 20000;
    private const string InternetClient = "S-1-15-3-1", PrivateNetwork = "S-1-15-3-3";

    /// <summary>The child: "self" both ends in one process, "listen" or "connect" one end.</summary>
    public static int Child(string what, string address, int port)
    {
        try
        {
            var end = new IPEndPoint(IPAddress.Parse(address), port);
            TcpListener? listener = null;
            if (what != "connect")
            {
                listener = new TcpListener(end);
                listener.Start();
            }
            var served = listener is null ? null : Task.Run(async () =>
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                using var accepted = await listener.AcceptTcpClientAsync(limit.Token);
                await accepted.GetStream().WriteAsync(new byte[] { 1 }, limit.Token);
            });
            if (what != "listen")
            {
                using var client = Connect(end);
                client.ReceiveTimeout = 5000;
                if (client.GetStream().ReadByte() != 1) return Failed;
            }
            served?.GetAwaiter().GetResult();
            return 0;
        }
        catch (OperationCanceledException) { return Failed + (int)SocketError.TimedOut; }
        catch (SocketException problem) { return Failed + (int)problem.SocketErrorCode; }
        catch (IOException problem) when (problem.InnerException is SocketException inner) { return Failed + (int)inner.SocketErrorCode; }
    }

    /// <summary>A refusal can be a listener that is not up yet: tried again for some 10 seconds.</summary>
    private static TcpClient Connect(IPEndPoint end)
    {
        for (var clock = Stopwatch.StartNew(); ;)
        {
            var client = new TcpClient();
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                client.ConnectAsync(end, limit.Token).AsTask().GetAwaiter().GetResult();
                return client;
            }
            catch (SocketException problem) when (problem.SocketErrorCode == SocketError.ConnectionRefused && clock.Elapsed.TotalSeconds < 10)
            {
                client.Dispose();
                Thread.Sleep(500);
            }
            catch { client.Dispose(); throw; }
        }
    }

    public static void Measure(Action<string, string> row)
    {
        var folder = AppContext.BaseDirectory.TrimEnd('\\');
        // All packaged apps may read and run the experiment's own build, on this throwaway computer.
        using (var grant = Process.Start("icacls.exe", [folder, "/grant", "*S-1-15-2-1:(OI)(CI)RX", "/T", "/Q"])) grant.WaitForExit();
        string[] names = ["fastremote.experiment.relay.a", "fastremote.experiment.relay.b"];
        var sids = names.Select(Profile).ToArray();
        try
        {
            var port = 4400;
            // Without a container, so that a failure inside one is not the test's own.
            foreach (var address in (string[])["127.0.0.1", "127.0.0.2"])
            {
                var code = Child("self", address, ++port);
                row($"control, no container, {address}", code == 0 ? Said(code) : $"NOT MEASURED: the control failed: {Said(code)}");
            }
            foreach (var (label, capabilities) in new (string, string[])[] { ("no capability", []), ("internetClient and privateNetworkClientServer", [InternetClient, PrivateNetwork]) })
            {
                foreach (var address in (string[])["127.0.0.1", "127.0.0.2"])
                {
                    port++;
                    using var one = Start(sids[0], capabilities, "self", address, port);
                    row($"one container, one process, {address}, {label}", Said(one.Wait()));
                }
                Pair("one container, two processes", sids[0], sids[0]);
                Pair("from outside to a listener in the container", sids[0], null);
                Pair("from the container to a listener outside", null, sids[0]);
                Pair("from another container", sids[0], sids[1]);

                void Pair(string name, nint? listening, nint? connecting)
                {
                    port++;
                    Task<int>? here = null;
                    using var listener = listening is { } l ? Start(l, capabilities, "listen", "127.0.0.1", port) : null;
                    if (listener is null) here = Task.Run(() => Child("listen", "127.0.0.1", port));
                    Thread.Sleep(3000);
                    var connected = connecting is { } c ? Wait(Start(c, capabilities, "connect", "127.0.0.1", port)) : Child("connect", "127.0.0.1", port);
                    var listened = listener?.Wait() ?? here!.Result;
                    row($"{name}, {label}", $"client: {Said(connected)}; listener: {Said(listened)}");
                }
            }
        }
        finally
        {
            foreach (var name in names) _ = DeleteAppContainerProfile(name);
        }

        static int Wait(Started started) { using (started) return started.Wait(); }
    }

    private static string Said(int code) => code == 0 ? "a byte came through"
        : code is >= Failed and < Failed + 20000 ? $"failed, {(SocketError)(code - Failed)}" : $"NOT MEASURED: the process ended with 0x{code:X8}";

    private static nint Profile(string name)
    {
        var result = CreateAppContainerProfile(name, name, name, 0, 0, out var sid);
        if (result == unchecked((int)0x800700B7)) result = DeriveAppContainerSidFromAppContainerName(name, out sid);
        Marshal.ThrowExceptionForHR(result);
        return sid;
    }

    private sealed class Started(nint process) : IDisposable
    {
        public int Wait()
        {
            if (WaitForSingleObject(process, 30000) != 0) return -1;
            return GetExitCodeProcess(process, out var code) ? code : -1;
        }

        // Only a process that this class started.
        public void Dispose()
        {
            if (WaitForSingleObject(process, 0) != 0) TerminateProcess(process, 1);
            CloseHandle(process);
        }
    }

    private static Started Start(nint sid, string[] capabilities, string what, string address, int port)
    {
        var pairs = Marshal.AllocHGlobal(Marshal.SizeOf<SidAndAttributes>() * Math.Max(1, capabilities.Length));
        for (var i = 0; i < capabilities.Length; i++)
        {
            if (!ConvertStringSidToSid(capabilities[i], out var capability)) throw new Win32Exception();
            Marshal.StructureToPtr(new SidAndAttributes { Sid = capability, Attributes = 4 }, pairs + i * Marshal.SizeOf<SidAndAttributes>(), false);
        }
        var security = Marshal.AllocHGlobal(Marshal.SizeOf<SecurityCapabilities>());
        Marshal.StructureToPtr(new SecurityCapabilities { AppContainerSid = sid, Capabilities = pairs, Count = capabilities.Length }, security, false);
        nint size = 0;
        InitializeProcThreadAttributeList(0, 1, 0, ref size);
        var list = Marshal.AllocHGlobal(size);
        if (!InitializeProcThreadAttributeList(list, 1, 0, ref size) || !UpdateProcThreadAttribute(list, 0, 0x00020009, security, Marshal.SizeOf<SecurityCapabilities>(), 0, 0))
            throw new Win32Exception();
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Attributes = list };
        var program = Environment.ProcessPath!;
        var line = $"\"{program}\" --loop {what} {address} {port}".ToCharArray().Append('\0').ToArray();
        // EXTENDED_STARTUPINFO_PRESENT and CREATE_NO_WINDOW.
        if (!CreateProcess(program, line, 0, 0, false, 0x00080000 | 0x08000000, 0, AppContext.BaseDirectory, ref startup, out var made)) throw new Win32Exception();
        DeleteProcThreadAttributeList(list);
        CloseHandle(made.Thread);
        return new Started(made.Process);
    }

    [StructLayout(LayoutKind.Sequential)] private struct SidAndAttributes { public nint Sid; public int Attributes; }
    [StructLayout(LayoutKind.Sequential)] private struct SecurityCapabilities { public nint AppContainerSid, Capabilities; public int Count, Reserved; }
    [StructLayout(LayoutKind.Sequential)] private struct ProcessInformation { public nint Process, Thread; public int ProcessId, ThreadId; }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, ReservedSize;
        public nint ReservedBytes, Input, Output, Error, Attributes;
    }

    [DllImport("userenv", CharSet = CharSet.Unicode)] private static extern int CreateAppContainerProfile(string name, string display, string description, nint capabilities, int count, out nint sid);
    [DllImport("userenv", CharSet = CharSet.Unicode)] private static extern int DeriveAppContainerSidFromAppContainerName(string name, out nint sid);
    [DllImport("userenv", CharSet = CharSet.Unicode)] private static extern int DeleteAppContainerProfile(string name);
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool ConvertStringSidToSid(string text, out nint sid);
    [DllImport("kernel32", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(nint list, int flags, nint attribute, nint value, nint size, nint previous, nint returned);
    [DllImport("kernel32")] private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string program, char[] line, nint process, nint thread, bool inherit, int flags, nint environment, string folder, ref StartupInfo startup, out ProcessInformation made);
    [DllImport("kernel32")] private static extern int WaitForSingleObject(nint handle, int milliseconds);
    [DllImport("kernel32")] private static extern bool GetExitCodeProcess(nint process, out int code);
    [DllImport("kernel32")] private static extern bool TerminateProcess(nint process, int code);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
}

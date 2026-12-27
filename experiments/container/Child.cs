using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using FastRemote.Rdp;
using Microsoft.Win32.SafeHandles;

namespace ContainerTry;

/// <summary>
/// A process started as the product starts a connection process: its token, pipes as its standard handles and no other
/// handle, suspended until it is in a Job. In an AppContainer it has internetClient and privateNetworkClientServer and no
/// other capability.
/// </summary>
internal sealed unsafe partial class Child : IDisposable
{
    private nint _process, _job;
    private readonly StringBuilder _errors = new();

    public Stream Input { get; private set; } = Stream.Null;
    public StreamReader Output { get; private set; } = StreamReader.Null;
    /// <summary>What the token of the process says, read while it was still suspended.</summary>
    public string Token { get; private set; } = "";
    public bool InContainer { get; private set; }
    /// <summary>In an AppContainer, at low integrity, with internetClient and privateNetworkClientServer and no other capability.</summary>
    public bool Confined { get; private set; }

    /// <param name="container">The SID of the container, or 0 for none.</param>
    /// <param name="alone">In a Job, and it may not start a process: everything but the parent of the measurements.</param>
    /// <exception cref="Win32Exception">The process was not started; the message names the call and the error.</exception>
    public static Child Start(string program, string[] arguments, nint container, ConnectionLevel level = ConnectionLevel.Low, bool alone = true)
    {
        const uint detached = 0x8, suspended = 0x4, extendedStartup = 0x00080000;
        var child = new Child();
        var ours = stackalloc nint[3];
        var theirs = stackalloc nint[3];
        new Span<nint>(ours, 3).Clear();
        new Span<nint>(theirs, 3).Clear();
        var made = default(ProcessInformation);
        nint token = 0, list = 0;
        var capabilities = stackalloc SidAndAttributes[2];
        new Span<SidAndAttributes>(capabilities, 2).Clear();
        var whole = false;
        try
        {
            token = ConnectionToken.Make(level);
            for (var i = 0; i < 3; i++)
            {
                nint read, write;
                Require(CreatePipe(&read, &write, 0, 0) != 0, "CreatePipe");
                (theirs[i], ours[i]) = i == 0 ? (read, write) : (write, read);
                Require(SetHandleInformation(theirs[i], 1, 1) != 0, "SetHandleInformation");
            }
            var count = 1 + (alone ? 1 : 0) + (container != 0 ? 1 : 0);
            nuint size = 0;
            InitializeProcThreadAttributeList(0, count, 0, &size);
            list = (nint)NativeMemory.Alloc(size);
            Require(InitializeProcThreadAttributeList(list, count, 0, &size) != 0, "InitializeProcThreadAttributeList");
            Require(UpdateProcThreadAttribute(list, 0, 0x20002, theirs, (nuint)(3 * sizeof(nint)), 0, 0) != 0, "handle list");
            var noChildren = 1u;
            if (alone) Require(UpdateProcThreadAttribute(list, 0, 0x2000E, &noChildren, sizeof(uint), 0, 0) != 0, "child process policy");
            var security = new SecurityCapabilities { Container = container, Capabilities = capabilities, Count = 2 };
            if (container != 0)
            {
                capabilities[0] = new SidAndAttributes { Sid = Sid("S-1-15-3-1"), Attributes = 4 };
                capabilities[1] = new SidAndAttributes { Sid = Sid("S-1-15-3-3"), Attributes = 4 };
                Require(UpdateProcThreadAttribute(list, 0, 0x20009, &security, (nuint)sizeof(SecurityCapabilities), 0, 0) != 0, "security capabilities");
            }
            var startup = new StartupInfoEx { Attributes = list };
            startup.Info.Size = (uint)sizeof(StartupInfoEx);
            startup.Info.Flags = 0x100;
            (startup.Info.Input, startup.Info.Output, startup.Info.Error) = (theirs[0], theirs[1], theirs[2]);
            var line = (CommandLine.For(program, arguments) + "\0").ToCharArray();
            fixed (char* application = program, commandLine = line, directory = Environment.SystemDirectory)
                Require(CreateProcessAsUserW(token, application, commandLine, 0, 0, 1, detached | suspended | extendedStartup, 0, directory, &startup, &made) != 0, "CreateProcessAsUser");
            child._process = made.Process;
            if (alone)
            {
                child._job = CreateJobObjectW(0, 0);
                Require(child._job != 0, "CreateJobObject");
                var limits = stackalloc byte[144];
                new Span<byte>(limits, 144).Clear();
                *(uint*)(limits + 16) = 0x8 | 0x2000;
                *(uint*)(limits + 40) = 1;
                Require(SetInformationJobObject(child._job, 9, limits, 144) != 0, "SetInformationJobObject");
                Require(AssignProcessToJobObject(child._job, made.Process) != 0, "AssignProcessToJobObject");
            }
            (child.Token, child.InContainer, child.Confined) = Describe(made.Process);
            Require(ResumeThread(made.Thread) != uint.MaxValue, "ResumeThread");

            child.Input = new FileStream(new SafeFileHandle(ours[0], true), FileAccess.Write, 0);
            child.Output = new StreamReader(new FileStream(new SafeFileHandle(ours[1], true), FileAccess.Read, 0), Encoding.UTF8);
            var errors = new StreamReader(new FileStream(new SafeFileHandle(ours[2], true), FileAccess.Read, 0), Encoding.UTF8);
            new Span<nint>(ours, 3).Clear();
            new Thread(() =>
            {
                try
                {
                    while (errors.ReadLine() is { } text)
                    {
                        lock (child._errors)
                        {
                            if (child._errors.Length < 600) child._errors.Append(text).Append(' ');
                        }
                    }
                }
                catch (Exception problem) when (problem is IOException or ObjectDisposedException) { }
            }) { IsBackground = true }.Start();
            whole = true;
            return child;
        }
        finally
        {
            if (made.Thread != 0) CloseHandle(made.Thread);
            if (token != 0) CloseHandle(token);
            if (list != 0)
            {
                DeleteProcThreadAttributeList(list);
                NativeMemory.Free((void*)list);
            }
            for (var i = 0; i < 2; i++)
            {
                if (capabilities[i].Sid != 0) LocalFree(capabilities[i].Sid);
            }
            for (var i = 0; i < 3; i++)
            {
                if (theirs[i] != 0) CloseHandle(theirs[i]);
                if (ours[i] != 0) CloseHandle(ours[i]);
            }
            if (!whole) child.Dispose();
        }
    }

    /// <summary>The next line of its output, or null at the end or after this many seconds.</summary>
    public string? Line(int seconds)
    {
        var line = Task.Run(Output.ReadLine);
        return line.Wait(TimeSpan.FromSeconds(seconds)) ? line.Result : null;
    }

    /// <summary>How it ended, or that it has not, with what it wrote as errors.</summary>
    public string Ending(int seconds)
    {
        var ended = WaitForSingleObject(_process, (uint)(seconds * 1000)) == 0;
        uint code = 0;
        var state = ended && GetExitCodeProcess(_process, &code) != 0 ? $"ended with 0x{code:X8}" : $"still running after {seconds} s";
        lock (_errors) return _errors.Length == 0 ? state : $"{state}, errors: {_errors.ToString().Trim()}";
    }

    public int ExitCode()
    {
        uint code = 0;
        return WaitForSingleObject(_process, 10000) == 0 && GetExitCodeProcess(_process, &code) != 0 ? (int)code : -1;
    }

    // Only the process that this class started.
    public void Dispose()
    {
        if (_process != 0)
        {
            if (WaitForSingleObject(_process, 0) != 0) TerminateProcess(_process, 1);
            WaitForSingleObject(_process, 10000);
            CloseHandle(_process);
        }
        if (_job != 0) CloseHandle(_job);
        (_process, _job) = (0, 0);
        Input.Dispose();
    }

    private static (string Said, bool InContainer, bool Confined) Describe(nint process)
    {
        const int isAppContainer = 29, capabilities = 30, integrity = 25;
        nint token;
        Require(OpenProcessToken(process, 0x8, &token) != 0, "OpenProcessToken");
        try
        {
            var data = stackalloc byte[1024];
            uint size = 0;
            uint inside = 0;
            Require(GetTokenInformation(token, isAppContainer, &inside, sizeof(uint), &size) != 0, "GetTokenInformation container");
            Require(GetTokenInformation(token, integrity, data, 1024, &size) != 0, "GetTokenInformation integrity");
            var level = Text(*(nint*)data);
            var held = new List<string>();
            if (inside != 0)
            {
                Require(GetTokenInformation(token, capabilities, data, 1024, &size) != 0, "GetTokenInformation capabilities");
                var list = (SidAndAttributes*)(data + 8);
                for (var i = 0; i < *(int*)data; i++) held.Add(Text(list[i].Sid));
            }
            var confined = inside != 0 && level == "S-1-16-4096" && held.Order(StringComparer.Ordinal).SequenceEqual(["S-1-15-3-1", "S-1-15-3-3"]);
            return ($"AppContainer: {(inside != 0 ? "yes" : "no")}, integrity {level}, capabilities [{string.Join(" ", held)}]", inside != 0, confined);
        }
        finally { CloseHandle(token); }
    }

    private static nint Sid(string text)
    {
        nint sid;
        fixed (char* from = text) Require(ConvertStringSidToSidW(from, &sid) != 0, "ConvertStringSidToSid");
        return sid;
    }

    public static string Text(nint sid)
    {
        char* text;
        Require(ConvertSidToStringSidW(sid, &text) != 0, "ConvertSidToStringSid");
        var result = new string(text);
        LocalFree((nint)text);
        return result;
    }

    private static void Require(bool done, string step)
    {
        if (done) return;
        var error = Marshal.GetLastPInvokeError();
        throw new Win32Exception(error, $"{step} failed, error {error}");
    }

    private struct SidAndAttributes { public nint Sid; public uint Attributes; }
    private struct SecurityCapabilities { public nint Container; public SidAndAttributes* Capabilities; public uint Count, Reserved; }
    private struct ProcessInformation { public nint Process, Thread; public uint ProcessId, ThreadId; }
    private struct StartupInfo
    {
        public uint Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCount, YCount, Fill, Flags;
        public ushort Show, Reserved2Size;
        public nint Reserved2, Input, Output, Error;
    }
    private struct StartupInfoEx { public StartupInfo Info; public nint Attributes; }

    [LibraryImport("kernel32", SetLastError = true)] private static partial int CreatePipe(nint* read, nint* write, nint security, uint size);
    [LibraryImport("kernel32", SetLastError = true)] private static partial int SetHandleInformation(nint handle, uint mask, uint flags);
    [LibraryImport("kernel32", SetLastError = true)] private static partial int InitializeProcThreadAttributeList(nint list, int count, uint flags, nuint* size);
    [LibraryImport("kernel32", SetLastError = true)] private static partial int UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, void* value, nuint size, nint previous, nint returned);
    [LibraryImport("kernel32")] private static partial void DeleteProcThreadAttributeList(nint list);
    [LibraryImport("advapi32", SetLastError = true)]
    private static partial int CreateProcessAsUserW(nint token, char* application, char* commandLine, nint process, nint thread, int inheritHandles, uint flags, nint environment, char* directory, StartupInfoEx* startup, ProcessInformation* information);
    [LibraryImport("kernel32", SetLastError = true)] private static partial nint CreateJobObjectW(nint security, nint name);
    [LibraryImport("kernel32", SetLastError = true)] private static partial int SetInformationJobObject(nint job, int kind, void* data, uint size);
    [LibraryImport("kernel32", SetLastError = true)] private static partial int AssignProcessToJobObject(nint job, nint process);
    [LibraryImport("kernel32", SetLastError = true)] private static partial uint ResumeThread(nint thread);
    [LibraryImport("kernel32")] private static partial int TerminateProcess(nint process, uint code);
    [LibraryImport("kernel32")] private static partial uint WaitForSingleObject(nint handle, uint milliseconds);
    [LibraryImport("kernel32")] private static partial int GetExitCodeProcess(nint process, uint* code);
    [LibraryImport("kernel32")] private static partial int CloseHandle(nint handle);
    [LibraryImport("kernel32")] private static partial nint LocalFree(nint memory);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int OpenProcessToken(nint process, uint access, nint* token);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int GetTokenInformation(nint token, int kind, void* data, uint size, uint* needed);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int ConvertStringSidToSidW(char* text, nint* sid);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int ConvertSidToStringSidW(nint sid, char** text);
}

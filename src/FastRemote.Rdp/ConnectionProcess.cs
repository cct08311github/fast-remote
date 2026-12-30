using FastRemote.Core;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FastRemote.Rdp;

/// <summary>
/// A connection process. It runs with few rights, see <see cref="ConnectionLevel"/>, gets nothing of this program but its ends of the pipes, it cannot start a process, and it is in
/// a Job of its own, which Windows ends with this program however that happens. It never runs without all of these.
/// </summary>
/// <remarks>
/// Connection processes are not kept apart from each other: they are the same person at low integrity, so one that a server
/// has taken over can open another, with its password, and windows of low processes on one desktop can send messages to each
/// other. A label of the program's own level on each new process and its first thread was tried. With it every connection
/// process ended while the control of Windows was made (0x80040200, measured on Windows Server), where the same start
/// without it had passed, so it was taken off. It would not have covered the threads that a process makes later either.
/// </remarks>
public sealed unsafe partial class ConnectionProcess : IDisposable
{
    // How long the end of a process is waited for before its container is deleted.
    private const uint EndWait = 5000;

    private readonly SafeProcessHandle _process;
    // Referenced as long as the connection lives: its record is held by an open file, which finalization would let go.
    private AppContainer? _container;

    public int Id { get; }
    /// <summary>For the Windows checks, to look at it from outside.</summary>
    internal SafeHandle Job { get; }
    internal SafeHandle Process => _process;
    public Stream Input { get; }
    public Stream Output { get; }
    /// <summary>Only when asked for, which the program does not do.</summary>
    public Stream Errors { get; }

    private ConnectionProcess(nint process, nint job, int id, nint* ours, AppContainer? container)
    {
        _container = container;
        _process = new SafeProcessHandle(process, true);
        Job = new JobHandle(job);
        Id = id;
        // Without a buffer: what goes in can be a password.
        Input = new FileStream(new SafeFileHandle(ours[0], true), FileAccess.Write, 0);
        Output = new FileStream(new SafeFileHandle(ours[1], true), FileAccess.Read, 0);
        Errors = ours[2] == 0 ? Stream.Null : new FileStream(new SafeFileHandle(ours[2], true), FileAccess.Read, 0);
    }

    /// <param name="program">The full path of the program.</param>
    /// <param name="arguments">What it is started with.</param>
    /// <param name="errors">Also a pipe for the standard error, which the Windows checks write into their log.</param>
    /// <param name="level">Low in the program. Only the checks and the self-tests, with their made-up list, ask for more.</param>
    /// <param name="container">
    /// The AppContainer to start it in, only at low integrity. Everything else is as without one. From this call on it
    /// belongs to the process, also when the start fails. The program starts each connection with one of its own, see
    /// docs/design/appcontainer.md.
    /// </param>
    /// <exception cref="ContainerException">The process is not in the container as it has to be; it was ended.</exception>
    public static ConnectionProcess Start(string program, string[] arguments, bool errors = false, ConnectionLevel level = ConnectionLevel.Low, AppContainer? container = null)
    {
        // Detached: a console program, like the probe of the checks, does not have to reach the console of this one.
        const uint detached = 0x8, suspended = 0x4, extendedStartup = 0x00080000, useStandardHandles = 0x100;
        const nuint handleList = 0x00020002, jobList = 0x0002000D, childProcessPolicy = 0x0002000E, securityCapabilities = 0x00020009;
        const uint noChildProcesses = 1, inherit = 1;
        var pipes = errors ? 3 : 2;
        var ours = stackalloc nint[3];
        var theirs = stackalloc nint[3];
        new Span<nint>(ours, 3).Clear();
        new Span<nint>(theirs, 3).Clear();
        var policy = noChildProcesses;
        nint job = 0, attributes = 0, token = 0;
        var made = default(ProcessInformation);
        var attributeCount = container is null ? 3 : 4;
        // The attribute list points to these until it is deleted.
        var capabilities = stackalloc SidAndAttributes[AppContainer.Capabilities.Length];
        new Span<SidAndAttributes>(capabilities, AppContainer.Capabilities.Length).Clear();
        var security = default(SecurityCapabilities);
        nint jobToJoin;
        try
        {
            if (container is not null && level != ConnectionLevel.Low) throw new ArgumentException("A process in a container runs at low integrity.", nameof(level));
            token = ConnectionToken.Make(level);
            jobToJoin = job = MakeJob();
            for (var i = 0; i < pipes; i++)
            {
                // Neither end is inherited as it is made. Only the process's own end is changed.
                nint read, write;
                Require(CreatePipe(&read, &write, 0, 0) != 0, "CreatePipe");
                (theirs[i], ours[i]) = i == 0 ? (read, write) : (write, read);
                Require(SetHandleInformation(theirs[i], inherit, inherit) != 0, "SetHandleInformation");
            }

            nuint size = 0;
            InitializeProcThreadAttributeList(0, attributeCount, 0, &size);
            var list = (nint)NativeMemory.Alloc(size);
            if (InitializeProcThreadAttributeList(list, attributeCount, 0, &size) == 0)
            {
                var error = Marshal.GetLastPInvokeError();
                NativeMemory.Free((void*)list);
                throw Failed("InitializeProcThreadAttributeList", error);
            }
            attributes = list;
            // PROC_THREAD_ATTRIBUTE_JOB_LIST assigns the Job as part of creation, even if the main program
            // exits while the background thread is still inside CreateProcessAsUserW. Its handle is not inherited.
            Require(UpdateProcThreadAttribute(attributes, 0, jobList, &jobToJoin, (nuint)sizeof(nint), 0, 0) != 0, "job list");
            // Only these handles go to the new process, whatever else in this one can be inherited.
            Require(UpdateProcThreadAttribute(attributes, 0, handleList, theirs, (nuint)(pipes * sizeof(nint)), 0, 0) != 0, "handle list");
            Require(UpdateProcThreadAttribute(attributes, 0, childProcessPolicy, &policy, sizeof(uint), 0, 0) != 0, "child process policy");
            if (container is not null)
            {
                for (var i = 0; i < AppContainer.Capabilities.Length; i++)
                {
                    const uint enabled = 0x4;
                    nint sid;
                    Require(ConvertStringSidToSidW(AppContainer.Capabilities[i], &sid) != 0, "ConvertStringSidToSid");
                    capabilities[i] = new SidAndAttributes { Sid = sid, Attributes = enabled };
                }
                security = new SecurityCapabilities { AppContainerSid = container.Sid, Capabilities = capabilities, CapabilityCount = (uint)AppContainer.Capabilities.Length };
                Require(UpdateProcThreadAttribute(attributes, 0, securityCapabilities, &security, (nuint)sizeof(SecurityCapabilities), 0, 0) != 0, "security capabilities");
            }

            var startup = new StartupInfoEx { Attributes = attributes };
            startup.Info.Size = (uint)sizeof(StartupInfoEx);
            startup.Info.Flags = useStandardHandles;
            (startup.Info.Input, startup.Info.Output, startup.Info.Error) = (theirs[0], theirs[1], theirs[2]);
            var line = (CommandLine.For(program, arguments) + "\0").ToCharArray();
            // Suspended, so that not one instruction of it runs outside the Job.
            fixed (char* application = program, commandLine = line, directory = Environment.SystemDirectory)
                Require(CreateProcessAsUserW(token, application, commandLine, 0, 0, 1, detached | suspended | extendedStartup, 0, directory, &startup, &made) != 0, "CreateProcessAsUser");
            int assigned;
            Require(IsProcessInJob(made.Process, job, &assigned) != 0, "IsProcessInJob");
            if (assigned == 0) throw new InvalidOperationException("連線程序不在指定的工作物件內。");
            // Before its first instruction: what it got is what was asked for.
            container?.Require(made.Process);
            Require(ResumeThread(made.Thread) != uint.MaxValue, "ResumeThread");

            var result = new ConnectionProcess(made.Process, job, (int)made.ProcessId, ours, container);
            // These belong to the result now.
            job = made.Process = 0;
            container = null;
            new Span<nint>(ours, 3).Clear();
            return result;
        }
        finally
        {
            // Still set when the start failed. Its profile is deleted only once no process is left in it.
            if (made.Process != 0) TerminateProcess(made.Process, 1);
            if (made.Thread != 0) CloseHandle(made.Thread);
            if (job != 0) CloseHandle(job);
            if (token != 0) CloseHandle(token);
            if (attributes != 0)
            {
                DeleteProcThreadAttributeList(attributes);
                NativeMemory.Free((void*)attributes);
            }
            for (var i = 0; i < 3; i++)
            {
                // The process has its own copies, and as long as this one is open the pipe does not end with the process.
                if (theirs[i] != 0) CloseHandle(theirs[i]);
                if (ours[i] != 0) CloseHandle(ours[i]);
            }
            for (var i = 0; i < AppContainer.Capabilities.Length; i++)
            {
                if (capabilities[i].Sid != 0) LocalFree(capabilities[i].Sid);
            }
            // The end of a process and the cleanup of a container take time. If this program ends first,
            // the record remains for the next start.
            if (container is not null) _ = EndContainer(made.Process, container);
            else if (made.Process != 0) CloseHandle(made.Process);
        }
    }

    // Takes over the handle of the process, 0 when none was made.
    private static Task EndContainer(nint process, AppContainer container) => Task.Run(() =>
    {
        var ended = true;
        if (process != 0)
        {
            ended = WaitForSingleObject(process, EndWait) == 0;
            CloseHandle(process);
        }
        if (ended) container.Dispose();
        else container.Keep();
    });

    private static nint MakeJob()
    {
        const int extendedLimits = 9;
        const uint activeProcesses = 0x8, endWithJob = 0x2000;
        var job = CreateJobObjectW(0, 0);
        Require(job != 0, "CreateJobObject");
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION has 144 bytes, with the flags at 16 and the number of processes at 40.
        var limits = stackalloc byte[144];
        new Span<byte>(limits, 144).Clear();
        *(uint*)(limits + 16) = activeProcesses | endWithJob;
        *(uint*)(limits + 40) = 1;
        if (SetInformationJobObject(job, extendedLimits, limits, 144) != 0) return job;
        var error = Marshal.GetLastPInvokeError();
        CloseHandle(job);
        throw Failed("SetInformationJobObject", error);
    }

    private static void Require(bool done, string step)
    {
        if (!done) throw Failed(step, Marshal.GetLastPInvokeError());
    }

    private static Win32Exception Failed(string step, int error) => new(error, $"無法啟動連線程序（{step}，錯誤 {error}）。");

    /// <summary>Ends the process and everything in its Job.</summary>
    public void Kill()
    {
        try { TerminateJobObject(Job, 1); }
        catch (ObjectDisposedException) { /* The Job is closed, which has ended it. */ }
    }

    public bool WaitForExit(int milliseconds) => WaitForSingleObject(_process, (uint)milliseconds) == 0;

    /// <summary>What the process ended with, which tells a crash from an ordinary end. Null when it cannot be told.</summary>
    public uint? ExitCode(int milliseconds)
    {
        try
        {
            uint code;
            return WaitForExit(milliseconds) && GetExitCodeProcess(_process, &code) != 0 ? code : null;
        }
        catch (ObjectDisposedException) { return null; }
    }

    /// <summary>
    /// Closes everything, which ends the process. With a container this waits for that end, a few seconds at most, and then
    /// deletes the container; one whose process did not end in that time is left for a later clean-up.
    /// </summary>
    public void Dispose()
    {
        Input.Dispose();
        Output.Dispose();
        Errors.Dispose();
        Job.Dispose();
        var container = Interlocked.Exchange(ref _container, null);
        var ended = container is not null && WaitForExit((int)EndWait);
        _process.Dispose();
        if (ended) container!.Dispose();
        else container?.Keep();
    }

    private sealed class JobHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public JobHandle(nint job) : base(true) => SetHandle(job);
        protected override bool ReleaseHandle() => CloseHandle(handle) != 0;
    }

    private struct StartupInfo
    {
        public uint Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCount, YCount, Fill, Flags;
        public ushort Show, Reserved2Size;
        public nint Reserved2, Input, Output, Error;
    }

    private struct StartupInfoEx
    {
        public StartupInfo Info;
        public nint Attributes;
    }

    private struct SidAndAttributes
    {
        public nint Sid;
        public uint Attributes;
    }

    // SECURITY_CAPABILITIES.
    private struct SecurityCapabilities
    {
        public nint AppContainerSid;
        public SidAndAttributes* Capabilities;
        public uint CapabilityCount, Reserved;
    }

    private struct ProcessInformation
    {
        public nint Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [LibraryImport("kernel32", SetLastError = true)] private static partial int CreatePipe(nint* read, nint* write, nint security, uint size);
    [LibraryImport("kernel32", SetLastError = true)] private static partial int SetHandleInformation(nint handle, uint mask, uint flags);
    [LibraryImport("kernel32", SetLastError = true)] private static partial int InitializeProcThreadAttributeList(nint list, int count, uint flags, nuint* size);
    [LibraryImport("kernel32", SetLastError = true)] private static partial int UpdateProcThreadAttribute(nint list, uint flags, nuint attribute, void* value, nuint size, nint previous, nint returned);
    [LibraryImport("kernel32")] private static partial void DeleteProcThreadAttributeList(nint list);
    [LibraryImport("advapi32", SetLastError = true)]
    private static partial int CreateProcessAsUserW(nint token, char* application, char* commandLine, nint process, nint thread, int inheritHandles, uint flags, nint environment, char* directory, StartupInfoEx* startup, ProcessInformation* information);
    [LibraryImport("kernel32", SetLastError = true)] private static partial nint CreateJobObjectW(nint security, nint name);
    [LibraryImport("kernel32", SetLastError = true)] private static partial int SetInformationJobObject(nint job, int kind, void* data, uint size);
    [LibraryImport("kernel32", SetLastError = true)] private static partial int IsProcessInJob(nint process, nint job, int* result);
    [LibraryImport("kernel32", SetLastError = true)] private static partial uint ResumeThread(nint thread);
    [LibraryImport("kernel32")] private static partial int TerminateProcess(nint process, uint code);
    [LibraryImport("kernel32")] private static partial uint WaitForSingleObject(nint handle, uint milliseconds);
    [LibraryImport("kernel32")] private static partial nint LocalFree(nint memory);
    [LibraryImport("advapi32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] private static partial int ConvertStringSidToSidW(string text, nint* sid);
    [LibraryImport("kernel32")] private static partial int TerminateJobObject(SafeHandle job, uint code);
    [LibraryImport("kernel32")] private static partial uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [LibraryImport("kernel32")] private static partial int GetExitCodeProcess(SafeProcessHandle process, uint* code);
    [LibraryImport("kernel32")] private static partial int CloseHandle(nint handle);
}

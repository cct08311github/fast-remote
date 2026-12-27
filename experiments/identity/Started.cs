using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FastRemote.Identity;

/// <summary>
/// A process with pipes as its standard handles, started as the product starts a connection process: only those handles,
/// no child processes, in a Job of its own, suspended until <see cref="Resume"/>.
/// </summary>
internal sealed unsafe class Started : IDisposable
{
    private nint _thread;
    public nint Process { get; private set; }
    public nint Job { get; private set; }
    public int Id { get; private set; }
    public int ThreadId { get; private set; }
    public Stream Input { get; private set; } = Stream.Null;
    public Stream Output { get; private set; } = Stream.Null;
    public Stream Errors { get; private set; } = Stream.Null;

    public static Started As(Identity identity, string program, params string[] arguments)
    {
        var started = new Started();
        started.Create(identity.Token, program, arguments, identity.AccessList, identity.ContainerSid, job: true, identity.Way.Windows);
        return started;
    }

    /// <summary>The parent with the rights of a normal user, from the elevated test computer.</summary>
    public static Started Parent(string program, params string[] arguments)
    {
        var started = new Started();
        started.Create(Tokens.NormalUser(), program, arguments, null, 0, job: false, windows: false);
        started.Resume();
        return started;
    }

    private void Create(nint token, string program, string[] arguments, string? accessList, nint container, bool job, bool windows)
    {
        const uint suspended = 0x4, detached = 0x8, extendedStartup = 0x00080000, unicodeEnvironment = 0x400, noWindow = 0x08000000;
        var ours = stackalloc nint[3];
        var theirs = stackalloc nint[3];
        var inherit = new Native.SecurityAttributes { Length = (uint)sizeof(Native.SecurityAttributes), Inherit = 1 };
        new Span<nint>(ours, 3).Clear();
        new Span<nint>(theirs, 3).Clear();
        var made = default(Native.ProcessInformation);
        nint list = 0;
        var whole = false;
        try
        {
            for (var i = 0; i < 3; i++)
            {
                nint read, write;
                Tokens.Win(Native.CreatePipe(&read, &write, &inherit, 0), "CreatePipe");
                (theirs[i], ours[i]) = i == 0 ? (read, write) : (write, read);
                Tokens.Win(Native.SetHandleInformation(ours[i], 1, 0), "SetHandleInformation");
            }
            // The parent has no child process policy: it has to start the others.
            var count = 1 + (job ? 1 : 0) + (container != 0 ? 1 : 0);
            nuint size = 0;
            Native.InitializeProcThreadAttributeList(0, count, 0, &size);
            list = (nint)NativeMemory.Alloc(size);
            Tokens.Win(Native.InitializeProcThreadAttributeList(list, count, 0, &size), "InitializeProcThreadAttributeList");
            var noChildren = 1u;
            Tokens.Win(Native.UpdateProcThreadAttribute(list, 0, 0x20002, theirs, (nuint)(3 * sizeof(nint)), 0, 0), "handle list");
            if (job) Tokens.Win(Native.UpdateProcThreadAttribute(list, 0, 0x2000E, &noChildren, sizeof(uint), 0, 0), "child process policy");
            // internetClient, privateNetworkClientServer and enterpriseAuthentication: what reaches a server, also with a
            // domain's account.
            var capabilities = stackalloc Native.SidAndAttributes[3];
            var security = new Native.SecurityCapabilities { Container = container, Capabilities = capabilities, Count = 3 };
            if (container != 0)
            {
                var names = new[] { "S-1-15-3-1", "S-1-15-3-3", "S-1-15-3-8" };
                for (var i = 0; i < 3; i++)
                {
                    nint sid;
                    fixed (char* name = names[i]) Tokens.Win(Native.ConvertStringSidToSidW(name, &sid), "capability SID");
                    capabilities[i] = new Native.SidAndAttributes { Sid = sid, Attributes = 4 };
                }
                Tokens.Win(Native.UpdateProcThreadAttribute(list, 0, 0x20009, &security, (nuint)sizeof(Native.SecurityCapabilities), 0, 0), "security capabilities");
            }
            var startup = new Native.StartupInfoEx { Attributes = list };
            startup.Info.Size = (uint)sizeof(Native.StartupInfoEx);
            startup.Info.Flags = 0x100;
            (startup.Info.Input, startup.Info.Output, startup.Info.Error) = (theirs[0], theirs[1], theirs[2]);
            var line = ($"\"{program}\" " + string.Join(" ", arguments.Select(a => $"\"{a}\"")) + "\0").ToCharArray();
            var attributes = new Native.SecurityAttributes { Length = (uint)sizeof(Native.SecurityAttributes), Descriptor = accessList is null ? 0 : Tokens.Descriptor(accessList) };
            var given = accessList is null ? null : &attributes;
            fixed (char* application = program, commandLine = line, directory = Environment.SystemDirectory)
            {
                var done = Native.CreateProcessAsUserW(token, application, commandLine, given, given, 1, detached | suspended | extendedStartup, 0, directory, &startup, &made);
                // The elevated parent may lack the privilege; the logon service then starts it, without the list of handles.
                if (done == 0 && !job && Marshal.GetLastPInvokeError() == 1314)
                {
                    var plain = startup.Info;
                    plain.Size = (uint)sizeof(Native.StartupInfo);
                    plain.Flags = 0x100 | 0x1;
                    var variables = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                        .OrderBy(v => (string)v.Key, StringComparer.OrdinalIgnoreCase).Select(v => $"{v.Key}={v.Value}\0");
                    fixed (char* block = (string.Concat(variables) + "\0").ToCharArray())
                        done = Native.CreateProcessWithTokenW(token, 0, application, commandLine, noWindow | unicodeEnvironment | suspended, block, directory, &plain, &made);
                }
                Tokens.Win(done, "CreateProcess");
            }
            (Process, _thread, Id, ThreadId) = (made.Process, made.Thread, (int)made.ProcessId, (int)made.ThreadId);
            for (var i = 0; i < 3; i++)
            {
                Native.CloseHandle(theirs[i]);
                theirs[i] = 0;
            }
            Input = new FileStream(new SafeFileHandle(ours[0], true), FileAccess.Write, 1);
            Output = new FileStream(new SafeFileHandle(ours[1], true), FileAccess.Read, 1);
            Errors = new FileStream(new SafeFileHandle(ours[2], true), FileAccess.Read, 1);
            new Span<nint>(ours, 3).Clear();
            if (!job)
            {
                whole = true;
                return;
            }
            Job = Native.CreateJobObjectW(0, 0);
            Tokens.Win(Job == 0 ? 0 : 1, "CreateJobObject");
            var limits = stackalloc byte[144];
            new Span<byte>(limits, 144).Clear();
            // One process, and it ends with the handle.
            *(uint*)(limits + 16) = 0x8 | 0x2000;
            *(uint*)(limits + 40) = 1;
            Tokens.Win(Native.SetInformationJobObject(Job, 9, limits, 144), "Job limits");
            // JOB_OBJECT_UILIMIT_HANDLES and GLOBALATOMS. Not the ones for the desktop and for leaving Windows: with those the
            // clipboard stopped working.
            var ui = 0x1u | 0x20u;
            if (windows) Tokens.Win(Native.SetInformationJobObject(Job, 4, &ui, sizeof(uint)), "Job limits on windows");
            Tokens.Win(Native.AssignProcessToJobObject(Job, Process), "AssignProcessToJobObject");
            whole = true;
        }
        finally
        {
            if (list != 0)
            {
                Native.DeleteProcThreadAttributeList(list);
                NativeMemory.Free((void*)list);
            }
            for (var i = 0; i < 3; i++)
            {
                if (theirs[i] != 0) Native.CloseHandle(theirs[i]);
                if (ours[i] != 0) Native.CloseHandle(ours[i]);
            }
            // A process that was made and could not be finished stays suspended otherwise.
            if (!whole) Dispose();
        }
    }

    public void Resume() => Tokens.Win(Native.ResumeThread(_thread) == uint.MaxValue ? 0 : 1, "ResumeThread");

    public string State
    {
        get
        {
            uint code = 0;
            return Native.WaitForSingleObject(Process, 0) != 0 ? "running" : Native.GetExitCodeProcess(Process, &code) != 0 ? $"ended with 0x{code:X8}" : "ended";
        }
    }

    /// <summary>The lines of one of its outputs, as they come.</summary>
    public static void Lines(Stream from, Action<string> each) => new Thread(() =>
    {
        try
        {
            using var reader = new StreamReader(from, Encoding.UTF8);
            while (reader.ReadLine() is { } line) each(line);
        }
        catch (Exception problem) when (problem is IOException or ObjectDisposedException) { }
    }) { IsBackground = true }.Start();

    public void Say(string line)
    {
        try
        {
            Input.Write(Encoding.UTF8.GetBytes(line + "\n"));
            Input.Flush();
        }
        catch (IOException) { }
    }

    /// <summary>Ends the process, also from another thread than the one that owns it.</summary>
    public void Kill()
    {
        lock (this)
        {
            if (Process != 0 && Native.WaitForSingleObject(Process, 0) != 0) Native.TerminateProcess(Process, 1);
        }
    }

    public void Dispose()
    {
        lock (this) Close();
    }

    private void Close()
    {
        if (Process != 0 && Native.WaitForSingleObject(Process, 0) != 0) Native.TerminateProcess(Process, 1);
        Input.Dispose();
        Output.Dispose();
        Errors.Dispose();
        if (_thread != 0) Native.CloseHandle(_thread);
        if (Process != 0) Native.CloseHandle(Process);
        if (Job != 0) Native.CloseHandle(Job);
        (_thread, Process, Job) = (0, 0, 0);
    }
}

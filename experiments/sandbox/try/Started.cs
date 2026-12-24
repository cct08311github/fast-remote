using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static SandboxTry.Native;

namespace SandboxTry;

/// <summary>The ways about "Don't ask me again", in the order in which they run.</summary>
internal enum Memory { LowRemember, LowAgain, MediumRemember, LowKnown, LowChanged }

/// <summary>One way of starting the connection process.</summary>
internal sealed record Way(string Name, string What)
{
    public bool Low { get; init; }
    /// <summary>The parent puts mandatory labels on its process and on the made-up folder of the program.</summary>
    public bool Labels { get; init; }
    /// <summary>The child process policy at creation.</summary>
    public bool Policy { get; init; }
    /// <summary>A job that takes one process and ends it with the parent's handle.</summary>
    public bool OneProcess { get; init; }
    /// <summary>Signs in with a wrong password, to show that the target checks it.</summary>
    public bool WrongPassword { get; init; }
    /// <summary>
    /// The button of the warning about a certificate that is not trusted, "Yes" or "No". Set only for the ways that run
    /// after that certificate was taken out of what Windows trusts.
    /// </summary>
    public string? Answer { get; init; }
    /// <summary>Its part in what the control remembers about an accepted certificate, also without trust in it.</summary>
    public Memory? Memory { get; init; }
    /// <summary>A way of the parts in which the warning about a certificate is expected.</summary>
    public bool Warns => Answer is not null || Memory is not null;

    public static readonly Way[] All =
    [
        new("none", "control: the parent's own token, the same list of handles"),
        new("low-labels-product", "low integrity, labels that refuse reading upwards, and the product's limits") { Low = true, Labels = true, Policy = true, OneProcess = true },
        new("none-wrong", "control with a wrong password: must not sign in") { WrongPassword = true },
        new("warn-medium-no", "certificate not trusted, control: the warning is refused") { Answer = "No" },
        new("warn-medium-yes", "certificate not trusted, control: the warning is accepted") { Answer = "Yes" },
        new("warn-low-no", "certificate not trusted, low integrity with labels and the product's limits: the warning is refused") { Low = true, Labels = true, Policy = true, OneProcess = true, Answer = "No" },
        new("warn-low-yes", "certificate not trusted, low integrity with labels and the product's limits: the warning is accepted") { Low = true, Labels = true, Policy = true, OneProcess = true, Answer = "Yes" },
        new("warn-low-remember", "low: check box \"Don't ask me again\", then Yes") { Low = true, Labels = true, Policy = true, OneProcess = true, Memory = SandboxTry.Memory.LowRemember },
        new("warn-low-again", "low again: is it asked again?") { Low = true, Labels = true, Policy = true, OneProcess = true, Memory = SandboxTry.Memory.LowAgain },
        new("warn-medium-remember", "control: check box \"Don't ask me again\", then Yes") { Memory = SandboxTry.Memory.MediumRemember },
        new("warn-low-known", "low, with what is remembered then: is it asked?") { Low = true, Labels = true, Policy = true, OneProcess = true, Memory = SandboxTry.Memory.LowKnown },
        new("warn-low-changed", "low, the remembered hash changed so that it does not fit: it must ask") { Low = true, Labels = true, Policy = true, OneProcess = true, Memory = SandboxTry.Memory.LowChanged },
    ];

    public static Way Named(string name) => All.Single(w => w.Name == name);
}

/// <summary>A process that was started here, with pipes as its standard input and output.</summary>
internal sealed unsafe class Started : IDisposable
{
    private nint _process, _job;
    public int Id { get; private set; }
    public nint Handle => _process;
    public Stream Input { get; private set; } = Stream.Null;
    public Stream Output { get; private set; } = Stream.Null;
    public Stream Errors { get; private set; } = Stream.Null;

    private Started() { }

    public static Started As(Way way, string program, string[] arguments)
    {
        var token = Tokens.ForWay(way);
        try { return WithToken(token, way, program, arguments); }
        finally { CloseHandle(token); }
    }

    public static Started WithToken(nint token, Way way, string program, string[] arguments)
    {
        var result = new Started();
        var ours = stackalloc nint[3];
        var theirs = stackalloc nint[3];
        Pipes(ours, theirs);

        var count = way.Policy ? 2 : 1;
        var job = way.OneProcess;
        nuint size = 0;
        InitializeProcThreadAttributeList(0, count, 0, &size);
        var list = (nint)NativeMemory.Alloc(size);
        // PROCESS_CREATION_CHILD_PROCESS_RESTRICTED
        var noChildren = 1u;
        try
        {
            Tokens.Win(InitializeProcThreadAttributeList(list, count, 0, &size), "InitializeProcThreadAttributeList");
            // Only these three handles go to the new process.
            Tokens.Win(UpdateProcThreadAttribute(list, 0, 0x20002, theirs, (nuint)(3 * sizeof(nint)), 0, 0), "UpdateProcThreadAttribute handles");
            // PROC_THREAD_ATTRIBUTE_CHILD_PROCESS_POLICY
            if (way.Policy) Tokens.Win(UpdateProcThreadAttribute(list, 0, 0x2000E, &noChildren, sizeof(uint), 0, 0), "UpdateProcThreadAttribute child process policy");

            var startup = new StartupInfoEx { Attributes = list };
            startup.Info.Size = (uint)sizeof(StartupInfoEx);
            startup.Info.Flags = 0x100;
            (startup.Info.Input, startup.Info.Output, startup.Info.Error) = (theirs[0], theirs[1], theirs[2]);
            var line = Line(program, arguments);
            ProcessInformation made;
            fixed (char* application = program, commandLine = line, directory = Environment.SystemDirectory)
                Tokens.Win(CreateProcessAsUserW(token, application, commandLine, 0, 0, 1, Detached | ExtendedStartup | (job ? Suspended : 0), 0, directory, &startup, &made), "CreateProcessAsUserW");
            (result._process, result.Id) = (made.Process, (int)made.ProcessId);
            if (job)
            {
                result._job = Job(made.Process);
                Tokens.Win(ResumeThread(made.Thread) == uint.MaxValue ? 0 : 1, "ResumeThread");
            }
            CloseHandle(made.Thread);
        }
        finally
        {
            DeleteProcThreadAttributeList(list);
            NativeMemory.Free((void*)list);
            for (var i = 0; i < 3; i++) CloseHandle(theirs[i]);
        }
        result.Open(ours);
        return result;
    }

    // One process, ends when the parent's handle closes, as the product sets it.
    private static nint Job(nint process)
    {
        var job = CreateJobObjectW(0, 0);
        Tokens.Win(job == 0 ? 0 : 1, "CreateJobObjectW");
        // JOB_OBJECT_LIMIT_ACTIVE_PROCESS and JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        var limits = new JobLimits { Flags = 0x8 | 0x2000, ActiveProcesses = 1 };
        Tokens.Win(SetInformationJobObject(job, 9, &limits, (uint)sizeof(JobLimits)), "SetInformationJobObject limits");
        Tokens.Win(AssignProcessToJobObject(job, process), "AssignProcessToJobObject");
        Console.WriteLine("    = job: assigned, one process, ends with the handle");
        return job;
    }

    /// <summary>
    /// The first step only, from the elevated test computer to a parent with the rights of a normal user. The ways never
    /// use the second function: it needs a privilege that the product does not have.
    /// </summary>
    public static Started Parent(string program, string[] arguments)
    {
        const int notHeld = 1314;
        var token = Tokens.NormalUser();
        try
        {
            try
            {
                var made = WithToken(token, new Way("parent", "normal user"), program, arguments);
                Console.WriteLine("parent started with CreateProcessAsUserW");
                return made;
            }
            catch (Win32Exception problem) when (problem.NativeErrorCode == notHeld)
            {
                var made = WithTokenService(token, program, arguments);
                Console.WriteLine($"parent started with CreateProcessWithTokenW, after CreateProcessAsUserW gave {notHeld}");
                return made;
            }
        }
        finally { CloseHandle(token); }
    }

    // Through the secondary logon service: no list of handles, and the environment has to be given.
    private static Started WithTokenService(nint token, string program, string[] arguments)
    {
        const uint noWindow = 0x08000000, unicodeEnvironment = 0x400;
        var result = new Started();
        var ours = stackalloc nint[3];
        var theirs = stackalloc nint[3];
        Pipes(ours, theirs);
        try
        {
            var startup = new StartupInfo { Size = (uint)sizeof(StartupInfo), Flags = 0x100 | 0x1, Input = theirs[0], Output = theirs[1], Error = theirs[2] };
            var line = Line(program, arguments);
            var variables = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .OrderBy(v => (string)v.Key, StringComparer.OrdinalIgnoreCase).Select(v => $"{v.Key}={v.Value}\0");
            var environment = (string.Concat(variables) + "\0").ToCharArray();
            ProcessInformation made;
            fixed (char* application = program, commandLine = line, block = environment, directory = Environment.SystemDirectory)
                Tokens.Win(CreateProcessWithTokenW(token, 0, application, commandLine, noWindow | unicodeEnvironment, block, directory, &startup, &made), "CreateProcessWithTokenW");
            CloseHandle(made.Thread);
            (result._process, result.Id) = (made.Process, (int)made.ProcessId);
        }
        finally
        {
            for (var i = 0; i < 3; i++) CloseHandle(theirs[i]);
        }
        result.Open(ours);
        return result;
    }

    private static void Pipes(nint* ours, nint* theirs)
    {
        var security = new SecurityAttributes { Length = (uint)sizeof(SecurityAttributes), Inherit = 1 };
        for (var i = 0; i < 3; i++)
        {
            nint read, write;
            Tokens.Win(CreatePipe(&read, &write, &security, 0), "CreatePipe");
            (theirs[i], ours[i]) = i == 0 ? (read, write) : (write, read);
            Tokens.Win(SetHandleInformation(ours[i], 1, 0), "SetHandleInformation");
        }
    }

    private void Open(nint* ours)
    {
        Input = new FileStream(new SafeFileHandle(ours[0], true), FileAccess.Write, 1);
        Output = new FileStream(new SafeFileHandle(ours[1], true), FileAccess.Read, 1);
        Errors = new FileStream(new SafeFileHandle(ours[2], true), FileAccess.Read, 1);
    }

    private static char[] Line(string program, string[] arguments) => ($"\"{program}\" " + string.Join(" ", arguments.Select(a => $"\"{a}\"")) + "\0").ToCharArray();

    public bool HasExited => WaitForExit(0);
    public bool WaitForExit(int milliseconds) => WaitForSingleObject(_process, (uint)milliseconds) == 0;

    public string ExitCode
    {
        get
        {
            uint code = 0;
            return GetExitCodeProcess(_process, &code) != 0 ? $"0x{code:X8}" : "unknown";
        }
    }

    public void Kill() => TerminateProcess(_process, 1);

    public void Dispose()
    {
        if (!WaitForExit(0)) Kill();
        Input.Dispose();
        Output.Dispose();
        Errors.Dispose();
        CloseHandle(_process);
        if (_job != 0) CloseHandle(_job);
        (_process, _job) = (0, 0);
    }
}

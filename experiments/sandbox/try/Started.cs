using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static SandboxTry.Native;

namespace SandboxTry;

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
    /// <summary>Limits of a job on the user interface, or 0.</summary>
    public uint Ui { get; init; }
    /// <summary>Signs in with a wrong password, to show that the target checks it.</summary>
    public bool WrongPassword { get; init; }
    /// <summary>The process cannot make a child of the parent's window, so the parent moves its window in.</summary>
    public bool MoveIn => Low;

    public static readonly Way[] All =
    [
        new("none", "control: the parent's own token, the same list of handles"),
        new("low", "low integrity") { Low = true },
        new("low-labels", "low integrity, and labels that refuse reading upwards on the made-up data and the parent") { Low = true, Labels = true },
        // What the product does now, then each part of it, and limits on the user interface one at a time.
        new("product", "as the product: child process policy, a job for one process that ends with the handle, no UI limits") { Policy = true, OneProcess = true },
        new("only-policy", "only the child process policy") { Policy = true },
        new("only-limit", "only the job for one process") { OneProcess = true },
        new("ui-80", "only a job with the UI limit on ending Windows (0x80)") { Ui = 0x80 },
        new("ui-40", "only a job with the UI limit on desktops (0x40)") { Ui = 0x40 },
        new("ui-10", "only a job with the UI limit on display settings (0x10)") { Ui = 0x10 },
        new("ui-08", "only a job with the UI limit on system parameters (0x8)") { Ui = 0x8 },
        new("low-labels-product", "low-labels with the product's limits") { Low = true, Labels = true, Policy = true, OneProcess = true },
        new("none-wrong", "control with a wrong password: must not sign in") { WrongPassword = true },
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
        var job = way.OneProcess || way.Ui != 0;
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
                result._job = Job(way, made.Process);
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

    private static nint Job(Way way, nint process)
    {
        var job = CreateJobObjectW(0, 0);
        Tokens.Win(job == 0 ? 0 : 1, "CreateJobObjectW");
        if (way.OneProcess)
        {
            // JOB_OBJECT_LIMIT_ACTIVE_PROCESS and JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE, as the product sets them.
            var limits = new JobLimits { Flags = 0x8 | 0x2000, ActiveProcesses = 1 };
            Tokens.Win(SetInformationJobObject(job, 9, &limits, (uint)sizeof(JobLimits)), "SetInformationJobObject limits");
        }
        var ui = way.Ui;
        if (ui != 0) Tokens.Win(SetInformationJobObject(job, 4, &ui, sizeof(uint)), "SetInformationJobObject user interface");
        Tokens.Win(AssignProcessToJobObject(job, process), "AssignProcessToJobObject");
        Console.WriteLine($"    = job: assigned, one process {way.OneProcess}, user interface limits 0x{ui:X}");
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

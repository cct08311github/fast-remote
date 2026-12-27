using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using FastRemote.Rdp;

namespace FastRemote.WindowsCheck;

/// <summary>
/// The published program started as itself, not as a connection process: <see cref="ConnectionProcess.Start"/> would put a
/// label on it, and what protects it has to be what it sets itself. It has the rights of a person who is no administrator,
/// it is suspended until <see cref="Run"/>, and a Job ends it with these checks however they end.
/// </summary>
internal sealed unsafe partial class MainProgram : IDisposable
{
    // Open for as long as the program is to run: it waits for hosts on its standard input.
    private readonly AnonymousPipeServerStream _input = new(PipeDirection.Out, HandleInheritability.Inheritable);
    private readonly AnonymousPipeServerStream _output = new(PipeDirection.In, HandleInheritability.Inheritable);
    private nint _process, _thread, _job;

    public int Id { get; }

    public MainProgram(string program, params string[] arguments)
    {
        const uint suspended = 0x4, useStandardHandles = 0x100, endWithJob = 0x2000;
        const int extendedLimits = 9;
        nint token = 0;
        try
        {
            _job = CreateJobObjectW(0, 0);
            Require(_job != 0, "CreateJobObject");
            var limits = stackalloc byte[144];
            new Span<byte>(limits, 144).Clear();
            *(uint*)(limits + 16) = endWithJob;
            Require(SetInformationJobObject(_job, extendedLimits, limits, 144) != 0, "SetInformationJobObject");

            token = ConnectionToken.Make(ConnectionLevel.Medium);
            var startup = new StartupInfo { Size = (uint)sizeof(StartupInfo), Flags = useStandardHandles };
            startup.Input = _input.ClientSafePipeHandle.DangerousGetHandle();
            startup.Output = startup.Error = _output.ClientSafePipeHandle.DangerousGetHandle();
            var made = default(ProcessInformation);
            var line = (CommandLine.For(program, arguments) + "\0").ToCharArray();
            fixed (char* application = program, commandLine = line)
                Require(CreateProcessAsUserW(token, application, commandLine, 0, 0, 1, suspended, 0, null, &startup, &made) != 0, "CreateProcessAsUser");
            (_process, _thread, Id) = (made.Process, made.Thread, (int)made.ProcessId);
            Require(AssignProcessToJobObject(_job, _process) != 0, "AssignProcessToJobObject");
            _input.DisposeLocalCopyOfClientHandle();
            _output.DisposeLocalCopyOfClientHandle();
        }
        catch
        {
            Dispose();
            throw;
        }
        finally
        {
            if (token != 0) CloseHandle(token);
        }
    }

    public void Run() => Require(ResumeThread(_thread) != uint.MaxValue, "ResumeThread");

    /// <summary>Its standard input, and its standard output together with its standard error.</summary>
    public Stream Input => _input;
    public Stream Output => _output;

    /// <summary>The mandatory label of the process as Windows has it now, in the form of SDDL.</summary>
    public string Label()
    {
        const uint label = 0x10;
        var data = stackalloc byte[512];
        uint needed;
        Require(GetKernelObjectSecurity(_process, label, data, 512, &needed) != 0, "GetKernelObjectSecurity");
        char* text;
        Require(ConvertSecurityDescriptorToStringSecurityDescriptorW(data, 1, label, &text, 0) != 0, "ConvertSecurityDescriptorToString");
        var result = new string(text);
        LocalFree((nint)text);
        return result;
    }

    public void Dispose()
    {
        if (_process != 0) TerminateProcess(_process, 1);
        foreach (var handle in new[] { _thread, _process, _job })
            if (handle != 0) CloseHandle(handle);
        (_thread, _process, _job) = (0, 0, 0);
        _input.Dispose();
        _output.Dispose();
    }

    private static void Require(bool done, string step)
    {
        if (!done) throw new Win32Exception(Marshal.GetLastPInvokeError(), $"The main program could not be started or looked at ({step}, error {Marshal.GetLastPInvokeError()}).");
    }

    private struct StartupInfo
    {
        public uint Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCount, YCount, Fill, Flags;
        public ushort Show, Reserved2Size;
        public nint Reserved2, Input, Output, Error;
    }

    private struct ProcessInformation
    {
        public nint Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [LibraryImport("advapi32", SetLastError = true)]
    private static partial int CreateProcessAsUserW(nint token, char* application, char* commandLine, nint process, nint thread, int inheritHandles, uint flags, nint environment, char* directory, StartupInfo* startup, ProcessInformation* information);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int GetKernelObjectSecurity(nint handle, uint information, void* descriptor, uint size, uint* needed);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int ConvertSecurityDescriptorToStringSecurityDescriptorW(void* descriptor, uint revision, uint information, char** text, nint size);
    [LibraryImport("kernel32", SetLastError = true)] private static partial nint CreateJobObjectW(nint security, nint name);
    [LibraryImport("kernel32", SetLastError = true)] private static partial int SetInformationJobObject(nint job, int kind, void* data, uint size);
    [LibraryImport("kernel32", SetLastError = true)] private static partial int AssignProcessToJobObject(nint job, nint process);
    [LibraryImport("kernel32", SetLastError = true)] private static partial uint ResumeThread(nint thread);
    [LibraryImport("kernel32")] private static partial int TerminateProcess(nint process, uint code);
    [LibraryImport("kernel32")] private static partial nint LocalFree(nint memory);
    [LibraryImport("kernel32")] private static partial int CloseHandle(nint handle);
}

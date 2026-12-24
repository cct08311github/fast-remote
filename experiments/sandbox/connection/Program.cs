using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using FastRemote.App;
using FastRemote.Core;
using FastRemote.Rdp;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]

internal static partial class Program
{
    // The same start as `FastRemote.exe --rdp-session`, without anything else of the program in the file.
    [STAThread]
    private static int Main(string[] arguments)
    {
        ProcessHardening.Apply(isConnection: true);
        var input = Console.OpenStandardInput();
        var use = arguments.Contains("--password-on-pipe") ? TakePassword(input) : null;
        return SessionHost.Run(input, Console.OpenStandardOutput(), arguments.Contains("--for-tests"), use);
    }

    // For the experiment only. The password of one connection comes as UTF-16 bytes ahead of the commands, so that it is
    // never a .NET string here, is used once and is wiped. Nothing is opened with DPAPI.
    private static unsafe Action<byte[], string, Action<nint>> TakePassword(Stream input)
    {
        Span<byte> head = stackalloc byte[4];
        input.ReadExactly(head);
        var length = BinaryPrimitives.ReadInt32LittleEndian(head);
        if (length is <= 0 or > 1024 || length % 2 != 0) throw new InvalidDataException("no password on the pipe");
        var bytes = GC.AllocateArray<byte>(length, pinned: true);
        input.ReadExactly(bytes);
        var used = false;
        return (_, _, put) =>
        {
            if (used) throw new InvalidOperationException("the password of this connection was used already");
            used = true;
            nint text = 0;
            try
            {
                fixed (byte* at = bytes) text = SysAllocStringLen((char*)at, (uint)length / 2);
                if (text == 0) throw new OutOfMemoryException();
                put(text);
            }
            finally
            {
                if (text != 0)
                {
                    CryptographicOperations.ZeroMemory(new Span<byte>((void*)text, length));
                    SysFreeString(text);
                }
                CryptographicOperations.ZeroMemory(bytes);
            }
        };
    }

    [LibraryImport("oleaut32")] private static unsafe partial nint SysAllocStringLen(char* text, uint length);
    [LibraryImport("oleaut32")] private static partial void SysFreeString(nint text);
}

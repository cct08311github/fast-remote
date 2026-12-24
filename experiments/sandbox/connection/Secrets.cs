using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace FastRemote.Rdp;

/// <summary>
/// Stands for FastRemote.Core.Secrets in this executable: the sources of the product are compiled unchanged, and a name of
/// their own namespace comes before an imported one. The password of one connection comes as UTF-16 bytes ahead of the
/// commands, is used once and is wiped. Nothing is opened with DPAPI.
/// </summary>
internal static unsafe partial class Secrets
{
    private static byte[] _password = [];

    public static void Take(Stream input)
    {
        Span<byte> head = stackalloc byte[4];
        input.ReadExactly(head);
        var length = BinaryPrimitives.ReadInt32LittleEndian(head);
        if (length is <= 0 or > 1024 || length % 2 != 0) throw new InvalidDataException("no password on the pipe");
        _password = GC.AllocateArray<byte>(length, pinned: true);
        input.ReadExactly(_password);
    }

    public static void Use(byte[] ignored, string accountId, Action<nint> use)
    {
        var bytes = _password;
        if (bytes.Length == 0) throw new InvalidOperationException("the password of this connection was used already");
        _password = [];
        nint text = 0;
        try
        {
            fixed (byte* at = bytes) text = SysAllocStringLen((char*)at, (uint)bytes.Length / 2);
            if (text == 0) throw new OutOfMemoryException();
            use(text);
        }
        finally
        {
            if (text != 0)
            {
                CryptographicOperations.ZeroMemory(new Span<byte>((void*)text, bytes.Length));
                SysFreeString(text);
            }
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    [LibraryImport("oleaut32")] private static partial nint SysAllocStringLen(char* text, uint length);
    [LibraryImport("oleaut32")] private static partial void SysFreeString(nint text);
}

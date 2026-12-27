using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace FastRemote.Core;

/// <summary>
/// Passwords, encrypted by Windows for the signed-in user (DPAPI). Each one is tied to the account it belongs to, so an
/// encrypted password that is moved to another account in the file does not open there.
/// </summary>
[SupportedOSPlatform("windows")]
public static unsafe partial class Secrets
{
    private const uint NoPrompts = 1;

    public static byte[] Protect(ReadOnlySpan<char> password, string accountId)
    {
        var plain = new byte[password.Length * 2];
        try
        {
            MemoryMarshal.AsBytes(password).CopyTo(plain);
            return Run(plain, accountId, protect: true);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    /// <summary>The password in UTF-8. Whoever asks for it wipes it after use.</summary>
    public static byte[] Open(byte[] secret, string accountId)
    {
        var plain = Run(secret, accountId, protect: false);
        try
        {
            var text = MemoryMarshal.Cast<byte, char>(plain);
            var result = new byte[Encoding.UTF8.GetByteCount(text)];
            Encoding.UTF8.GetBytes(text, result);
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    /// <summary>The password in UTF-16, as it goes to a connection process. Whoever asks for it wipes it after use.</summary>
    public static byte[] Unprotect(byte[] secret, string accountId) => Run(secret, accountId, protect: false);

    /// <summary>Encrypts something that is not a password. <paramref name="purpose"/> has to be the same to open it.</summary>
    public static byte[] ProtectBytes(byte[] data, string purpose) => Run(data, "\0" + purpose, protect: true);
    public static byte[] OpenBytes(byte[] secret, string purpose) => Run(secret, "\0" + purpose, protect: false);

    /// <summary>
    /// Hands a password in UTF-16 to <paramref name="use"/> as a BSTR. The bytes are wiped as soon as the BSTR has them, the
    /// BSTR right after use.
    /// </summary>
    public static void Use(byte[] password, Action<nint> use)
    {
        nint text = 0;
        try
        {
            fixed (byte* start = password) text = SysAllocStringLen((char*)start, (uint)password.Length / 2);
            CryptographicOperations.ZeroMemory(password);
            if (text == 0) throw new OutOfMemoryException();
            use(text);
        }
        finally
        {
            if (text != 0)
            {
                CryptographicOperations.ZeroMemory(new Span<byte>((void*)text, password.Length));
                SysFreeString(text);
            }
            CryptographicOperations.ZeroMemory(password);
        }
    }

    private static byte[] Run(byte[] input, string accountId, bool protect)
    {
        var purpose = Encoding.UTF8.GetBytes("FastRemote password\0" + accountId);
        fixed (byte* data = input)
        fixed (byte* extra = purpose)
        {
            // An empty array has no address, and Windows refuses a missing one.
            byte none = 0;
            var from = new Blob { Size = input.Length, Data = data == null ? &none : data };
            var entropy = new Blob { Size = purpose.Length, Data = extra };
            Blob to;
            var done = protect
                ? CryptProtectData(&from, null, &entropy, 0, 0, NoPrompts, &to)
                : CryptUnprotectData(&from, null, &entropy, 0, 0, NoPrompts, &to);
            if (done == 0) throw new Win32Exception();
            try
            {
                // Pinned, so that the garbage collector leaves no copy of an opened password behind.
                var result = GC.AllocateArray<byte>(to.Size, pinned: true);
                new Span<byte>(to.Data, to.Size).CopyTo(result);
                return result;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(new Span<byte>(to.Data, to.Size));
                LocalFree((nint)to.Data);
            }
        }
    }

    private struct Blob
    {
        public int Size;
        public byte* Data;
    }

    [LibraryImport("crypt32", SetLastError = true)]
    private static partial int CryptProtectData(Blob* data, char* description, Blob* entropy, nint reserved, nint prompt, uint flags, Blob* result);
    [LibraryImport("crypt32", SetLastError = true)]
    private static partial int CryptUnprotectData(Blob* data, char** description, Blob* entropy, nint reserved, nint prompt, uint flags, Blob* result);
    [LibraryImport("kernel32")] private static partial nint LocalFree(nint memory);
    [LibraryImport("oleaut32")] private static partial nint SysAllocStringLen(char* text, uint length);
    [LibraryImport("oleaut32")] private static partial void SysFreeString(nint text);
}

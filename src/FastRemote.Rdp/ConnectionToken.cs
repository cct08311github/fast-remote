using System.ComponentModel;
using System.Runtime.InteropServices;

namespace FastRemote.Rdp;

/// <summary>With which rights a connection process runs. Never with more than a user who is no administrator has.</summary>
public enum ConnectionLevel
{
    /// <summary>
    /// Low integrity, which is what the program uses. Windows then keeps the process from changing what the person owns, and
    /// from reading what carries a label against that, see <see cref="Core.Labels"/>. It is not a full sandbox: the process
    /// can still read the person's other documents, .ssh, the credential manager, the clipboard and the screen.
    /// </summary>
    Low,
    /// <summary>
    /// Only for the checks that sign in to the computer they run on: Windows does not let a process of low integrity do
    /// that. The level of the program, at most medium.
    /// </summary>
    Medium,
}

/// <summary>
/// The token of a connection process, made from the program's own, so that no privilege is needed to start a process with
/// it. It has no privilege but the one that everyone has (SeChangeNotifyPrivilege), whether the program is elevated or not.
/// A step that fails ends the start: there is no other token to fall back to.
/// </summary>
internal static unsafe partial class ConnectionToken
{
    // TOKEN_ASSIGN_PRIMARY, DUPLICATE, QUERY and ADJUST_DEFAULT (integrity, owner, default DACL).
    private const uint Access = 0x1 | 0x2 | 0x8 | 0x80;
    private const int User = 1, Owner = 4, DefaultDacl = 6, Elevation = 20, IntegrityLevel = 25;
    // CreateRestrictedToken: DISABLE_MAX_PRIVILEGE takes away every privilege but that one.
    private const uint DisableMaxPrivilege = 0x1;
    private const int LowLevel = 0x1000, MediumLevel = 0x2000;

    /// <summary>
    /// A primary token that the caller closes. Of a program that is not elevated it differs from its own only in the
    /// privileges and the integrity level.
    /// </summary>
    public static nint Make(ConnectionLevel level)
    {
        nint own = 0, token = 0;
        try
        {
            Require(OpenProcessToken(-1, Access, &own) != 0, "OpenProcessToken");
            uint elevated = 0, size = 0;
            Require(GetTokenInformation(own, Elevation, &elevated, sizeof(uint), &size) != 0, "GetTokenInformation elevation");
            if (elevated == 0) Require(CreateRestrictedToken(own, DisableMaxPrivilege, 0, null, 0, 0, 0, 0, &token) != 0, "CreateRestrictedToken");
            else token = WithoutAdministrator(own);
            // An elevated program has high integrity, which is not handed on either.
            if (level == ConnectionLevel.Low) SetIntegrity(token, "S-1-16-4096");
            else if (Integrity(own) > MediumLevel) SetIntegrity(token, "S-1-16-8192");
            var result = token;
            token = 0;
            return result;
        }
        finally
        {
            if (token != 0) CloseHandle(token);
            if (own != 0) CloseHandle(own);
        }
    }

    /// <summary>
    /// What the person has without "run as administrator": the administrators group only refuses, and no privileges but the
    /// one that everyone has. New objects then belong to the person, or the process could not open its own.
    /// </summary>
    private static nint WithoutAdministrator(nint own)
    {
        const uint limitedUser = 0x4;
        nint token = 0, administrators = 0, descriptor = 0;
        var done = false;
        try
        {
            Require(ConvertStringSidToSidW("S-1-5-32-544", &administrators) != 0, "ConvertStringSidToSid");
            var disable = new SidAndAttributes { Sid = administrators };
            Require(CreateRestrictedToken(own, DisableMaxPrivilege | limitedUser, 1, &disable, 0, 0, 0, 0, &token) != 0, "CreateRestrictedToken");

            var user = stackalloc byte[256];
            uint size = 0;
            Require(GetTokenInformation(token, User, user, 256, &size) != 0, "GetTokenInformation user");
            var sid = *(nint*)user;
            Require(SetTokenInformation(token, Owner, &sid, (uint)sizeof(nint)) != 0, "SetTokenInformation owner");

            char* text;
            Require(ConvertSidToStringSidW(sid, &text) != 0, "ConvertSidToStringSid");
            var sddl = $"D:(A;;GA;;;{new string(text)})(A;;GA;;;SY)";
            LocalFree((nint)text);
            Require(ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, &descriptor, 0) != 0, "ConvertStringSecurityDescriptor");
            nint acl;
            int present, defaulted;
            Require(GetSecurityDescriptorDacl(descriptor, &present, &acl, &defaulted) != 0, "GetSecurityDescriptorDacl");
            Require(SetTokenInformation(token, DefaultDacl, &acl, (uint)sizeof(nint)) != 0, "SetTokenInformation default DACL");
            done = true;
            return token;
        }
        finally
        {
            if (!done && token != 0) CloseHandle(token);
            if (administrators != 0) LocalFree(administrators);
            if (descriptor != 0) LocalFree(descriptor);
        }
    }

    /// <summary>The number of the integrity level of a token, the last part of its S-1-16 SID.</summary>
    private static int Integrity(nint token)
    {
        var label = stackalloc byte[256];
        uint size = 0;
        Require(GetTokenInformation(token, IntegrityLevel, label, 256, &size) != 0, "GetTokenInformation integrity");
        var sid = *(byte**)label;
        // A SID: revision, number of parts, six bytes of authority, then the parts.
        return *(int*)(sid + 8 + 4 * (sid[1] - 1));
    }

    private static void SetIntegrity(nint token, string level)
    {
        const uint integrity = 0x20;
        nint sid;
        Require(ConvertStringSidToSidW(level, &sid) != 0, "ConvertStringSidToSid");
        try
        {
            var label = new SidAndAttributes { Sid = sid, Attributes = integrity };
            Require(SetTokenInformation(token, IntegrityLevel, &label, (uint)sizeof(SidAndAttributes) + GetLengthSid(sid)) != 0, "SetTokenInformation integrity");
        }
        finally { LocalFree(sid); }
    }

    private static void Require(bool done, string step)
    {
        if (done) return;
        var error = Marshal.GetLastPInvokeError();
        throw new Win32Exception(error, $"無法以較低的權限啟動連線程序（{step}，錯誤 {error}）。");
    }

    private struct SidAndAttributes
    {
        public nint Sid;
        public uint Attributes;
    }

    [LibraryImport("advapi32", SetLastError = true)] private static partial int OpenProcessToken(nint process, uint access, nint* token);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int GetTokenInformation(nint token, int kind, void* data, uint size, uint* needed);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int SetTokenInformation(nint token, int kind, void* data, uint size);
    [LibraryImport("advapi32", SetLastError = true)]
    private static partial int CreateRestrictedToken(nint token, uint flags, uint disableCount, SidAndAttributes* disable, uint deleteCount, nint delete, uint restrictCount, nint restrict, nint* result);
    [LibraryImport("advapi32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] private static partial int ConvertStringSidToSidW(string text, nint* sid);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int ConvertSidToStringSidW(nint sid, char** text);
    [LibraryImport("advapi32")] private static partial uint GetLengthSid(nint sid);
    [LibraryImport("advapi32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, uint revision, nint* descriptor, nint size);
    [LibraryImport("advapi32", SetLastError = true)] private static partial int GetSecurityDescriptorDacl(nint descriptor, int* present, nint* acl, int* defaulted);
    [LibraryImport("kernel32")] private static partial nint LocalFree(nint memory);
    [LibraryImport("kernel32")] private static partial int CloseHandle(nint handle);
}

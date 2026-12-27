using System.ComponentModel;
using System.Runtime.InteropServices;

namespace FastRemote.Identity;

/// <summary>Tokens and access lists.</summary>
internal static unsafe class Tokens
{
    private const int User = 1, Groups = 2, Owner = 4, DefaultDacl = 6, Elevation = 20, IntegrityLevel = 25;
    private const uint DisableMaxPrivilege = 0x1, LuaToken = 0x4;

    public static void Win(int result, string what)
    {
        if (result == 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), $"{what}, error {Marshal.GetLastPInvokeError()}");
    }

    private static nint Sid(string text)
    {
        nint sid;
        fixed (char* from = text) Win(Native.ConvertStringSidToSidW(from, &sid), "ConvertStringSidToSid");
        return sid;
    }

    private static string Text(nint sid)
    {
        char* text;
        Win(Native.ConvertSidToStringSidW(sid, &text), "ConvertSidToStringSid");
        var result = new string(text);
        Native.LocalFree((nint)text);
        return result;
    }

    // The handle of the own primary token: what is restricted directly from it needs no privilege to start a process with.
    private static nint Own()
    {
        nint token;
        Win(Native.OpenProcessToken(-1, 0x1 | 0x2 | 0x8 | 0x80, &token), "OpenProcessToken");
        return token;
    }

    private static byte[] Read(nint token, int kind)
    {
        uint needed = 0;
        Native.GetTokenInformation(token, kind, null, 0, &needed);
        var data = GC.AllocateArray<byte>((int)Math.Max(needed, 4), pinned: true);
        fixed (byte* to = data) Win(Native.GetTokenInformation(token, kind, to, (uint)data.Length, &needed), $"GetTokenInformation {kind}");
        return data;
    }

    public static string UserSid()
    {
        var token = Own();
        var data = Read(token, User);
        Native.CloseHandle(token);
        fixed (byte* at = data) return Text(*(nint*)at);
    }

    private static string LogonSid(nint token)
    {
        var data = Read(token, Groups);
        fixed (byte* at = data)
        {
            var list = (Native.SidAndAttributes*)(at + 8);
            for (var i = 0; i < *(int*)at; i++)
                if ((list[i].Attributes & 0xC0000000) == 0xC0000000) return Text(list[i].Sid);
        }
        throw new InvalidOperationException("The token has no logon SID.");
    }

    public static bool IsElevated()
    {
        var token = Own();
        var data = Read(token, Elevation);
        Native.CloseHandle(token);
        return data[0] != 0;
    }

    public static void Integrity(nint token, string level)
    {
        var label = new Native.SidAndAttributes { Sid = Sid(level), Attributes = 0x20 };
        Win(Native.SetTokenInformation(token, IntegrityLevel, &label, (uint)sizeof(Native.SidAndAttributes) + Native.GetLengthSid(label.Sid)), "SetTokenInformation integrity");
    }

    /// <summary>A security descriptor from SDDL, which is never freed: the program ends soon.</summary>
    public static nint Descriptor(string sddl)
    {
        nint descriptor;
        fixed (char* from = sddl) Win(Native.ConvertStringSecurityDescriptorToSecurityDescriptorW(from, 1, &descriptor, 0), "ConvertStringSecurityDescriptor");
        return descriptor;
    }

    public static void DefaultAccess(nint token, string sddl)
    {
        nint acl;
        int present, defaulted;
        Win(Native.GetSecurityDescriptorDacl(Descriptor(sddl), &present, &acl, &defaulted), "GetSecurityDescriptorDacl");
        Win(Native.SetTokenInformation(token, DefaultDacl, &acl, (uint)sizeof(nint)), "SetTokenInformation default DACL");
    }

    /// <summary>
    /// Low integrity, no privileges, and restricting SIDs: the given one, and those without which a process does not get
    /// to run (the logon, everyone, the users, restricted code). Every access has to pass with these as well.
    /// </summary>
    public static nint Restricted(string unique)
    {
        var own = Own();
        string[] sids = [unique, LogonSid(own), "S-1-1-0", "S-1-5-32-545", "S-1-5-12"];
        var list = stackalloc Native.SidAndAttributes[sids.Length];
        for (var i = 0; i < sids.Length; i++) list[i] = new Native.SidAndAttributes { Sid = Sid(sids[i]) };
        nint token;
        Win(Native.CreateRestrictedToken(own, DisableMaxPrivilege, 0, null, 0, null, (uint)sids.Length, list, &token), "CreateRestrictedToken");
        Native.CloseHandle(own);
        Integrity(token, "S-1-16-4096");
        return token;
    }

    /// <summary>What a user who is no administrator has, for the parent: the computer of the test runs elevated.</summary>
    public static nint NormalUser()
    {
        var own = Own();
        var administrators = new Native.SidAndAttributes { Sid = Sid("S-1-5-32-544") };
        nint token;
        Win(Native.CreateRestrictedToken(own, DisableMaxPrivilege | LuaToken, 1, &administrators, 0, null, 0, null, &token), "CreateRestrictedToken LUA_TOKEN");
        Native.CloseHandle(own);
        Integrity(token, "S-1-16-8192");
        var user = Sid(UserSid());
        Win(Native.SetTokenInformation(token, Owner, &user, (uint)sizeof(nint)), "SetTokenInformation owner");
        DefaultAccess(token, $"D:(A;;GA;;;{UserSid()})(A;;GA;;;SY)");
        return token;
    }
}

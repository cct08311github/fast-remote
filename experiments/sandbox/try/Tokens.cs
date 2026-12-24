using System.ComponentModel;
using System.Runtime.InteropServices;
using static SandboxTry.Native;

namespace SandboxTry;

/// <summary>Makes the tokens for the processes, and reads back from a process what it really got.</summary>
internal static unsafe class Tokens
{
    private const uint MaximumAllowed = 0x02000000, Query = 0x8;
    private const int Elevation = 20, User = 1, Groups = 2, Privileges = 3, Owner = 4, DefaultDacl = 6, Restricted = 11, IntegrityLevel = 25;
    public const string Low = "S-1-16-4096", Medium = "S-1-16-8192";

    public static void Win(int result, string what)
    {
        if (result == 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), what);
    }

    public static nint Sid(string text)
    {
        nint sid;
        Win(ConvertStringSidToSid(text, &sid), "ConvertStringSidToSid " + text);
        return sid;
    }

    public static string SidText(nint sid)
    {
        char* text;
        Win(ConvertSidToStringSid(sid, &text), "ConvertSidToStringSid");
        var result = new string(text);
        LocalFree((nint)text);
        return result;
    }

    private static byte[] Read(nint token, int kind)
    {
        uint needed = 0;
        GetTokenInformation(token, kind, null, 0, &needed);
        var data = new byte[Math.Max(needed, 4)];
        fixed (byte* to = data) Win(GetTokenInformation(token, kind, to, (uint)data.Length, &needed), $"GetTokenInformation {kind}");
        return data;
    }

    private static nint Open(nint process, uint access)
    {
        nint token;
        Win(OpenProcessToken(process, access, &token), "OpenProcessToken");
        return token;
    }

    /// <summary>A primary token made from the own one.</summary>
    private static nint Duplicate()
    {
        var own = Open(GetCurrentProcess(), MaximumAllowed);
        nint copy;
        Win(DuplicateTokenEx(own, MaximumAllowed, 0, 2, 1, &copy), "DuplicateTokenEx");
        CloseHandle(own);
        return copy;
    }

    public static string UserSid()
    {
        var own = Open(GetCurrentProcess(), Query);
        var data = Read(own, User);
        CloseHandle(own);
        fixed (byte* at = data) return SidText(*(nint*)at);
    }

    private static void SetIntegrity(nint token, string level)
    {
        var label = new SidAndAttributes { Sid = Sid(level), Attributes = 0x20 };
        Win(SetTokenInformation(token, IntegrityLevel, &label, (uint)sizeof(SidAndAttributes) + GetLengthSid(label.Sid)), "SetTokenInformation integrity");
    }

    private static List<(string Name, long Luid)> PrivilegesOf(nint token)
    {
        var data = Read(token, Privileges);
        List<(string, long)> all = [];
        fixed (byte* at = data)
        {
            var list = (LuidAndAttributes*)(at + 4);
            var name = stackalloc char[100];
            for (var i = 0; i < *(int*)at; i++)
            {
                var luid = list[i].Luid;
                uint length = 100;
                Win(LookupPrivilegeName(0, &luid, name, &length), "LookupPrivilegeName");
                all.Add((new string(name, 0, (int)length), luid));
            }
        }
        return all;
    }

    /// <summary>
    /// The handle of the own primary token itself. CreateProcessAsUserW needs no privilege only for a plain duplicate of
    /// that token or a restricted version made directly from it, so nothing is duplicated before the one call that
    /// restricts. TOKEN_ASSIGN_PRIMARY, DUPLICATE, QUERY and ADJUST_DEFAULT (integrity, owner, default DACL); the new
    /// token has the same access.
    /// </summary>
    private static nint Own() => Open(GetCurrentProcess(), 0x1 | 0x2 | 0x8 | 0x80);

    /// <summary>
    /// What a user who is no administrator has: the group of the administrators only for refusing, the five privileges of a
    /// normal user, medium integrity, and new objects that belong to the user and not to the administrators.
    /// </summary>
    public static nint NormalUser()
    {
        const uint luaToken = 0x4;
        string[] keep = ["SeChangeNotifyPrivilege", "SeShutdownPrivilege", "SeUndockPrivilege", "SeIncreaseWorkingSetPrivilege", "SeTimeZonePrivilege"];
        var own = Own();
        var delete = PrivilegesOf(own).Where(p => !keep.Contains(p.Name)).Select(p => new LuidAndAttributes { Luid = p.Luid }).ToArray();
        var administrators = new SidAndAttributes { Sid = Sid("S-1-5-32-544") };
        nint token;
        fixed (LuidAndAttributes* removed = delete)
            Win(CreateRestrictedToken(own, luaToken, 1, &administrators, (uint)delete.Length, removed, 0, null, &token), "CreateRestrictedToken LUA_TOKEN");
        CloseHandle(own);
        SetIntegrity(token, Medium);
        var user = Sid(UserSid());
        Win(SetTokenInformation(token, Owner, &user, (uint)sizeof(nint)), "SetTokenInformation owner");
        SetDacl(token, $"D:(A;;GA;;;{UserSid()})(A;;GA;;;SY)");
        return token;
    }

    /// <summary>Elevation, integrity and privileges of this process, and why nothing should be measured under it, or null.</summary>
    public static (string Facts, string? Refusal) Standing()
    {
        var own = Open(GetCurrentProcess(), Query);
        var elevated = Read(own, Elevation)[0] != 0;
        var label = Read(own, IntegrityLevel);
        string integrity;
        fixed (byte* at = label) integrity = SidText(*(nint*)at);
        var privileges = PrivilegesOf(own).Select(p => p.Name).ToArray();
        CloseHandle(own);
        var powerful = privileges.Where(p => p is "SeAssignPrimaryTokenPrivilege" or "SeImpersonatePrivilege").ToArray();
        return ($"elevated {(elevated ? "YES" : "no")}; integrity {integrity}; privileges [{string.Join(",", privileges)}]",
            powerful.Length == 0 ? null : $"the parent holds {string.Join(" and ", powerful)}: it is not a normal user, so nothing is measured");
    }

    private static void SetDacl(nint token, string sddl)
    {
        nint descriptor, acl;
        int present, defaulted;
        Win(ConvertStringSecurityDescriptor(sddl, 1, &descriptor, 0), "ConvertStringSecurityDescriptor");
        Win(GetSecurityDescriptorDacl(descriptor, &present, &acl, &defaulted), "GetSecurityDescriptorDacl");
        Win(SetTokenInformation(token, DefaultDacl, &acl, (uint)sizeof(nint)), "SetTokenInformation default DACL");
        LocalFree(descriptor);
    }

    /// <summary>The token of one way of starting the connection process. Made from the token of the caller.</summary>
    public static nint ForWay(Way way)
    {
        var token = Duplicate();
        if (way.Low) SetIntegrity(token, Low);
        return token;
    }

    /// <summary>The SIDs of a list of the kind TOKEN_GROUPS.</summary>
    private static List<string> SidsOf(nint token, int kind)
    {
        var data = Read(token, kind);
        List<string> all = [];
        if (data.Length < 8) return all;
        fixed (byte* at = data)
        {
            var list = (SidAndAttributes*)(at + 8);
            for (var i = 0; i < *(int*)at; i++) all.Add(SidText(list[i].Sid));
        }
        return all;
    }

    /// <summary>Integrity, privileges and limits of a running process, as Windows tells them.</summary>
    public static string Describe(nint process)
    {
        try
        {
            var token = Open(process, Query);
            var label = Read(token, IntegrityLevel);
            string integrity;
            fixed (byte* at = label) integrity = SidText(*(nint*)at);
            var privileges = PrivilegesOf(token).Select(p => p.Name).ToArray();
            var administrator = "not in the token";
            var groups = Read(token, Groups);
            fixed (byte* at = groups)
            {
                var list = (SidAndAttributes*)(at + 8);
                for (var i = 0; i < *(int*)at; i++)
                    if (SidText(list[i].Sid) == "S-1-5-32-544") administrator = (list[i].Attributes & 0x10) != 0 ? "deny only" : (list[i].Attributes & 0x4) != 0 ? "ENABLED" : "disabled";
            }
            int enabled = 0, denyOnly = 0;
            fixed (byte* at = groups)
            {
                var list = (SidAndAttributes*)(at + 8);
                for (var i = 0; i < *(int*)at; i++)
                {
                    if ((list[i].Attributes & 0x4) != 0) enabled++;
                    if ((list[i].Attributes & 0x10) != 0) denyOnly++;
                }
            }
            var restricting = string.Join(",", SidsOf(token, Restricted));
            CloseHandle(token);
            int inJob;
            Win(IsProcessInJob(process, 0, &inJob), "IsProcessInJob");
            // Numbers of PROCESS_MITIGATION_POLICY. The value is the flags of its structure.
            var policies = string.Join(" ", new (string, int)[] { ("dyncode", 2), ("stricthandle", 3), ("extensionpoint", 6), ("imageload", 10) }.Select(p =>
            {
                ulong value = 0;
                return GetProcessMitigationPolicy(process, p.Item2, &value, sizeof(uint)) != 0
                    ? $"{p.Item1}=0x{value:X}" : $"{p.Item1}=error {Marshal.GetLastPInvokeError()}";
            }));
            return $"integrity {integrity}; administrators {administrator}; privileges [{string.Join(",", privileges)}]; groups enabled {enabled}, deny only {denyOnly}; restricting SIDs [{restricting}]; in a job {(inJob != 0 ? "yes" : "no")}; {policies}";
        }
        catch (Win32Exception problem) { return $"not read: {problem.Message} error {problem.NativeErrorCode}"; }
    }
}

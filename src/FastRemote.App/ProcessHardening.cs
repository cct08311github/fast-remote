using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace FastRemote.App;

/// <summary>Windows protections that are switched on before anything else happens.</summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class ProcessHardening
{
    /// <summary>Names of the protections that Windows refused. The program still runs without them.</summary>
    public static IReadOnlyList<string> Apply(bool isConnection)
    {
        const int imageLoad = 10;
        const uint applicationFolder = 0x200, system32 = 0x800, noHeap = 1;
        var refused = new List<string>();

        // Libraries come only from the program's own folder and from System32.
        if (SetDefaultDllDirectories(applicationFolder | system32) == 0) refused.Add("dll folders");
        // Not in the main process: this also stops older input methods, and then no Chinese can be typed with them.
        if (isConnection && !BlockExtensionPoints()) refused.Add("extension points");
        // No libraries from network folders or from low-trust files, and System32 wins when names match.
        if (!Set(imageLoad, 0x1 | 0x2 | 0x4)) refused.Add("image load");
        // A crash report must not carry passwords or screen contents.
        if (WerSetFlags(noHeap) != 0) refused.Add("crash report");
        return refused;
    }

    /// <summary>No old-style plug-ins from other programs inside this process.</summary>
    public static bool BlockExtensionPoints() => Set(6, 0x1);

    private static bool Set(int policy, uint flags) => SetProcessMitigationPolicy(policy, &flags, sizeof(uint)) != 0;

    [LibraryImport("kernel32")] private static partial int SetDefaultDllDirectories(uint flags);
    [LibraryImport("kernel32")] private static partial int SetProcessMitigationPolicy(int policy, void* value, nuint size);
    [LibraryImport("kernel32")] private static partial int WerSetFlags(uint flags);
}

namespace FastRemote.Core;

/// <summary>
/// What the mandatory label of a file, a folder or the process has to say, so that the connection processes, which run at
/// low integrity, cannot read or change it. The label says nothing against programs of medium integrity and above.
/// </summary>
public static class LabelRule
{
    public const int Medium = 0x2000, High = 0x3000;

    /// <summary>Says to the person that the list is not kept from the connection processes here.</summary>
    public const string Unprotected = "這個位置無法加上保護，連線程序讀得到主機清單的檔案。";
    public const string ProcessUnprotected = "Windows 沒有接受對主程式的保護，連線程序可能讀得到它的記憶體。";

    /// <summary>The label for a folder, inherited by what is made in it, for a file, or for the process.</summary>
    public static string Sddl(bool isFolder, bool isProcess, int level) =>
        $"S:(ML;{(isFolder ? "OICI" : "")};{(isProcess ? "NRNWNX" : "NRNW")};;;{(level >= High ? "HI" : "ME")})";

    /// <summary>Whether this label, as Windows reads it back, does what is wanted. No label and one that cannot be told do not.</summary>
    public static bool Protects(string? sddl, bool isFolder, bool isProcess) =>
        Own(sddl) is var (flags, policy, level) && level >= Medium && policy.Contains("NR") && policy.Contains("NW")
        && (!isProcess || policy.Contains("NX")) && (!isFolder || flags.Contains("OI") && flags.Contains("CI"));

    /// <summary>A higher label than the one that would be set stays as it is, also when it does not do what is wanted.</summary>
    public static bool MayReplace(string? sddl, int level) => Own(sddl) is not var (_, _, there) || there <= level;

    /// <summary>The sentence for the person, or null.</summary>
    public static string? Notice(bool filesProtected, bool processProtected) =>
        !filesProtected ? Unprotected : !processProtected ? ProcessUnprotected : null;

    /// <summary>The label that counts for the thing itself: not one that is only there to be inherited.</summary>
    private static (string Flags, string Policy, int Level)? Own(string? sddl)
    {
        foreach (var entry in (sddl ?? "").Split('('))
        {
            if (entry.TrimEnd(')').Split(';') is not ["ML", var flags, var policy, _, _, var level] || flags.Contains("IO")) continue;
            var number = level switch
            {
                "LW" => 0x1000, "ME" => Medium, "MP" => 0x2100, "HI" => High, "SI" => 0x4000,
                _ => level.StartsWith("S-1-16-", StringComparison.Ordinal) && int.TryParse(level[7..], out var told) ? told : 0,
            };
            return (flags, policy, number);
        }
        return null;
    }
}

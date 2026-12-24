using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32;

namespace SandboxTry;

/// <summary>
/// What the control has remembered about the made-up server, in the registry of the user. Read, changed and removed only by
/// this program, which has medium integrity; no rights or labels of the key are touched. Of the values only names, kinds
/// and lengths are printed, and the recorded hash, which is of the made-up certificate.
/// </summary>
internal static class Remembered
{
    private const string Servers = @"Software\Microsoft\Terminal Server Client\Servers";
    private const string Hash = "CertHash";

    private static string Server => Environment.GetEnvironmentVariable("FASTREMOTE_TEST_HOST") ?? "target.test";

    // Only the made-up server, with or without a port behind the name.
    private static string[] Keys()
    {
        using var servers = Registry.CurrentUser.OpenSubKey(Servers);
        return [.. (servers?.GetSubKeyNames() ?? []).Where(n => n.Equals(Server, StringComparison.OrdinalIgnoreCase) || n.StartsWith(Server + ":", StringComparison.OrdinalIgnoreCase))];
    }

    public static string Describe()
    {
        List<string> facts = [];
        foreach (var name in Keys())
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"{Servers}\{name}");
            if (key is null) continue;
            var values = key.GetValueNames().Select(value =>
            {
                var data = key.GetValue(value);
                var length = data switch { byte[] bytes => bytes.Length, string text => text.Length, int => 4, long => 8, _ => -1 };
                var shown = value == Hash && data is byte[] hash ? $" {Convert.ToHexString(hash)}, {Which(hash)}" : "";
                return $"{value} ({key.GetValueKind(value)}, length {length}{shown})";
            });
            facts.Add($@"Servers\{name}: {string.Join(", ", values.DefaultIfEmpty("no values"))}");
        }
        return facts.Count == 0 ? $"nothing is remembered for {Server}" : string.Join("; ", facts);
    }

    private static string Which(byte[] hash)
    {
        try
        {
            var file = Path.Combine(Path.GetDirectoryName(Environment.GetEnvironmentVariable("SANDBOX_TARGET_EVENTS"))!, "target.cer");
            using var certificate = X509CertificateLoader.LoadCertificateFromFile(file);
            return hash.SequenceEqual(SHA1.HashData(certificate.RawData)) ? "the SHA-1 of the made-up certificate"
                : hash.SequenceEqual(SHA256.HashData(certificate.RawData)) ? "the SHA-256 of the made-up certificate"
                : "NOT the SHA-1 or SHA-256 of the made-up certificate";
        }
        catch (Exception problem) when (problem is IOException or CryptographicException or ArgumentException) { return $"not compared: {problem.Message}"; }
    }

    /// <summary>Turns every bit of each recorded hash, so that it keeps its kind and length and fits no more.</summary>
    public static string Change()
    {
        var changed = 0;
        foreach (var name in Keys())
        {
            using var key = Registry.CurrentUser.OpenSubKey($@"{Servers}\{name}", writable: true);
            if (key?.GetValue(Hash) is not byte[] { Length: > 0 } hash) continue;
            byte[] other = [.. hash.Select(b => (byte)~b)];
            key.SetValue(Hash, other, RegistryValueKind.Binary);
            if (key.GetValue(Hash) is byte[] read && read.SequenceEqual(other)) changed++;
        }
        return changed > 0 ? $"CHANGED {changed} recorded hash(es), every bit turned" : "NOTHING CHANGED: there was no recorded hash";
    }

    public static string Remove()
    {
        var names = Keys();
        foreach (var name in names) Registry.CurrentUser.DeleteSubKeyTree($@"{Servers}\{name}", throwOnMissingSubKey: false);
        return names.Length == 0 ? "there was no record to remove" : $"removed the record(s) {string.Join(", ", names)}";
    }

    /// <summary>What the way with the changed hash shows, which depends on the two facts before it.</summary>
    public static string Proves(string? known, string? changed) =>
        changed?.Contains("NOTHING CHANGED", StringComparison.Ordinal) != false
            ? "warn-low-changed: no recorded hash was changed, so it shows only how the control asks without a fitting record, not that it notices a wrong one."
            : known?.StartsWith("not asked", StringComparison.Ordinal) == true
                ? "warn-low-changed: the fitting record kept the warning away at low, so a warning with the changed hash shows that the control compares it (see its rows)."
                : "warn-low-changed: the warning came at low also with the fitting record (or that is not known), so a warning with the changed hash does not show that the control compares it.";
}

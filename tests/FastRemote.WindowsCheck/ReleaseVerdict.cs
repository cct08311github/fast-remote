using System.Text;

namespace FastRemote.WindowsCheck;

/// <summary>Read the files as bytes. A string in the native image need not be aligned or end in a zero.</summary>
internal static class ReleaseVerdict
{
    private static readonly string[] Switches = ["--selftest", "--for-tests"];

    public static string? Wrong(ReadOnlySpan<byte> product, ReadOnlySpan<byte> checks)
    {
        if (product.IsEmpty || checks.IsEmpty) return "A program is missing.";
        foreach (var name in Switches)
        {
            if (Holds(product, name)) return $"The release contains {name}.";
            if (!Holds(checks, name)) return $"Could not find {name} in the checks build.";
        }
        return null;
    }

    private static bool Holds(ReadOnlySpan<byte> bytes, string text) =>
        bytes.IndexOf(Encoding.UTF8.GetBytes(text)) >= 0 || bytes.IndexOf(Encoding.Unicode.GetBytes(text)) >= 0;
}

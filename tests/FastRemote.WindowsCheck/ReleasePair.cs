using System.Security.Cryptography;

namespace FastRemote.WindowsCheck;

/// <summary>Bind both packages to the Windows build. Hash what is run, including the libraries next to it.</summary>
internal static class ReleasePair
{
    public static void Check(string artifacts, string commit, string run, bool record, Action<string>? log = null)
    {
        if (commit.Length != 40 || !commit.All(char.IsAsciiHexDigit) || run.Length == 0 || !run.All(char.IsAsciiDigit))
            throw new InvalidDataException("Missing commit or Windows build ID.");

        var lines = new List<string> { $"commit {commit}", $"Windows build {run}" };
        foreach (var kind in new[] { "trial", "release" })
        {
            var root = new DirectoryInfo(Path.Combine(artifacts, kind));
            if (!root.Exists || root.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException($"Missing or redirected {kind} package.");
            foreach (var entry in root.EnumerateFileSystemInfos())
            {
                if (!entry.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                    (entry is DirectoryInfo { Name: "FastRemote" } || kind == "release" && entry is FileInfo { Name: "pair.sha256" })) continue;
                throw new InvalidDataException($"Unexpected item at the root of the {kind} package.");
            }
            var folder = Path.Combine(root.FullName, "FastRemote");
            var program = Path.Combine(folder, "FastRemote.exe");
            if (!File.Exists(program)) throw new InvalidDataException($"Missing {kind} program.");
            foreach (var path in Files(folder).Order(StringComparer.Ordinal))
            {
                using var file = File.OpenRead(path);
                var hash = Convert.ToHexString(SHA256.HashData(file));
                var relative = Path.GetRelativePath(artifacts, path).Replace('\\', '/');
                lines.Add($"{hash}  {relative}");
                if (path == program) log?.Invoke($"{kind} FastRemote.exe sha256 {hash}");
            }
        }

        var proof = Path.Combine(artifacts, "release", "pair.sha256");
        if (record)
        {
            using var writer = new StreamWriter(File.Open(proof, FileMode.CreateNew, FileAccess.Write));
            foreach (var line in lines) writer.WriteLine(line);
        }
        else if (!File.ReadAllLines(proof).SequenceEqual(lines))
            throw new InvalidDataException("The packages, commit or Windows build do not match the recorded pair.");
        log?.Invoke($"Pair {(record ? "recorded" : "verified")} for {commit}, Windows build {run}.");
    }

    private static IEnumerable<string> Files(string folder)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false };
        foreach (var item in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options))
        {
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("A package entry is a link.");
            if (item is FileInfo) yield return item.FullName;
        }
    }
}

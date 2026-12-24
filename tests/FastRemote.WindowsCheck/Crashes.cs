using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;

namespace FastRemote.WindowsCheck;

/// <summary>
/// Says why a connection process crashed. The dump holds the whole memory of the process, so it stays in a folder of the
/// runner that is no artifact and is deleted once read. Only names of modules and functions and numbers go into the log.
/// </summary>
internal static class Crashes
{
    private static readonly string Folder = Path.Combine(Path.GetTempPath(), "fastremote-dumps");

    /// <summary>Asks Windows for dumps of the program, on a runner only, because the setting is for the whole computer.</summary>
    public static IDisposable? Watch(string program)
    {
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true") return null;
        var name = $@"SOFTWARE\Microsoft\Windows\Windows Error Reporting\LocalDumps\{Path.GetFileName(program)}";
        using var key = Registry.LocalMachine.CreateSubKey(name);
        key.SetValue("DumpFolder", Directory.CreateDirectory(Folder).FullName, RegistryValueKind.ExpandString);
        key.SetValue("DumpType", 2, RegistryValueKind.DWord);
        key.SetValue("DumpCount", 5, RegistryValueKind.DWord);
        return new Undo(name);
    }

    private sealed class Undo(string name) : IDisposable
    {
        public void Dispose()
        {
            if (OperatingSystem.IsWindows()) Registry.LocalMachine.DeleteSubKeyTree(name, false);
            if (Directory.Exists(Folder)) Directory.Delete(Folder, true);
        }
    }

    /// <summary>What Windows has about the end of this process, from its event log and from the dump.</summary>
    public static void Report(int process, Action<string> fact)
    {
        try
        {
            // Windows writes the entry and the dump a little later.
            Thread.Sleep(4000);
            fact($"crash of {process}, event log: {Event(process)}");
            var dumps = Directory.Exists(Folder) ? Directory.GetFiles(Folder, $"*.{process}.dmp") : [];
            if (dumps.Length == 0) fact($"crash of {process}: no dump was written");
            foreach (var dump in dumps)
            {
                try { fact($"crash of {process}, dump: {Read(dump)}"); }
                finally { File.Delete(dump); }
            }
        }
        catch (Exception problem) { fact($"crash of {process}: could not be read ({problem.GetType().Name}: {problem.Message})"); }
    }

    private static string Event(int process)
    {
        using var tool = Process.Start(new ProcessStartInfo("wevtutil.exe", ["qe", "Application", "/q:*[System[(EventID=1000) and TimeCreated[timediff(@SystemTime) <= 120000]]]", "/f:xml", "/rd:true", "/c:20"])
            { RedirectStandardOutput = true })!;
        var all = XElement.Parse($"<all>{tool.StandardOutput.ReadToEnd()}</all>");
        tool.WaitForExit();
        foreach (var one in all.Elements())
        {
            // In order: program, version, time, module, its version, its time, exception, offset, process.
            var data = one.Descendants().Where(e => e.Name.LocalName == "Data").Select(e => e.Value).ToList();
            if (data.Count < 9 || !int.TryParse(data[8].Replace("0x", ""), NumberStyles.HexNumber, null, out var id) || id != process) continue;
            return $"exception 0x{data[6].Replace("0x", "")} in {data[3]} {data[4]} at offset 0x{data[7].Replace("0x", "")}";
        }
        return "no entry 1000 for this process";
    }

    /// <summary>The exception of a minidump and, for a function that was loaded late and not found, which one and for whom.</summary>
    private static string Read(string path)
    {
        using var file = new BinaryReader(File.OpenRead(path), Encoding.Unicode);
        var stream = file.BaseStream;
        T At<T>(long at, Func<T> read) { stream.Position = at; return read(); }
        uint U32(long at) => At(at, file.ReadUInt32);
        ulong U64(long at) => At(at, file.ReadUInt64);

        var streams = Enumerable.Range(0, (int)U32(8)).Select(i => U32(12) + 12L * i).ToDictionary(at => U32(at), at => (long)U32(at + 8));
        List<(ulong Base, uint Size, string Name)> modules = [];
        for (var i = 0; i < U32(streams[4]); i++)
        {
            var at = streams[4] + 4 + 108L * i;
            long name = U32(at + 20);
            var text = Encoding.Unicode.GetString(At(name + 4, () => file.ReadBytes((int)U32(name))));
            modules.Add((U64(at), U32(at + 8), text[(text.LastIndexOf('\\') + 1)..]));
        }
        string Place(ulong address) => modules.FirstOrDefault(m => address >= m.Base && address < m.Base + m.Size) is { Name: { } name } m ? $"{name}+0x{address - m.Base:X}" : "no module";

        // Where an address of the process is in the file.
        long Find(ulong address)
        {
            var list = streams[9];
            long data = (long)U64(list + 8);
            for (var i = 0L; i < (long)U64(list); i++)
            {
                ulong start = U64(list + 16 + 16 * i), size = U64(list + 24 + 16 * i);
                if (address >= start && address < start + size) return data + (long)(address - start);
                data += (long)size;
            }
            throw new InvalidDataException("An address is not in the dump.");
        }
        string Text(ulong address)
        {
            stream.Position = Find(address);
            var text = new StringBuilder();
            for (int c; text.Length < 200 && (c = file.BaseStream.ReadByte()) > 0;) text.Append((char)c);
            return text.ToString();
        }

        var exception = streams[6] + 8;
        uint code = U32(exception);
        var result = $"exception 0x{code:X8} at {Place(U64(exception + 16))}";
        if (code is not (0xC06D007E or 0xC06D007F) || U32(exception + 32) < 1) return result;
        // DelayLoadInfo: the place to fill in at 16, the library at 24, by name at 32, the name or number at 40.
        var info = U64(exception + 40);
        var wanted = U64(Find(info + 40));
        var function = U32(Find(info + 32)) != 0 ? Text(wanted) : $"number {(uint)wanted}";
        return $"{result}; {Place(U64(Find(info + 16)))} asked {Text(U64(Find(info + 24)))} for {function}";
    }
}

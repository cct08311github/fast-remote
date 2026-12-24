using System.ComponentModel;
using static SandboxTry.Native;

namespace SandboxTry;

/// <summary>Which handles of a process are marked to be inherited, asked from outside.</summary>
internal static unsafe class Handles
{
    /// <param name="marker">Name of a file that this process holds open with an inheritable handle.</param>
    public static string Inherited(nint process, string marker)
    {
        // ProcessHandleInformation, 51: PROCESS_HANDLE_SNAPSHOT_INFORMATION is a count, a reserved word and entries of 40
        // bytes with the handle at 0 and its attributes at 32. Not in the public headers: assumed.
        const int handleInformation = 51, inherit = 0x2, lengthMismatch = unchecked((int)0xC0000004);
        var data = new byte[64 * 1024];
        int status;
        while (true)
        {
            uint needed = 0;
            fixed (byte* to = data) status = NtQueryInformationProcess(process, handleInformation, to, (uint)data.Length, &needed);
            if (status != lengthMismatch || data.Length > 16 * 1024 * 1024) break;
            data = new byte[data.Length * 2];
        }
        if (status != 0) throw new InvalidOperationException($"NtQueryInformationProcess: 0x{status:X8}");
        SortedDictionary<string, int> kinds = [];
        var found = false;
        long total;
        var inherited = 0;
        fixed (byte* at = data)
        {
            total = *(long*)at;
            for (var i = 0; i < total; i++)
            {
                var entry = at + 16 + i * 40;
                if ((*(uint*)(entry + 32) & inherit) == 0) continue;
                inherited++;
                var kind = Kind(process, *(nint*)entry, marker, ref found);
                kinds[kind] = kinds.GetValueOrDefault(kind) + 1;
            }
        }
        return $"{inherited} of {total} handles are inheritable: {string.Join(", ", kinds.Select(k => $"{k.Key} x{k.Value}"))}; the inheritable test file of the parent is {(found ? "AMONG THEM" : "not among them")}";
    }

    private static string Kind(nint process, nint handle, string marker, ref bool found)
    {
        nint copy;
        if (DuplicateHandle(process, handle, GetCurrentProcess(), &copy, 0, 0, 0x2) == 0) return "not copied";
        try
        {
            // PUBLIC_OBJECT_TYPE_INFORMATION begins with the name as a UNICODE_STRING.
            var data = stackalloc byte[1024];
            uint needed = 0;
            if (NtQueryObject(copy, 2, data, 1024, &needed) != 0) return "of an unknown kind";
            var name = new string(*(char**)(data + 8), 0, *(ushort*)data / 2);
            if (name != "File") return name;
            // Only for a file on a disk is the name asked: asking a pipe can wait for ever.
            var type = GetFileType(copy);
            if (type == 3) return "File (pipe)";
            if (type != 1) return "File (device)";
            var path = stackalloc char[600];
            var length = GetFinalPathNameByHandleW(copy, path, 600, 0);
            var full = new string(path, 0, (int)Math.Min(length, 599));
            found |= full.EndsWith(marker, StringComparison.OrdinalIgnoreCase);
            return $"File (on disk: {Path.GetFileName(full)})";
        }
        finally { CloseHandle(copy); }
    }
}

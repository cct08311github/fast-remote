using System.Runtime.InteropServices;

namespace FastRemote.Rdp;

/// <summary>
/// Names what a library could not load late, which the exit code of the process does not tell. It writes one line to the
/// error output and changes nothing: the exception goes on as if this were not there. Only for the checks.
/// </summary>
internal static unsafe partial class DelayLoadReport
{
    private const uint ModuleNotFound = 0xC06D007E, FunctionNotFound = 0xC06D007F;
    private const int MostLines = 4;
    private static int _lines;

    /// <summary>
    /// Last in the list, so that the runtime sees its own exceptions first. One of those, raised in managed code, must not
    /// call into managed code again.
    /// </summary>
    public static void Register() => AddVectoredExceptionHandler(0, &Seen);

    [UnmanagedCallersOnly]
    private static int Seen(Pointers* pointers)
    {
        const int goOn = 0;
        var record = pointers->Record;
        if (record->Code is not (ModuleNotFound or FunctionNotFound) || Interlocked.Increment(ref _lines) > MostLines) return goOn;
        // An exception that leaves this method would end the process here.
        try { Console.Error.WriteLine(Line(record)); }
        catch (Exception) { }
        return goOn;
    }

    private static string Line(Record* record)
    {
        var line = $"delay load 0x{record->Code:X8} raised in {Module(record->Address)}";
        if (record->Parameters < 1 || record->First == null) return line;
        var info = (Info*)record->First;
        if (info->Size < sizeof(Info)) return line;
        var function = info->ByName != 0 ? Text((byte*)info->Function) : $"number {(ushort)info->Function}";
        var loaded = info->Module == 0 ? "not loaded" : $"loaded from {Path(info->Module)}";
        return $"{line}; {Module((void*)info->Place)} asked {Text(info->Library)} ({loaded}) for {function}";
    }

    /// <summary>The name of the module that holds this address.</summary>
    private static string Module(void* address)
    {
        const uint fromAddress = 4, unchanged = 2;
        nint module;
        return GetModuleHandleExW(fromAddress | unchanged, address, &module) == 0 ? "no module" : System.IO.Path.GetFileName(Path(module));
    }

    private static string Path(nint module)
    {
        var text = stackalloc char[520];
        var length = GetModuleFileNameW(module, text, 520);
        return new string(text, 0, (int)Math.Min(length, 520));
    }

    private static string Text(byte* name)
    {
        var length = 0;
        while (name != null && length < 200 && name[length] != 0) length++;
        return new string((sbyte*)name, 0, length);
    }

#pragma warning disable CS0649 // Windows fills these, and only reading them is wanted.
    /// <summary>EXCEPTION_POINTERS.</summary>
    private struct Pointers
    {
        public Record* Record;
        public void* Context;
    }

    /// <summary>The start of EXCEPTION_RECORD.</summary>
    private struct Record
    {
        public uint Code, Flags;
        public Record* Next;
        public void* Address;
        public uint Parameters;
        public void* First;
    }

    /// <summary>DelayLoadInfo of delayimp.h.</summary>
    private struct Info
    {
        public uint Size;
        public nint Descriptor, Place;
        public byte* Library;
        public int ByName;
        public nint Function, Module;
    }

#pragma warning restore CS0649

    [LibraryImport("kernel32")] private static partial nint AddVectoredExceptionHandler(uint first, delegate* unmanaged<Pointers*, int> handler);
    [LibraryImport("kernel32")] private static partial int GetModuleHandleExW(uint flags, void* address, nint* module);
    [LibraryImport("kernel32")] private static partial uint GetModuleFileNameW(nint module, char* name, uint size);
}

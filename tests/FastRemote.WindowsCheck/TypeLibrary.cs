using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace FastRemote.WindowsCheck;

/// <summary>Reads where the members of an interface are, from the description that Windows ships with the control.</summary>
internal static partial class TypeLibrary
{
    public static Dictionary<string, int> Slots(string file, Guid id)
    {
        LoadTypeLibEx(file, 2, out var library);
        library.GetTypeInfoOfGuid(ref id, out var info);
        var slots = new Dictionary<string, int>();
        Read(info, slots);
        return slots;
    }

    private static void Read(ITypeInfo info, Dictionary<string, int> slots)
    {
        info.GetTypeAttr(out var at);
        var about = Marshal.PtrToStructure<TYPEATTR>(at);
        for (var i = 0; i < about.cFuncs; i++)
        {
            info.GetFuncDesc(i, out var functionAt);
            var function = Marshal.PtrToStructure<FUNCDESC>(functionAt);
            var names = new string[1];
            info.GetNames(function.memid, names, 1, out _);
            var kind = function.invkind switch { INVOKEKIND.INVOKE_PROPERTYPUT => "put_", INVOKEKIND.INVOKE_PROPERTYGET => "get_", _ => "" };
            slots[kind + names[0]] = function.oVft / IntPtr.Size;
            info.ReleaseFuncDesc(functionAt);
        }
        for (var i = 0; i < about.cImplTypes; i++)
        {
            info.GetRefTypeOfImplType(i, out var reference);
            info.GetRefTypeInfo(reference, out var from);
            Read(from, slots);
        }
        info.ReleaseTypeAttr(at);
    }

    [DllImport("oleaut32", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void LoadTypeLibEx(string file, int kind, out ITypeLib library);
}

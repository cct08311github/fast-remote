using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace FastRemote.Rdp;

[GeneratedComInterface, Guid("00020400-0000-0000-c000-000000000046")]
internal unsafe partial interface IDispatchSink
{
    [PreserveSig] int GetTypeInfoCount(uint* count);
    [PreserveSig] int GetTypeInfo(uint index, uint language, nint* info);
    [PreserveSig] int GetIDsOfNames(Guid* reserved, nint names, uint count, uint language, int* members);
    [PreserveSig] int Invoke(int member, Guid* reserved, uint language, ushort kind, Dispatch.Parameters* parameters, ComVariant* result, nint problem, uint* argument);
}

/// <summary>IMsTscAxEvents. It is IDispatch under a name of its own.</summary>
[GeneratedComInterface, Guid("336d5562-efa8-482e-8cb3-c5c0fc7a7db6")]
internal unsafe partial interface IRdpEvents : IDispatchSink;

/// <summary>Receives what the Remote Desktop control of Windows reports.</summary>
[GeneratedComClass]
internal sealed unsafe partial class RdpEvents(Action<int, int, int> report) : IRdpEvents
{
    private const int NotImplemented = unchecked((int)0x80004001);

    public int GetTypeInfoCount(uint* count) { *count = 0; return 0; }
    public int GetTypeInfo(uint index, uint language, nint* info) => NotImplemented;
    public int GetIDsOfNames(Guid* reserved, nint names, uint count, uint language, int* members) => NotImplemented;

    public int Invoke(int member, Guid* reserved, uint language, ushort kind, Dispatch.Parameters* parameters, ComVariant* result, nint problem, uint* argument)
    {
        try
        {
            report(member, Number(parameters, 0), Number(parameters, 1));
        }
        catch (Exception problemHere) when (problemHere is not OutOfMemoryException)
        {
            // Windows calls this. An exception must not cross into it.
            Console.Error.WriteLine(problemHere.GetType().Name);
        }
        return 0;
    }

    /// <summary>COM gives the arguments last to first.</summary>
    private static int Number(Dispatch.Parameters* parameters, int at)
    {
        if (parameters == null || parameters->Count <= at) return 0;
        var value = parameters->Values[parameters->Count - 1 - at];
        return value.VarType is VarEnum.VT_I4 or VarEnum.VT_UI4 or VarEnum.VT_INT ? value.GetRawDataRef<int>() : 0;
    }
}

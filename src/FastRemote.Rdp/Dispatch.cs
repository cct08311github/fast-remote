using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace FastRemote.Rdp;

/// <summary>
/// A COM object that is used by the names of its members. Native compilation has no built-in COM, and names do not depend
/// on the order of members in one version of the interface.
/// </summary>
internal sealed unsafe class Dispatch(nint pointer) : IDisposable
{
    private static readonly Guid Id = new("00020400-0000-0000-c000-000000000046");
    private const ushort Method = 1, Get = 2, Put = 4;
    private const int PropertyPut = -3;

    public nint Pointer { get; private set; } = pointer;

    public static Dispatch From(nint unknown) => new(Query(unknown, Id));

    public static nint Query(nint unknown, Guid id)
    {
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, in id, out var result));
        return result;
    }

    public void Set(string name, string value) => Set(name, ComVariant.Create(value));
    public void Set(string name, int value) => Set(name, ComVariant.Create(value));
    public void Set(string name, bool value) => Set(name, ComVariant.Create(value));

    public int GetInt(string name)
    {
        using var value = Invoke(name, Get, []);
        return value.VarType == VarEnum.VT_I2 ? value.As<short>() : value.As<int>();
    }

    public string GetText(string name, params ReadOnlySpan<ComVariant> arguments)
    {
        using var value = Invoke(name, (ushort)(Get | Method), arguments);
        return value.As<string>() ?? "";
    }

    public Dispatch GetObject(string name)
    {
        // The reference that the result holds goes to the new object.
        var value = Invoke(name, Get, []);
        var pointer = value.GetRawDataRef<nint>();
        if (value.VarType != VarEnum.VT_DISPATCH || pointer == 0) throw new InvalidCastException(name);
        return new Dispatch(pointer);
    }

    public void Call(string name, params ReadOnlySpan<ComVariant> arguments) => Invoke(name, Method, arguments).Dispose();

    private void Set(string name, ComVariant value)
    {
        try { Invoke(name, Put, [value]).Dispose(); }
        finally { value.Dispose(); }
    }

    private ComVariant Invoke(string name, ushort kind, ReadOnlySpan<ComVariant> arguments)
    {
        var table = *(nint**)Pointer;
        var none = Guid.Empty;
        int member;
        fixed (char* text = name)
        {
            var names = text;
            var found = ((delegate* unmanaged[Stdcall]<nint, Guid*, char**, uint, uint, int*, int>)table[5])(Pointer, &none, &names, 1, 0, &member);
            if (found < 0) throw new COMException($"{name} is not there.", found);
        }

        // COM takes the arguments last to first.
        Span<ComVariant> reversed = stackalloc ComVariant[arguments.Length + 1];
        for (var i = 0; i < arguments.Length; i++) reversed[arguments.Length - 1 - i] = arguments[i];
        var put = PropertyPut;
        ComVariant result = default;
        int code;
        fixed (ComVariant* values = reversed)
        {
            var parameters = new Parameters
            {
                Values = values, Count = (uint)arguments.Length,
                Named = kind == Put ? &put : null, NamedCount = kind == Put ? 1u : 0u,
            };
            code = ((delegate* unmanaged[Stdcall]<nint, int, Guid*, uint, ushort, Parameters*, ComVariant*, void*, uint*, int>)table[6])
                (Pointer, member, &none, 0, kind, &parameters, &result, null, null);
        }
        if (code < 0) throw new COMException($"{name} failed with 0x{code:X8}.", code);
        return result;
    }

    public void Dispose()
    {
        if (Pointer != 0) Marshal.Release(Pointer);
        Pointer = 0;
    }

    internal struct Parameters
    {
        public ComVariant* Values;
        public int* Named;
        public uint Count, NamedCount;
    }
}

using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace FastRemote.Rdp;

/// <summary>The Remote Desktop control that comes with Windows (mstscax.dll), inside a window of this process.</summary>
internal sealed unsafe partial class RdpControl : IDisposable
{
    // Newest first. Windows Server 2012 R2 and Windows 8.1 have version 9.
    private static readonly (string Name, string Id)[] Versions =
    [
        ("11", "{1DF7C823-B2D4-4B54-975A-F2AC5D7CF8B8}"),
        ("10", "{A0C63C30-F08D-4AB4-907C-34905D770C7D}"),
        ("9", "{8B918B82-7985-4C24-89DF-C33AD2BBFBCD}"),
    ];
    private static readonly Guid NonScriptable = new("c1e6743a-41c1-4a74-832a-0dd06c1c7a0e");
    private static readonly Guid ConnectionPoints = new("b196b284-bab4-101a-b69c-00aa00341d07");
    private static readonly Guid Events = new("336d5562-efa8-482e-8cb3-c5c0fc7a7db6");
    private static readonly StrategyBasedComWrappers Wrappers = new();

    private readonly Dispatch _client;
    private readonly RdpEvents _sink;
    private readonly nint _point;
    private readonly uint _cookie;

    public nint Window { get; }
    public string Version { get; }

    public RdpControl(nint parent, int width, int height, Action<int, int> report)
    {
        if (AtlAxWinInit() == 0) throw new InvalidOperationException("atl.dll has no window class.");
        nint unknown = 0;
        Version = "";
        foreach (var (name, id) in Versions)
        {
            const uint childVisible = 0x40000000 | 0x10000000 | 0x02000000 | 0x04000000;
            fixed (char* windowClass = "AtlAxWin", control = id)
                Window = Win32.CreateWindowEx(0, windowClass, control, childVisible, 0, 0, width, height, parent, 0, 0, 0);
            if (Window != 0 && AtlAxGetControl(Window, &unknown) >= 0 && unknown != 0) { Version = name; break; }
            if (Window != 0) Win32.DestroyWindow(Window);
        }
        if (unknown == 0) throw new InvalidOperationException("Windows has no Remote Desktop control that this program can use.");

        _client = Dispatch.From(unknown);
        _sink = new RdpEvents(report);
        nint container = 0, sink = 0;
        try
        {
            container = Dispatch.Query(unknown, ConnectionPoints);
            var id = Events;
            nint point;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)container)[4])(container, &id, &point));
            _point = point;
            sink = Wrappers.GetOrCreateComInterfaceForObject(_sink, CreateComInterfaceFlags.None);
            uint cookie;
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, uint*, int>)(*(nint**)point)[5])(point, sink, &cookie));
            _cookie = cookie;
        }
        finally
        {
            if (sink != 0) Marshal.Release(sink);
            if (container != 0) Marshal.Release(container);
            Marshal.Release(unknown);
        }
    }

    public string FileVersion => _client.GetText("Version");

    public void Connect(ConnectionSettings settings, int width, int height)
    {
        _client.Set("Server", settings.Host);
        _client.Set("UserName", settings.User);
        _client.Set("Domain", settings.Domain);
        _client.Set("DesktopWidth", width);
        _client.Set("DesktopHeight", height);
        _client.Set("ColorDepth", 32);
        using (var advanced = _client.GetObject("AdvancedSettings9"))
        {
            advanced.Set("RDPPort", settings.Port);
            // The server has to prove itself before a password leaves this computer, and a doubt is shown to the person.
            advanced.Set("EnableCredSspSupport", true);
            advanced.Set("AuthenticationLevel", 2);
            // A wrong password that is sent again and again locks the account. Trying again is up to the main window.
            advanced.Set("EnableAutoReconnect", false);
            advanced.Set("GrabFocusOnConnect", false);
            advanced.Set("RedirectClipboard", settings.Clipboard);
            advanced.Set("RedirectDrives", false);
            advanced.Set("RedirectPrinters", false);
            advanced.Set("RedirectPorts", false);
            advanced.Set("RedirectSmartCards", false);
            // Pictures of remote screens do not go to the disk.
            advanced.Set("BitmapPersistence", 0);
        }
        if (settings.ProtectedPassword is { } secret)
        {
            var target = Dispatch.Query(_client.Pointer, NonScriptable);
            try
            {
                Secrets.Use(secret, settings.AccountId, text =>
                    Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)target)[3])(target, text)));
            }
            finally { Marshal.Release(target); }
        }
        _client.Call("Connect");
    }

    /// <summary>0 not connected, 1 connected, 2 connecting.</summary>
    public int State => _client.GetInt("Connected");

    public int ExtendedReason => _client.GetInt("ExtendedDisconnectReason");

    public string Describe(int reason, int extended) =>
        _client.GetText("GetErrorDescription", ComVariant.Create((uint)reason), ComVariant.Create((uint)extended));

    /// <summary>Tells the remote computer about a new size without signing in again. Old servers refuse it.</summary>
    public void Resize(int width, int height) => _client.Call("UpdateSessionDisplaySettings",
        ComVariant.Create((uint)width), ComVariant.Create((uint)height), ComVariant.Create((uint)width), ComVariant.Create((uint)height),
        ComVariant.Create(0u), ComVariant.Create(100u), ComVariant.Create(100u));

    public void Disconnect() => _client.Call("Disconnect");

    public void Dispose()
    {
        ((delegate* unmanaged[Stdcall]<nint, uint, int>)(*(nint**)_point)[6])(_point, _cookie);
        Marshal.Release(_point);
        _client.Dispose();
        Win32.DestroyWindow(Window);
    }

    [LibraryImport("atl")] private static partial int AtlAxWinInit();
    [LibraryImport("atl")] private static partial int AtlAxGetControl(nint window, nint* control);
}

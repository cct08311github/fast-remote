using FastRemote.Core;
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
    // IMsRdpClientNonScriptable5 holds everything that is not offered by name. The checks compare the places of its
    // members with the description that Windows ships.
    internal static readonly Guid NonScriptable = new("4f6996d5-d7b1-412c-b0ff-063718566907");
    // IMsRdpExtendedSettings takes settings by their names.
    internal static readonly Guid Extended = new("302d8188-0052-4807-806a-362b628f9ac5");
    internal const int PutProperty = 3, SendKeys = 14;
    internal const int PutPassword = 3, PutParentWindow = 15, PutPromptForCredentials = 19, PutNegotiateSecurity = 21, PutAllowPrompting = 63;
    private static readonly Guid ConnectionPoints = new("b196b284-bab4-101a-b69c-00aa00341d07");
    private static readonly Guid Events = new("336d5562-efa8-482e-8cb3-c5c0fc7a7db6");
    private static readonly StrategyBasedComWrappers Wrappers = new();

    private readonly Dispatch _client;
    private readonly RdpEvents _sink;
    private readonly nint _point;
    private readonly uint _cookie;

    public nint Window { get; }
    public string Version { get; }

    public RdpControl(nint parent, int width, int height, Action<int, int, int> report)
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

    /// <param name="dialogs">A window of this process that the control's dialogs are to belong to.</param>
    public void Connect(ConnectionSettings settings, DesktopSize size, nint dialogs)
    {
        if (settings.Refusal() is { } refused) throw new InvalidDataException($"A setting that cannot be: {refused}.");
        _client.Set("Server", settings.Host);
        _client.Set("UserName", settings.User);
        _client.Set("Domain", settings.Domain);
        _client.Set("DesktopWidth", size.Width);
        _client.Set("DesktopHeight", size.Height);
        SetScale(size);
        _client.Set("ColorDepth", settings.ColorDepth ?? 32);
        // Straight to the host, never through a gateway: that would be one more place that asks for and gets a password.
        using (var transport = _client.GetObject("TransportSettings"))
            transport.Set("GatewayUsageMethod", 0);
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
            advanced.Set("RedirectPrinters", settings.Printers);
            advanced.Set("RedirectPorts", settings.SerialPorts);
            advanced.Set("RedirectSmartCards", settings.SmartCards);
            // Pictures of remote screens do not go to the disk.
            advanced.Set("BitmapPersistence", 0);
            // Only what differs from the control's own, so that a host with nothing set connects as it did before.
            if (settings.SmartSizing == true) advanced.Set("SmartSizing", true);
            if (settings.AdminSession == true) advanced.Set("ConnectToAdministerServer", true);
            if (settings.PerformanceFlags is > 0 and var flags) advanced.Set("PerformanceFlags", flags);
        }
        if (settings.Sound is Sound.There or Sound.Off)
        {
            // The numbers of this list are those of the control.
            using var secured = _client.GetObject("SecuredSettings2");
            secured.Set("AudioRedirectionMode", (int)settings.Sound.Value);
        }
        // Never without credentials: Windows would ask for them in a window of its own, which comes to the front while the
        // person types somewhere else.
        if (settings.User.Length == 0 || settings.Password is not { } password) throw new InvalidOperationException("No user name and password were given.");
        var target = Dispatch.Query(_client.Pointer, NonScriptable);
        try
        {
            RdpDrives.Apply(target, settings.Drives);
            Secrets.Use(password, text =>
                Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)target)[PutPassword])(target, text)));
            // Otherwise a dialog belongs to the top window above the control, which is the main window. This process has
            // fewer rights than the program, and Windows does not let it make a window that belongs to one of those.
            Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(nint**)target)[PutParentWindow])(target, dialogs));
            // Windows would ask for another password in a window of its own, and could send that as often as it likes.
            // A refusal has to come back here instead.
            Set(target, PutPromptForCredentials, false);
            Set(target, PutAllowPrompting, false);
            // Without this a server can say that it only knows the old way, and then it gets the password itself. Now the
            // connection starts with CredSSP or ends, and a server that does not know the password cannot finish CredSSP.
            Set(target, PutNegotiateSecurity, false);
        }
        finally { Marshal.Release(target); }
        _client.Call("Connect");
    }

#if FASTREMOTE_CHECKS
    // A new control in a disposable child, without a server, user name, password or Connect.
    internal void CheckDrives()
    {
        using var advanced = _client.GetObject("AdvancedSettings9");
        advanced.Set("RedirectDrives", false);
        var target = Dispatch.Query(_client.Pointer, NonScriptable);
        try
        {
            var letter = Path.GetPathRoot(Environment.SystemDirectory);
            if (letter is not { Length: 3 } || !char.IsAsciiLetter(letter[0])) throw new InvalidOperationException();
            RdpDrives.Apply(target, char.ToUpperInvariant(letter[0]).ToString(), inspect: true);
            RdpDrives.Apply(target, "", inspect: true);
        }
        finally { Marshal.Release(target); }
    }
#endif

    /// <summary>
    /// Ctrl+Alt+Del for the remote computer: Ctrl+Alt+End, which Remote Desktop takes for it, through the control's own
    /// SendKeys, so into this session and no other. Once; nothing sends it again.
    /// </summary>
    public void SendCtrlAltDel()
    {
        // Ctrl, Alt and End down, then up in the other order, each as the second number of its WM_KEYDOWN: the repeat
        // count, the scan code, the flag of an extended key, and for a key that goes up the two top bits.
        const int ctrl = 0x001D0001, alt = 0x00380001, end = 0x014F0001, up = unchecked((int)0xC0000000);
        var keys = stackalloc int[] { ctrl, alt, end, end | up, alt | up, ctrl | up };
        var released = stackalloc short[] { 0, 0, 0, -1, -1, -1 };
        var target = Dispatch.Query(_client.Pointer, NonScriptable);
        try { Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, int, short*, int*, int>)(*(nint**)target)[SendKeys])(target, 6, released, keys)); }
        finally { Marshal.Release(target); }
    }

    /// <summary>So the text is as large as on this computer. A control that does not know the setting keeps its own.</summary>
    private void SetScale(DesktopSize size)
    {
        if (Marshal.QueryInterface(_client.Pointer, in Extended, out var target) < 0) return;
        try
        {
            foreach (var (name, percent) in new[] { ("DesktopScaleFactor", size.Scale), ("DeviceScaleFactor", size.DeviceScale) })
            {
                var text = Marshal.StringToBSTR(name);
                var value = ComVariant.Create((uint)percent);
                _ = ((delegate* unmanaged[Stdcall]<nint, nint, ComVariant*, int>)(*(nint**)target)[PutProperty])(target, text, &value);
                Marshal.FreeBSTR(text);
            }
        }
        finally { Marshal.Release(target); }
    }

    private static void Set(nint target, int member, bool value) =>
        Marshal.ThrowExceptionForHR(((delegate* unmanaged[Stdcall]<nint, short, int>)(*(nint**)target)[member])(target, (short)(value ? -1 : 0)));

    /// <summary>0 not connected, 1 connected, 2 connecting.</summary>
    public int State => _client.GetInt("Connected");

    public int ExtendedReason => _client.GetInt("ExtendedDisconnectReason");

    public string Describe(int reason, int extended) =>
        _client.GetText("GetErrorDescription", ComVariant.Create((uint)reason), ComVariant.Create((uint)extended));

    /// <summary>Tells the remote computer about a new size without signing in again. Old servers refuse it.</summary>
    public void Resize(DesktopSize size) => _client.Call("UpdateSessionDisplaySettings",
        ComVariant.Create((uint)size.Width), ComVariant.Create((uint)size.Height), ComVariant.Create((uint)size.Width), ComVariant.Create((uint)size.Height),
        ComVariant.Create(0u), ComVariant.Create((uint)size.Scale), ComVariant.Create((uint)size.DeviceScale));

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

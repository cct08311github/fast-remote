using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using FastRemote.Core;

namespace FastRemote.Rdp;

/// <summary>
/// One Remote Desktop connection in a process of its own. It makes a hidden window, which the main window moves into
/// itself, see <see cref="ConnectionWindow"/>. When this process stops, the main window and the other connections go on.
/// </summary>
public static unsafe class SessionHost
{
    private const nint ResizeTimer = 1;
    private const uint ResizeDelay = 250, AgainDelay = 1000;

    private static readonly ConcurrentQueue<SessionCommand> Commands = new();
    private static readonly Lock Gate = new();
    private static readonly HashSet<uint> Heard = [];
    private static readonly DateTime Started = StartOfProcess();
    private static StreamWriter _reports = StreamWriter.Null;
    private static nint _window, _dialogs;
#if FASTREMOTE_CHECKS
    private const nint SignInTimer = 2, CoverTimer = 3;
    private static bool _forTests, _keepSize, _refuseSize;
    private static int _lateSignIn;
    private static nint _prompt, _imeLike, _cling, _clingNext, _unfocused, _cover, _onBar;
    private static SessionCommand? _covers;
    private static int _coverClicks;
    private static bool _staysActive;
    private static int _keys;
    private static bool _promptRegistered;
#endif
    private static RdpControl? _control;
    private static int _width, _height, _scale;
    // What the settings say about the size, kept without the password.
    private static ConnectionSettings? _shape;
    private static readonly Resizes Resizes = new();
    private static bool _signedIn;

    /// <summary>
    /// Asked through the handle that stands for the own process, which no label or access list is checked against.
    /// Process.StartTime opens the process by its number, which can be refused.
    /// </summary>
    private static DateTime StartOfProcess()
    {
        long created, exited, kernel, user;
        return Win32.GetProcessTimes(-1, &created, &exited, &kernel, &user) != 0 ? DateTime.FromFileTimeUtc(created) : DateTime.UtcNow;
    }

    /// <summary>Runs until the main window says so or goes away. Must be called on an STA thread.</summary>
    public static int Run(Stream commands, Stream reports, bool forTests = false)
    {
#if FASTREMOTE_CHECKS
        _forTests = forTests;
        // Not otherwise: the line is for the checks, and the person's program is better without code that sees each exception.
        if (forTests) DelayLoadReport.Register();
#endif
        _reports = new StreamWriter(reports, new UTF8Encoding(false)) { AutoFlush = true };
        Marshal.ThrowExceptionForHR(Win32.OleInitialize(0));
        fixed (char* name = ConnectionWindow.ClassName)
        {
            var windowClass = new Win32.WindowClass { Size = (uint)sizeof(Win32.WindowClass), Procedure = &Procedure, Name = name };
            if (Win32.RegisterClassEx(&windowClass) == 0) throw new InvalidOperationException("The window class was refused.");
        }

        // The spare loads only the Windows libraries. The first window and control wait for a tab.
        // Keep both handles for the lifetime of this single-use process.
        var system = Environment.SystemDirectory;
        if (!Path.IsPathFullyQualified(system)) return 2;
        NativeLibrary.Load(Path.Combine(system, "mstscax.dll"));
        NativeLibrary.Load(Path.Combine(system, "atl.dll"));
        if (CommandPipe.ReadOpen(commands, () => Report("prepared")) is not { } open) return 2;
        Open(open);
        var reader = new Thread(() =>
        {
            while (CommandPipe.Read(commands) is { } command)
            {
                Commands.Enqueue(command);
                Win32.PostMessage(_window, Win32.WM_APP, 0, 0);
            }
            // The main window is gone, whether it said goodbye or not.
            Commands.Enqueue(new SessionCommand("exit"));
            Win32.PostMessage(_window, Win32.WM_APP, 0, 0);
        }) { IsBackground = true, Name = "Commands" };
        reader.Start();

        Win32.Message message;
        while (Win32.GetMessage(&message, 0, 0, 0) > 0)
        {
#if FASTREMOTE_CHECKS
            // Counted before anything can use them up: WM_KEYDOWN and WM_SYSKEYDOWN.
            if (_forTests && message.Id is (0x100 or 0x104)) _keys++;
            // Enter presses the button of the made-up prompt, as in a prompt of Windows.
            if (_prompt != 0 && Win32.IsDialogMessage(_prompt, &message) != 0) continue;
#endif
            Win32.TranslateMessage(&message);
            Win32.DispatchMessage(&message);
        }
        return 0;
    }

    private static void Report(string kind, int code = 0, int extended = 0, string? text = null)
    {
        var line = ProtocolJson.Write(new SessionEvent(kind)
        {
            At = (long)(DateTime.UtcNow - Started).TotalMilliseconds, Window = _window, Code = code, Extended = extended, Text = text,
        });
        lock (Gate) _reports.WriteLine(line);
    }

    private static void Open(SessionCommand open)
    {
        const uint popup = 0x80000000, clip = 0x02000000, noTaskbar = 0x80;
        (_width, _height, _scale) = (open.Width, open.Height, open.Scale);
        // Hidden until the main window has moved it in: a low process may not make a child of a window of that one.
        fixed (char* name = ConnectionWindow.ClassName, title = "FastRemote")
            _window = Win32.CreateWindowEx(noTaskbar, name, title, popup | clip, 0, 0, _width, _height, 0, 0, 0, 0);
        if (_window == 0) throw new InvalidOperationException($"No window: {Marshal.GetLastPInvokeError()}.");
        // Never shown. The dialogs of the control belong to it, see RdpControl.
        const uint tool = 0x80;
        fixed (char* kind = "Static", title = "FastRemote")
            _dialogs = Win32.CreateWindowEx(tool, kind, title, popup, 0, 0, 0, 0, 0, 0, 0, 0);
        if (_dialogs == 0) throw new InvalidOperationException($"No window for dialogs: {Marshal.GetLastPInvokeError()}.");
        _control = new RdpControl(_window, _width, _height, Happened);
        Report("ready", text: $"{_control.Version}; {_control.FileVersion}");
    }

    private static void Obey(SessionCommand command)
    {
        switch (command.Do)
        {
            case "connect" when command.Settings is { } settings:
                // Before the control gets anything: with another record, or none, it could take another certificate.
                if (settings.Certificate is { } certificate && RecordRefusal(settings.Host, certificate) is { } refusal)
                {
                    settings.Wipe();
                    Report("certificate differs", refusal);
                    break;
                }
                _signedIn = false;
                _shape = settings with { Password = null, ProtectedPassword = null };
                var size = Wanted();
                Resizes.Connecting(size);
                PlaceDialogs();
#if FASTREMOTE_CHECKS
                if (_forTests) Console.Error.WriteLine($"the key for remembered certificates opens for writing with error {RememberedKeyError()}");
#endif
                _control!.Connect(settings, size, _dialogs);
                Report("asked");
                break;
            case "move":
                const uint noActivateNoOrder = 0x10 | 0x4;
                Win32.SetWindowPos(_window, 0, command.X, command.Y, command.Width, command.Height, noActivateNoOrder);
                // Another scaling can come with the same size.
                if (command.Scale != _scale)
                {
                    _scale = command.Scale;
                    Win32.SetTimer(_window, ResizeTimer, ResizeDelay, 0);
                }
                break;
            case "show": Win32.ShowWindow(_window, 8); break;
            case "hide": Win32.ShowWindow(_window, 0); break;
            case "focus": TakeKeyboard(); break;
            case "ctrl-alt-del" when _signedIn && _control!.State == 1: CtrlAltDel(); break;
            case "ping": Report("pong"); break;
            case "disconnect" when _control!.State != 0: _control.Disconnect(); break;
            case "exit": Win32.DestroyWindow(_window); break;
#if FASTREMOTE_CHECKS
            case "check-drives" when _forTests && _shape is null:
                _control!.CheckDrives();
                Report("drives checked");
                break;
            // To try out a sign-in that takes longer than a new size needs to settle.
            case "late" when _forTests: _lateSignIn = command.Width; break;
            // To see the size that the connection starts with: it is not corrected afterwards.
            case "keep" when _forTests: _keepSize = true; break;
            // To see what a server does that takes no new size.
            case "refuse" when _forTests: (_keepSize, _refuseSize) = (false, true); break;
            // To see what the main window does when a connection stops answering or crashes.
            case "hang" when _forTests: Thread.Sleep(command.Width); break;
            case "crash" when _forTests: *(int*)0x1234567890 = 1; break;
            // To see who gets the keyboard when Windows asks something in a window of its own.
            case "prompt" when _forTests && _prompt == 0: ShowPrompt(); break;
            case "close-prompt" when _forTests && _prompt != 0: ClosePrompt("prompt closed"); break;
            // A connection that will not give the keyboard up: it takes it again as soon as it is taken from it. With a
            // window of its own in the picture, or with the made-up prompt.
            case "cling" when _forTests && _cling == 0: Cling(); break;
            // The same after it has put the window that it is in in front. Says whether Windows let it do each of the two.
            case "front-cling" when _forTests && _cling == 0:
                var isFronted = Win32.SetForegroundWindow(Win32.GetAncestor(_window, 2)) != 0;
                Cling();
                Report("fronted", isFronted ? 1 : 0, Win32.GetFocus() == _cling ? 1 : 0);
                break;
            case "cling-prompt" when _forTests && _prompt == 0: ShowPrompt(); _cling = _prompt; Win32.SetFocus(_cling); break;
            // The same with a window of its own that is there for Windows, but that nobody can see.
            case "cling-hidden" when _forTests && _prompt == 0: ClingHidden(); break;
            // The same with two of them, and each hands the keyboard to the other.
            case "cling-prompts" when _forTests && _prompt == 0: ClingWithTwo(); break;
            // One that is active and gives the focus to no window, so that the keys come to it as system keys. The second
            // one also makes itself active again when it no longer is.
            case "unfocus-prompt" or "cling-active" when _forTests && _prompt == 0: Unfocus(command.Do == "cling-active"); break;
            case "count-keys" when _forTests: Report("prompt keys", _keys, _coverClicks); break;
            // A window that is not a prompt to answer, over a place where the person clicks. It takes the keyboard when it
            // is clicked. The scale says which: 1 can hardly be seen and stands there, 2 is the same and follows the
            // pointer, 3 can be seen, stands next to the place and jumps under the pointer once that is there.
            case "cover" when _forTests && _cover == 0: ShowCover(command); break;
            case "close-cover" when _forTests && _cover != 0:
                Win32.KillTimer(_window, CoverTimer);
                Win32.DestroyWindow(_cover);
                (_cover, _coverClicks) = (0, 0);
                break;
            // A window like the list of characters of an input method, which is not a prompt.
            case "ime-window" when _forTests && _imeLike == 0: ShowImeLike(); break;
            case "close-ime-window" when _forTests && _imeLike != 0: Win32.DestroyWindow(_imeLike); _imeLike = 0; break;
            // A small window that stays on top, at a place that the command names, to see that it does not stay on the bar.
            case "bar-window" when _forTests && _onBar == 0: ShowOnBar(command); break;
            case "close-bar-window" when _forTests && _onBar != 0: Win32.DestroyWindow(_onBar); _onBar = 0; break;
#endif
        }
    }

    // A control that refuses the keys refuses this one attempt. The connection goes on.
    private static void CtrlAltDel()
    {
        try { _control!.SendCtrlAltDel(); }
        catch (Exception problem) when (problem is not OutOfMemoryException) { Report("ctrl-alt-del failed", problem.HResult); }
    }

    /// <summary>The remote desktop as the settings want it in the window as it is now.</summary>
    private static DesktopSize Wanted() => _shape?.Desktop(_width, _height, _scale) ?? DesktopSize.Fit(_width, _height, _scale);

    private static void PlaceDialogs()
    {
        const uint noOrder = 0x4, noActivate = 0x10;
        var area = stackalloc int[4];
        if (Win32.GetWindowRect(_window, area) != 0)
            Win32.SetWindowPos(_dialogs, 0, area[0], area[1], area[2] - area[0], area[3] - area[1], noOrder | noActivate);
    }

#if FASTREMOTE_CHECKS
    /// <summary>
    /// For the checks: what Windows says when this process asks to write where the control remembers certificates that the
    /// person accepted for good. Nothing is written.
    /// </summary>
    private static int RememberedKeyError()
    {
        const nint currentUser = unchecked((int)0x80000001);
        const uint write = 0x20006;
        nint key;
        var error = Win32.RegOpenKeyEx(currentUser, @"Software\Microsoft\Terminal Server Client", 0, write, &key);
        if (error == 0) Win32.RegCloseKey(key);
        return error;
    }
#endif

    /// <summary>
    /// Null when the certificate that the control will find for this host is the expected one. Else what Windows said when
    /// it could not be read, or 0.
    /// </summary>
    private static int? RecordRefusal(string host, string expected)
    {
        const nint currentUser = unchecked((int)0x80000001);
        const uint queryValue = 0x1;
        const int longest = 64;
        // It would name another key, below this one.
        if (host.Contains('\\')) return 0;
        nint key;
        var error = Win32.RegOpenKeyEx(currentUser, @"Software\Microsoft\Terminal Server Client\Servers\" + host, 0, queryValue, &key);
        if (error != 0) return error;
        var value = stackalloc byte[longest];
        uint size = longest;
        error = Win32.RegQueryValueEx(key, "CertHash", null, null, value, &size);
        Win32.RegCloseKey(key);
        if (error != 0) return error;
        return RecordedCertificate.Is(new ReadOnlySpan<byte>(value, (int)size), expected) ? null : 0;
    }

    /// <summary>
    /// Takes the keyboard once, and says whether it has it. It does not try again by itself: only the main window knows
    /// whether the keyboard is still meant to be here.
    /// </summary>
    private static void TakeKeyboard()
    {
        var was = Win32.SetFocus(_control!.Window);
        // Tells a call that failed from one that was undone at once.
        var error = Marshal.GetLastPInvokeError();
        var info = new Win32.GuiInfo { Size = (uint)sizeof(Win32.GuiInfo) };
        uint process = 0;
        if (Win32.GetGUIThreadInfo(0, &info) != 0 && info.Focus != 0) Win32.GetWindowThreadProcessId(info.Focus, &process);
        var holder = Win32.GetParent(_window);
        Report("focus", process == Environment.ProcessId ? 1 : 0, error,
            $"SetFocus returned {(was == 0 ? "0" : "the window before")}, holder {(holder == 0 || Win32.IsWindowEnabled(holder) != 0 ? "enabled" : "disabled")}");
    }

#if FASTREMOTE_CHECKS
    private static void RegisterPrompt()
    {
        if (_promptRegistered) return;
        fixed (char* name = "FastRemote.Prompt")
        {
            var windowClass = new Win32.WindowClass { Size = (uint)sizeof(Win32.WindowClass), Procedure = &PromptProcedure, Name = name, Background = 6 };
            _promptRegistered = Win32.RegisterClassEx(&windowClass) != 0;
        }
    }

    private static void ShowPrompt()
    {
        const uint caption = 0x00C80000, visible = 0x10000000, button = 0x40000000 | 0x10000000 | 0x10000 | 0x1;
        fixed (char* name = "FastRemote.Prompt", title = "FastRemote test", kind = "BUTTON", text = "OK")
        {
            RegisterPrompt();
            _prompt = Win32.CreateWindowEx(0, name, title, caption | visible, 200, 200, 420, 220, 0, 0, 0, 0);
            // The number 1 is what Enter means in a window with buttons.
            var ok = Win32.CreateWindowEx(0, kind, text, button, 150, 110, 120, 32, _prompt, 1, 0, 0);
            Win32.SetForegroundWindow(_prompt);
            Win32.SetFocus(ok);
        }
        // A place in it where there is nothing, for a click.
        var point = stackalloc int[2] { 30, 30 };
        Win32.ClientToScreen(_prompt, point);
        Report("prompt shown", point[0], point[1], ((long)_prompt).ToString());
    }

    private static void Cling()
    {
        const uint child = 0x40000000 | 0x10000000;
        RegisterPrompt();
        fixed (char* name = "FastRemote.Prompt", title = "FastRemote test")
            _cling = Win32.CreateWindowEx(0, name, title, child, 0, 0, 10, 10, _window, 0, 0, 0);
        Win32.SetFocus(_cling);
    }

    private static void ClingHidden()
    {
        const uint popup = 0x80000000, layered = 0x80000, alpha = 2;
        RegisterPrompt();
        fixed (char* name = "FastRemote.Prompt", title = "FastRemote test")
            _cling = _prompt = Win32.CreateWindowEx(layered, name, title, popup, 200, 200, 420, 220, 0, 0, 0, 0);
        // Before it is shown, so that no look finds it plainly visible.
        Win32.SetLayeredWindowAttributes(_prompt, 0, 1, alpha);
        Win32.ShowWindow(_prompt, 5);
        Win32.SetForegroundWindow(_prompt);
        Win32.SetFocus(_prompt);
    }

    private static void ClingWithTwo()
    {
        const uint caption = 0x00C80000, visible = 0x10000000;
        ShowPrompt();
        fixed (char* name = "FastRemote.Prompt", title = "FastRemote test 2")
            _clingNext = Win32.CreateWindowEx(0, name, title, caption | visible, 260, 260, 420, 220, 0, 0, 0, 0);
        _cling = _prompt;
        Win32.SetFocus(_cling);
    }

    private static void Unfocus(bool staysActive)
    {
        ShowPrompt();
        (_unfocused, _staysActive) = (_prompt, staysActive);
        Win32.SetForegroundWindow(_prompt);
        Win32.SetFocus(0);
    }

    /// <summary>A visible window of a class with CS_IME, shown without taking the keyboard.</summary>
    private static void ShowImeLike()
    {
        const uint inputMethod = 0x00010000, popup = 0x80000000, border = 0x00800000;
        fixed (char* name = "FastRemote.InputMethodLike", title = "FastRemote input method test")
        {
            var windowClass = new Win32.WindowClass { Size = (uint)sizeof(Win32.WindowClass), Style = inputMethod, Procedure = &PromptProcedure, Name = name, Background = 6 };
            if (Win32.RegisterClassEx(&windowClass) != 0) _imeLike = Win32.CreateWindowEx(0, name, title, popup | border, 200, 440, 240, 60, 0, 0, 0, 0);
        }
        if (_imeLike != 0) Win32.ShowWindow(_imeLike, 4);
        Report("ime window", _imeLike != 0 ? 1 : 0);
    }

    private static void ShowOnBar(SessionCommand command)
    {
        const uint popup = 0x80000000, border = 0x00800000, topmost = 0x8, noTaskbar = 0x80, neverActive = 0x08000000;
        fixed (char* kind = "Static", title = "FastRemote test 4")
            _onBar = Win32.CreateWindowEx(topmost | noTaskbar | neverActive, kind, title, popup | border, command.X, command.Y, command.Width, command.Height, 0, 0, 0, 0);
        // Shown without taking the keyboard.
        if (_onBar != 0) Win32.ShowWindow(_onBar, 4);
        Report("bar window", _onBar != 0 ? 1 : 0, text: ((long)_onBar).ToString());
    }

    private static void ShowCover(SessionCommand command)
    {
        const uint popup = 0x80000000, topmost = 0x8, layered = 0x80000, alpha = 2;
        var isPlain = command.Scale == 3;
        RegisterPrompt();
        fixed (char* name = "FastRemote.Prompt", title = "FastRemote test 3")
            _cover = Win32.CreateWindowEx(topmost | (isPlain ? 0 : layered), name, title, popup,
                command.X, command.Y + (isPlain ? command.Height : 0), command.Width, command.Height, 0, 0, 0, 0);
        if (!isPlain) Win32.SetLayeredWindowAttributes(_cover, 0, 1, alpha);
        // Shown without taking the keyboard.
        Win32.ShowWindow(_cover, 4);
        _covers = command;
        if (command.Scale != 1) Win32.SetTimer(_window, CoverTimer, 10, 0);
        Report("prompt shown", command.X, command.Y, ((long)_cover).ToString());
    }

    private static void MoveCover()
    {
        const uint noSize = 0x1, noOrder = 0x4, noActivate = 0x10;
        var at = stackalloc int[2];
        if (_covers is not { } command || Win32.GetCursorPos(at) == 0) return;
        if (command.Scale == 3 && (at[0] < command.X || at[0] >= command.X + command.Width || at[1] < command.Y || at[1] >= command.Y + command.Height)) return;
        Win32.SetWindowPos(_cover, 0, at[0] - command.Width / 2, at[1] - command.Height / 2, 0, 0, noSize | noOrder | noActivate);
    }

    private static void ClosePrompt(string kind)
    {
        var window = _prompt;
        _prompt = 0;
        if (_cling == window) _cling = 0;
        Report(kind);
        Win32.DestroyWindow(window);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static nint PromptProcedure(nint window, uint message, nint w, nint l)
    {
        const uint command = 0x111, killFocus = 0x8, setFocus = 0x7, activate = 0x6, buttonDown = 0x201;
        if (message == buttonDown && window == _cover)
        {
            _coverClicks++;
            Win32.SetForegroundWindow(window);
            Win32.SetFocus(window);
        }
        if (message == killFocus && window == _cling) Win32.SetFocus(_clingNext != 0 ? _clingNext : window);
        if (message == killFocus && window == _clingNext) Win32.SetFocus(_cling);
        if (window == _unfocused && window != 0 && message is (setFocus or activate))
        {
            if (message == setFocus || (w & 0xFFFF) != 0) Win32.SetFocus(0);
            else if (_staysActive) Win32.SetActiveWindow(window);
            return 0;
        }
        if (message != command || (w & 0xFFFF) != 1 || window != _prompt) return Win32.DefWindowProc(window, message, w, l);
        ClosePrompt("prompt answered");
        return 0;
    }
#endif

    /// <summary>The control reports by number. The numbers are the members of IMsTscAxEvents.</summary>
    private static void Happened(int member, int value, int second)
    {
        switch (member)
        {
            case 1: Report("connecting"); break;
            case 2: ListenForShortcuts(); Report("connected"); break;
#if FASTREMOTE_CHECKS
            case 3 when _lateSignIn > 0: Win32.SetTimer(_window, SignInTimer, (uint)_lateSignIn, 0); break;
#endif
            case 3: SignedIn(); break;
            case 4:
                _signedIn = false;
                var extended = _control!.ExtendedReason;
                Report("disconnected", value, extended, _control.Describe(value, extended));
                break;
            case 10: Report("fatal", value); break;
            case 12:
                Resizes.Changed(value, second);
                Report("resized", value, second);
                // Not from inside the report of the control.
                Win32.SetTimer(_window, ResizeTimer, ResizeDelay, 0);
                break;
            case 18:
                // Before it is made, so that it comes up over the picture, wherever the main window is by now.
                PlaceDialogs();
                Report("dialog shown");
                break;
            case 19: Report("dialog closed"); break;
            case 22: Report("sign-in error", value); break;
        }
    }

    private static void SignedIn()
    {
        _signedIn = true;
        ListenForShortcuts();
        Report("signed in");
        // The window can have got its size while the sign-in was under way.
        Win32.SetTimer(_window, ResizeTimer, ResizeDelay, 0);
    }

    /// <summary>Gives the remote desktop the size of the window, if it does not have it.</summary>
    private static void Follow()
    {
#if FASTREMOTE_CHECKS
        if (_keepSize) return;
#endif
        if (Resizes.Next(Wanted()) is not { } size) return;
        // Right after the sign-in the control can refuse, or take it and do nothing. So look again a little later.
        Win32.SetTimer(_window, ResizeTimer, AgainDelay, 0);
        try
        {
            // One of the kinds that a refusal can come as.
#if FASTREMOTE_CHECKS
            if (_refuseSize) throw new NotImplementedException();
#endif
            _control!.Resize(size);
            Resizes.Accepted();
        }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            // Old servers refuse every time. The connection goes on, with the size it has.
        }
    }

    /// <summary>
    /// The control takes the keyboard on a thread of its own. This listens on the threads of this process that have a
    /// window of the control, and on nothing else, so keys for other programs never come by here.
    /// </summary>
    private static void ListenForShortcuts()
    {
        Listen(Win32.GetCurrentThreadId());
        Win32.EnumChildWindows(_window, &ListenToWindow, 0);
#if FASTREMOTE_CHECKS
        if (_forTests) Report("listening", Heard.Count);
#endif
    }

    private static void Listen(uint thread)
    {
        const int keyboard = 2;
        if (!Heard.Contains(thread) && Win32.SetWindowsHookEx(keyboard, &KeyPressed, 0, thread) != 0) Heard.Add(thread);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static int ListenToWindow(nint window, nint nothing)
    {
        uint process;
        var thread = Win32.GetWindowThreadProcessId(window, &process);
        if (process == Environment.ProcessId) Listen(thread);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static nint KeyPressed(int code, nint key, nint details)
    {
        if (code != 0 || !IsReserved((int)key)) return Win32.CallNextHookEx(0, code, key, details);
        // The highest bit is set when the key goes up. The remote computer sees neither.
        // Ctrl+Alt+Break is only kept from the control, which has a full screen of its own on it. The program registers it.
        if ((details & 0x80000000) == 0 && key != 0x03) Report("shortcut", (int)key, Win32.GetKeyState(0x10) < 0 ? 1 : 0);
        return 1;
    }

    /// <summary>The few shortcuts that stay with this program while the remote screen has the keyboard.</summary>
    private static bool IsReserved(int key)
    {
        // Break is what the Pause key sends while Ctrl is down: with Alt it is Remote Desktop's own key for full screen.
        const int control = 0x11, shift = 0x10, alt = 0x12, k = 0x4B, tab = 0x09, broken = 0x03;
        static bool down(int which) => Win32.GetKeyState(which) < 0;
        return down(control) && (down(alt) ? key == broken : key == k && down(shift) || key == tab);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static nint Procedure(nint window, uint message, nint w, nint l)
    {
        try
        {
            switch (message)
            {
                case Win32.WM_APP:
                    while (Commands.TryDequeue(out var command))
                    {
                        // Also when the connection failed before the control got the password.
                        try { Obey(command); }
                        finally { command.Settings?.Wipe(); }
                    }
                    return 0;
                case Win32.WM_SIZE when _control is not null:
                    (_width, _height) = ((short)(l & 0xFFFF), (short)(l >> 16 & 0xFFFF));
                    if (_width <= 0 || _height <= 0) return 0;
                    Win32.SetWindowPos(_control.Window, 0, 0, 0, _width, _height, 0x10 | 0x4);
                    Win32.SetTimer(window, ResizeTimer, ResizeDelay, 0);
                    return 0;
                case Win32.WM_TIMER when w == ResizeTimer:
                    Win32.KillTimer(window, ResizeTimer);
                    if (_signedIn) Follow();
                    return 0;
#if FASTREMOTE_CHECKS
                case Win32.WM_TIMER when w == SignInTimer:
                    Win32.KillTimer(window, SignInTimer);
                    SignedIn();
                    return 0;
                case Win32.WM_TIMER when w == CoverTimer:
                    MoveCover();
                    return 0;
#endif
                case Win32.WM_SETFOCUS when _control is not null:
                    Win32.SetFocus(_control.Window);
                    return 0;
                case Win32.WM_DESTROY:
                    Win32.PostQuitMessage(0);
                    return 0;
            }
        }
        catch (Exception problem) when (problem is not OutOfMemoryException)
        {
            Report("problem", problem.HResult, text: $"{problem.GetType().Name}: {problem.Message}");
            return 0;
        }
        return Win32.DefWindowProc(window, message, w, l);
    }
}

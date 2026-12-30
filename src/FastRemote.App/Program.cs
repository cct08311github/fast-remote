using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Fast.Log;
using FastRemote.Core;
using FastRemote.Rdp;

namespace FastRemote.App;

internal static partial class Program
{
#if FASTREMOTE_CHECKS
    /// <summary>Set once at the start. Without it the switches of the self-tests that leave a protection out have no effect.</summary>
    public static bool IsSelfTest { get; private set; }
#endif
    /// <summary>The records of the containers of the connections, in the folder of the list that the program works with.</summary>
    public static Containers Containers { get; private set; } = null!;
#if FASTREMOTE_CHECKS
    /// <summary>Only a self-test can have it, see <see cref="SelfTestArguments.AsksForLoopbackContainers"/>.</summary>
    public static bool LoopbackContainers { get; private set; }
#endif

    [STAThread]
    private static int Main(string[] arguments)
    {
#if FASTREMOTE_CHECKS
        var isConnection = arguments is ["--rdp-session", ..];
#else
        // The product accepts an ordinary launch or the exact child command. Reject everything else before opening data.
        var isConnection = arguments is ["--rdp-session"];
        if (!isConnection && arguments.Length != 0) return 2;
#endif
        // Only the start of the main program is timed.
        if (!isConnection) Trial.MarkStart();
        var refused = OperatingSystem.IsWindows() ? ProcessHardening.Apply(isConnection) : [];
        if (isConnection)
#if FASTREMOTE_CHECKS
            return SessionHost.Run(Console.OpenStandardInput(), Console.OpenStandardOutput(), arguments.Contains("--for-tests"));
#else
            return SessionHost.Run(Console.OpenStandardInput(), Console.OpenStandardOutput());
#endif
        Trial.RefusedProtections = refused;
#if FASTREMOTE_CHECKS
        // Started by the self-test of the file tab, for one made-up file. No window of the program and no list.
        if (OperatingSystem.IsWindows() && RecycleProbe.IsAsked(arguments)) return RecycleProbe.Probe(arguments);
        var (kind, folder) = SelfTestArguments.Read(arguments);
        // Before the list, the single instance and any window.
        if (kind == SelfTestKind.Incomplete) return 2;
        IsSelfTest = SelfTestArguments.IsSelfTest(kind, folder);
#endif
        // Before anything secret is in memory: the connection processes cannot read this process.
        if (OperatingSystem.IsWindows()) HostBook.ProcessProtected = Labels.ProtectProcess();

#if FASTREMOTE_CHECKS
        // Only for the test of the input methods, to compare: it can add this protection, never remove one.
        if (OperatingSystem.IsWindows() && arguments is ["--selftest-ime", _, "--block-legacy-ime"]) ProcessHardening.BlockExtensionPoints();

        // The self-tests show made-up hosts, and neither read nor write the person's own.
        var selfTest = folder is null ? null : Directory.CreateDirectory(folder).FullName;
        var forInput = kind == SelfTestKind.Input;
        var forSilence = kind == SelfTestKind.Silence;
        using var first = selfTest is null ? FirstInstance.Become() : null;
        if (selfTest is null && first is null) return 0;
        // Only this process writes the log. How a connection process ended is noted by the tab that it belongs to.
        if (selfTest is null) StartLog();
        Containers = new Containers(selfTest ?? HostBook.Folder, isSelfTest: selfTest is not null);
        LoopbackContainers = SelfTestArguments.AsksForLoopbackContainers(arguments);
        return AppBuilder.Configure(() => new FastRemoteApp(selfTest, forInput, forSilence, first))
#else
        using var first = FirstInstance.Become();
        if (first is null) return 0;
        StartLog();
        Containers = new Containers(HostBook.Folder);
        return AppBuilder.Configure(() => new FastRemoteApp(first))
#endif
            .UsePlatformDetect()
            .With(WindowsDrawing())
            .StartWithClassicDesktopLifetime([], ShutdownMode.OnMainWindowClose);
    }

    private static void StartLog()
    {
        // First the label, which the folder of the log then has from the start.
        if (OperatingSystem.IsWindows() && !HostBook.Protect()) return;
        if (ErrorLog.Start(HostBook.Folder, typeof(Program).Assembly.GetName().Version)) ErrorLog.CatchCrashes();
    }

    /// <summary>
    /// Drawing without the graphics card starts faster. Remote Desktop draws its own picture, so only very large screens
    /// need the card here.
    /// </summary>
    private static Win32PlatformOptions WindowsDrawing() =>
        OperatingSystem.IsWindows() && (long)GetSystemMetrics(0) * GetSystemMetrics(1) < 5_000_000
            ? new Win32PlatformOptions { RenderingMode = [Win32RenderingMode.Software] }
            : new Win32PlatformOptions { CompositionMode = [Win32CompositionMode.RedirectionSurface] };

    [LibraryImport("user32")] private static partial int GetSystemMetrics(int index);
}

/// <summary>Only one window works with the file of hosts. Starting the program again brings that window forward.</summary>
internal sealed class FirstInstance : IDisposable
{
    private readonly EventWaitHandle _show;
    private RegisteredWaitHandle? _wait;

    private FirstInstance(EventWaitHandle show) => _show = show;

    public static FirstInstance? Become()
    {
        if (!OperatingSystem.IsWindows()) return new FirstInstance(new EventWaitHandle(false, EventResetMode.AutoReset));
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\FastRemote.Show", out var isFirst);
        if (isFirst) return new FirstInstance(show);
        show.Set();
        show.Dispose();
        return null;
    }

    public void Listen(Action show) => _wait = ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(show), null, Timeout.Infinite, false);

    public void Dispose()
    {
        _wait?.Unregister(null);
        _show.Dispose();
    }
}

#if FASTREMOTE_CHECKS
internal sealed class FastRemoteApp(string? selfTest, bool forInput, bool forSilence, FirstInstance? first) : Application
#else
internal sealed class FastRemoteApp(FirstInstance first) : Application
#endif
{
    private bool _telling;
    public MainWindow? Window { get; private set; }

    private async Task Tell(MainWindow window, string title, string text)
    {
        try { await Ask.Tell(window, title, text); }
        finally { _telling = false; }
    }

    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Light;
        Styles.Add(new FluentTheme());
        Styles.AddRange(Look.Styles());
    }

    /// <summary>
    /// The containers that an earlier run left behind. Only the first instance, or a self-test with a folder of its own,
    /// gets this far. In the background, so that the window is not held up.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void CleanUpOnceShown(MainWindow window)
    {
        window.Opened += Clean;

        void Clean(object? sender, EventArgs e)
        {
            window.Opened -= Clean;
            _ = Task.Run(() =>
            {
                // What stays is tried again at the next start.
                try { AppContainer.CleanUp(Program.Containers, ControlRecord.Withdraw); }
                catch (Exception problem) when (problem is not OutOfMemoryException) { }
            });
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
#if FASTREMOTE_CHECKS
            var book = selfTest is not null ? SelfTest.Book() : HostBook.Open();
#else
            var book = HostBook.Open();
#endif
            var window = new MainWindow(book);
            first?.Listen(window.ComeForward);
            // One thing that goes wrong does not end all connections. The message has no details that could be secret.
            Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
#if FASTREMOTE_CHECKS
                if (selfTest is not null) return;
#endif
                if (e.Exception is OutOfMemoryException) return;
                e.Handled = true;
                ErrorLog.Error(Stage.Window, e.Exception);
                if (_telling) return;
                _telling = true;
                _ = Tell(window, "發生沒有預期的錯誤", $"剛才的動作沒有完成，其他連線不受影響。錯誤類型：{e.Exception.GetType().Name}");
            };
            // Also when Windows is shut down, which does not go back to Main.
            desktop.Exit += (_, _) => ErrorLog.End();
            desktop.MainWindow = Window = window;
            if (OperatingSystem.IsWindows()) CleanUpOnceShown(window);
#if FASTREMOTE_CHECKS
            if (forSilence && OperatingSystem.IsWindows()) SilentHostTest.Run(window, desktop);
            else if (selfTest is not null && OperatingSystem.IsWindows() && Environment.GetCommandLineArgs().Contains("--selftest-low")) LowSignInTest.Run(window, desktop);
            else if (selfTest is not null && !forInput && !forSilence) SelfTest.Run(window, selfTest, desktop);
            else if (selfTest is not null && OperatingSystem.IsWindows()) ImeTest.Run(window, selfTest, desktop);
            else if (selfTest is not null) window.Opened += (_, _) => desktop.Shutdown(1);
#endif
        }
        base.OnFrameworkInitializationCompleted();
    }
}

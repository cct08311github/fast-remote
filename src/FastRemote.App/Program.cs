using Fast.Log;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using FastRemote.Core;
using FastRemote.Rdp;

namespace FastRemote.App;

internal static partial class Program
{
    /// <summary>Set once at the start. Without it the switches of the self-tests that leave a protection out have no effect.</summary>
    public static bool IsSelfTest { get; private set; }

    [STAThread]
    private static int Main(string[] arguments)
    {
        var isConnection = arguments is ["--rdp-session", ..];
        // Only the start of the main program is timed.
        if (!isConnection) Trial.MarkStart();
        var refused = OperatingSystem.IsWindows() ? ProcessHardening.Apply(isConnection) : [];
        if (isConnection)
            return SessionHost.Run(Console.OpenStandardInput(), Console.OpenStandardOutput(), arguments.Contains("--for-tests"));
        Trial.RefusedProtections = refused;
        var (kind, folder) = SelfTestArguments.Read(arguments);
        // Before the list, the single instance and any window.
        if (kind == SelfTestKind.Incomplete) return 2;
        IsSelfTest = SelfTestArguments.IsSelfTest(kind, folder);
        // Before anything secret is in memory: the connection processes cannot read this process.
        if (OperatingSystem.IsWindows()) HostBook.ProcessProtected = Labels.ProtectProcess();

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
        return AppBuilder.Configure(() => new FastRemoteApp(selfTest, forInput, forSilence, first))
            .UsePlatformDetect()
            .With(WindowsDrawing())
            .StartWithClassicDesktopLifetime([], ShutdownMode.OnMainWindowClose);
    }

    private static void StartLog()
    {
        // First the label, which the folder of the log then has from the start.
        if (OperatingSystem.IsWindows()) HostBook.Protect();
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

internal sealed class FastRemoteApp(string? selfTest, bool forInput, bool forSilence, FirstInstance? first) : Application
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

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var book = selfTest is not null ? SelfTest.Book() : HostBook.Open();
            var window = new MainWindow(book);
            first?.Listen(window.ComeForward);
            // One thing that goes wrong does not end all connections. The message has no details that could be secret.
            Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                if (selfTest is not null || e.Exception is OutOfMemoryException) return;
                e.Handled = true;
                ErrorLog.Error(Stage.Window, e.Exception);
                if (_telling) return;
                _telling = true;
                _ = Tell(window, "發生沒有預期的錯誤", $"剛才的動作沒有完成，其他連線不受影響。錯誤類型：{e.Exception.GetType().Name}");
            };
            // Also when Windows is shut down, which does not go back to Main.
            desktop.Exit += (_, _) => ErrorLog.End();
            desktop.MainWindow = Window = window;
            if (forSilence && OperatingSystem.IsWindows()) SilentHostTest.Run(window, desktop);
            else if (selfTest is not null && OperatingSystem.IsWindows() && Environment.GetCommandLineArgs().Contains("--selftest-low")) LowSignInTest.Run(window, desktop);
            else if (selfTest is not null && !forInput && !forSilence) SelfTest.Run(window, selfTest, desktop);
            else if (selfTest is not null && OperatingSystem.IsWindows()) ImeTest.Run(window, selfTest, desktop);
            else if (selfTest is not null) window.Opened += (_, _) => desktop.Shutdown(1);
        }
        base.OnFrameworkInitializationCompleted();
    }
}

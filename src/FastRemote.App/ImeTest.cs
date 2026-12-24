using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FastRemote.Core;

namespace FastRemote.App;

/// <summary>
/// Opens the places where a person types and says what arrives there. The program that started it types with real keys, as
/// an input method needs, and says when it is done. No network. All it writes is plain ASCII: text goes as code numbers.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class ImeTest
{
    private const string Expected = "\u4E2D\u6587";

    public static async void Run(MainWindow window, string folder, IClassicDesktopStyleApplicationLifetime desktop)
    {
        var (processKeys, starts, compositions, characters, keys) = (0, 0, 0, 0, 0);
        var hooked = new HashSet<TopLevel>();
        var code = 0;
        try
        {
            window.WindowState = WindowState.Maximized;
            window.Activate();
            await Settle(1500);
            Policies();

            // The name and the note of a new host, in the dialog that the button opens.
            var add = window.GetVisualDescendants().OfType<Button>().Single(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "新增主機"));
            await Click(add);
            var dialog = await Appears(() => desktop.Windows.OfType<HostWindow>().FirstOrDefault());
            await Settle(800);
            TextBox Box(string name) => dialog.GetVisualDescendants().OfType<TextBox>().Single(b => AutomationProperties.GetName(b) == name);
            var name = Box("名稱");
            await Try("name", dialog, () => name.Text ?? "", () => name.Text = "");
            var note = Box("備註");
            await Click(note);
            await Try("note", dialog, () => note.Text ?? "", () => note.Text = "");
            dialog.Close();
            window.Activate();
            await Settle(800);

            // Without hosts, so that an Enter that reaches the search cannot connect to anything.
            var shell = window.Book.Now.Hosts.First(h => h.Protocol == Protocol.Ssh);
            window.Book.Change(i => i with { Hosts = [] });
            await Stage("search");
            await Appears(() => window.SearchBox.IsVisible ? window.SearchBox : null);
            await Settle(500);
            var search = window.SearchBox.GetVisualDescendants().OfType<TextBox>().Single();
            await Try("search", window.SearchBox, () => search.Text ?? "", () => search.Text = "");
            window.SearchBox.Hide();
            window.Activate();

            // A terminal that is connected to nothing. What it would send to the server is kept here.
            var tab = new SshTab(window, shell);
            window.Add(tab);
            tab.Pretend("$ ");
            var sent = "";
            tab.View.Typed = text => sent += text;
            await Settle(500);
            await Click(tab.View);
            await Try("terminal", window, () => sent, () => sent = "");
            Modules();
        }
        catch (Exception problem)
        {
            Say($"fact stopped: {problem.GetType().Name} {Ascii(problem.Message)}");
            code = 1;
        }
        foreach (var open in window.Tabs.ToArray()) window.Close(open);
        desktop.Shutdown(code);

        async Task Try(string field, Window source, Func<string> read, Action clear)
        {
            var handle = source.TryGetPlatformHandle()!.Handle;
            if (hooked.Add(source))
                Win32Properties.AddWndProcHookCallback(source, (IntPtr _, uint message, IntPtr wParam, IntPtr _, ref bool _) =>
                {
                    if (message == 0x100 && wParam == 0xE5) processKeys++;
                    else if (message == 0x100) keys++;
                    if (message == 0x10D) starts++;
                    if (message == 0x10F) compositions++;
                    if (message == 0x102) characters++;
                    return 0;
                });
            await Stage($"layout {field}");
            await Settle(300);
            State(field, handle);
            // As it is, after Shift, and after Shift once more, so that one lost key is not taken for the whole answer.
            // The mark of an input method that is not there: in every try plain characters arrive, and nothing else happens.
            var withoutInputMethod = true;
            var tries = new List<string>();
            for (var attempt = 0; attempt < 3; attempt++)
            {
                (processKeys, starts, compositions, characters, keys) = (0, 0, 0, 0, 0);
                await Stage($"{(attempt == 0 ? "type" : "shift-type")} {field}");
                await Settle(700);
                var got = read();
                // Avalonia takes most WM_CHAR messages out of the queue itself, so what arrived is read from the field.
                var (plain, chinese) = (got.Any(c => c is >= ' ' and < '\u2E80'), got.Any(c => c >= '\u2E80'));
                withoutInputMethod &= plain && !chinese && starts == 0 && compositions == 0;
                tries.Add($"{Codes(got)} (compositions started {starts})");
                Say($"fact {field}, try {attempt + 1}{(attempt == 1 ? " after Shift" : "")}: got {Codes(got)}; messages: WM_KEYDOWN={keys} VK_PROCESSKEY={processKeys} IME_STARTCOMPOSITION={starts} IME_COMPOSITION={compositions} WM_CHAR={characters}");
                State(field, handle);
                if (got == Expected) { Say($"result {field} ok"); return; }
                clear();
                await Settle(300);
            }
            Say($"result {field} {(withoutInputMethod ? "no-input-method" : "other")} {string.Join(", ", tries)}");
        }

        async Task Click(Visual target)
        {
            await Settle(200);
            var middle = target.PointToScreen(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2));
            await Stage($"click {middle.X} {middle.Y}");
            await Settle(500);
        }
    }

    private static void Say(string line) => Console.WriteLine(line);

    private static async Task Stage(string name)
    {
        Say($"stage {name}");
        await Task.Run(Console.ReadLine);
    }

    private static async Task Settle(int milliseconds)
    {
        await Task.Delay(milliseconds);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    private static async Task<T> Appears<T>(Func<T?> find) where T : class
    {
        var time = Stopwatch.StartNew();
        while (true)
        {
            if (find() is { } found) return found;
            if (time.ElapsedMilliseconds > 10000) throw new TimeoutException($"No {typeof(T).Name} appeared.");
            await Task.Delay(50);
        }
    }

    private static string Codes(string text) => text.Length == 0 ? "nothing" : string.Join(' ', text.Select(c => $"U+{(int)c:X4}"));

    private static string Ascii(string text) => string.Concat(text.Select(c => c is >= ' ' and <= '~' ? c.ToString() : $"U+{(int)c:X4}"));

    private static unsafe void Policies()
    {
        foreach (var (policy, name) in new[] { (6, "extension points"), (10, "image load") })
        {
            uint flags = 0;
            var read = GetProcessMitigationPolicy(-1, policy, &flags, sizeof(uint)) != 0;
            Say($"fact policy {policy} ({name}): {(read ? $"0x{flags:X}" : "not readable")}");
        }
    }

    /// <summary>What Windows says about the input method of the window that has the keyboard now.</summary>
    private static unsafe void State(string field, nint window)
    {
        var (focus, layout) = (GetFocus(), GetKeyboardLayout(0));
        var helper = ImmGetDefaultIMEWnd(window);
        var name = stackalloc char[100];
        var helperClass = helper == 0 ? "none" : new string(name, 0, GetClassNameW(helper, name, 100));
        var context = ImmGetContext(window);
        var state = $"keyboard layout 0x{layout:X}, ImmIsIME {ImmIsIME(layout) != 0}, window 0x{window:X}, focus 0x{focus:X}, in front {GetForegroundWindow() == window}, IME window 0x{helper:X} {helperClass}, input context 0x{context:X}";
        if (context != 0)
        {
            uint conversion = 0, sentence = 0;
            var known = ImmGetConversionStatus(context, &conversion, &sentence) != 0;
            state += $", open {ImmGetOpenStatus(context) != 0}, conversion {(known ? $"0x{conversion:X}" : "unknown")}";
            ImmReleaseContext(window, context);
        }
        Say($"fact {field}: {state}");
    }

    /// <summary>The libraries of input methods that are inside this process.</summary>
    private static void Modules()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            string[] marks = ["ime", "msctf", "textinput", "inputmethod"];
            foreach (ProcessModule module in process.Modules)
                if (module.FileName is { } path && marks.Any(m => path.Contains(m, StringComparison.OrdinalIgnoreCase)))
                    Say($"fact module {Ascii(path)}");
        }
        catch (Exception problem) when (problem is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            Say($"fact modules not listed: {problem.GetType().Name}");
        }
    }

    [LibraryImport("kernel32")] private static unsafe partial int GetProcessMitigationPolicy(nint process, int policy, void* value, nuint size);
    [LibraryImport("user32")] private static partial nint GetKeyboardLayout(uint thread);
    [LibraryImport("user32")] private static partial nint GetFocus();
    [LibraryImport("user32")] private static partial nint GetForegroundWindow();
    [LibraryImport("user32")] private static unsafe partial int GetClassNameW(nint window, char* name, int size);
    [LibraryImport("imm32")] private static partial int ImmIsIME(nint layout);
    [LibraryImport("imm32")] private static partial nint ImmGetDefaultIMEWnd(nint window);
    [LibraryImport("imm32")] private static partial nint ImmGetContext(nint window);
    [LibraryImport("imm32")] private static partial int ImmReleaseContext(nint window, nint context);
    [LibraryImport("imm32")] private static partial int ImmGetOpenStatus(nint context);
    [LibraryImport("imm32")] private static unsafe partial int ImmGetConversionStatus(nint context, uint* conversion, uint* sentence);
}

using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using FastRemote.Core;

namespace FastRemote.App;

internal sealed partial class VncTab
{
    private sealed class ViewerStream(byte[] data) : MemoryStream(data, false)
    {
        public readonly MemoryStream Written = new();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken stop = default) =>
            Written.WriteAsync(buffer, stop);

        protected override void Dispose(bool disposing)
        {
            if (disposing) Written.Dispose();
            base.Dispose(disposing);
        }
    }

    // Check the actual view with a two-pixel desktop. Neither a server nor the system clipboard is involved.
    public static async Task CheckViewer(MainWindow window, Tab previous, Action<bool, string> require,
        Action<Window, string> save, Func<int, Task> settle)
    {
        var before = window.Book.Now;
        var host = before.Hosts.First(h => h.Protocol == Protocol.Vnc);
        var tab = new VncTab(window, host);
        using var visit = new Visit(host, secure: false, production: true);
        window.Add(tab);
        try
        {
            tab.Connect();
            require(tab.State == TabState.Ended && tab.CardText.Contains("選擇 VNC") && tab._visit is null, "VNC started by itself.");
            foreach (var secure in new[] { true, false })
            {
                var signIn = new VncWindow(host, secure);
                try
                {
                    signIn.Show(window);
                    await settle(150);
                    var labels = signIn.GetVisualDescendants().OfType<TextBlock>();
                    require(!signIn.GetVisualDescendants().OfType<Button>().Any(b => b.IsDefault), "A VNC sign-in has a default button.");
                    require(labels.Any(t => t.Text?.Contains(secure ? "透過 SSH" : "未加密") == true), "Missing VNC transport label.");
                    save(signIn, secure ? "viewer-ssh" : "viewer-direct");
                }
                finally { signIn.Close(); }
            }
            var options = new OptionsWindow(window, host);
            try
            {
                options.Show(window);
                await settle(150);
                require(options.GetVisualDescendants().OfType<ComboBox>().Count() == 1, "Unexpected VNC settings.");
                save(options, "viewer-options");
            }
            finally { options.Close(); }

            using var wire = new ViewerStream([
                .. "RFB 003.003\n"u8, 0, 0, 0, 2, .. RandomNumberGenerator.GetBytes(16), 0, 0, 0, 0,
                0, 2, 0, 1, .. new byte[20],
                0, 0, 0, 1, 0, 0, 0, 0, 0, 2, 0, 1, 0, 0, 0, 0, 202, 154, 52, 0, 103, 66, 28, 0,
            ]);
            var stop = visit.Stop.Token;
            byte[] sample = [.. Enumerable.Range(0, 8).Select(_ => (byte)RandomNumberGenerator.GetInt32(33, 125))];
            using var session = await VncSession.Open(wire, sample, stop);
            require((await session.Read(false, stop)).Notice == VncNotice.Frame, "The VNC frame was missed.");
            var start = (int)wire.Written.Length;
            tab._visit = visit;
            tab.Display(visit);
            tab._view.Present(session.Frame);
            window.Activate();
            window.Select(tab);
            await settle(200);
            tab.ReturnHere();
            tab.TakeKeyboard();
            await settle(100);
            require(tab._view.IsFocused && tab._view.Bounds.Width > 0 && tab._view.Bounds.Height > 0, "VNC did not take focus.");
            require(tab._transport.Text?.Contains("未加密") == true && tab._send.IsEnabled && !tab._receive.IsEnabled, "Wrong VNC sharing state.");
            var warning = ListCommands.DeleteWarning(window, [previous.Host.Id, host.Id]);
            require(warning.Contains("VNC 連線會停止") && warning.Contains("已連上的 RDP 和 SSH 不會中斷")
                && !ListCommands.DeleteWarning(window, [previous.Host.Id]).Contains("VNC"), "Removing hosts does not distinguish the selected VNC connection.");
            save(window, "viewer-frame");
            void Press(Key key) => tab._view.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });
            tab._view.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "中" });
            Press(Key.LeftShift);
            Press(Key.Left);
            tab.MayHaveKeyboard(false);
            Press(Key.Right);
            var writing = visit.Input.Send(session, () => visit.CanShare, stop);
            visit.Received = "example";
            window.Book.Change(i => i.WithHostOptions(host.Id, [o => o with { Clipboard = false }]));
            require(!visit.CanShare && visit.Received is null && !tab._send.IsEnabled && !tab._receive.IsEnabled, "VNC did not stop sharing.");
            tab.Stop();
            try { await writing.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            byte[] expected = [
                4, 1, 0, 0, 1, 0, 0x4e, 0x2d, 4, 0, 0, 0, 1, 0, 0x4e, 0x2d,
                4, 1, 0, 0, 0, 0, 0xff, 0xe1, 4, 1, 0, 0, 0, 0, 0xff, 0x51,
                4, 0, 0, 0, 0, 0, 0xff, 0x51, 4, 0, 0, 0, 0, 0, 0xff, 0xe1,
            ];
            require(wire.Written.ToArray().AsSpan(start).SequenceEqual(expected), "VNC text, keys or key release did not match.");
            tab._visit = null;
            tab.Connect();
            window.Book.Change(i => i with
            {
                Hosts = [.. i.Hosts.Select(h => h.Id == host.Id ? h with { Protocol = Protocol.Ssh } : h)],
            });
            // Check the transport guard directly. The test must never start a connection.
            require(!tab.StillVnc() && window.TabOf(host) is null, "A stale VNC choice opened another protocol.");
        }
        finally
        {
            window.Close(tab);
            tab._visit = null;
            window.Book.Change(_ => before);
            window.Select(previous);
        }
    }
}

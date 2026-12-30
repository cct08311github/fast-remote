using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;

namespace FastRemote.App;

/// <summary>
/// Puts what a server wrote on the clipboard, from a terminal or from the result of a command, marked so that Windows keeps
/// it out of the clipboard history and does not send it to other computers. It can hold anything that the server has.
/// </summary>
internal static class MarkedCopy
{
    /// <summary>Also Ctrl+C and the menu of a text that shows what a server wrote leave the mark.</summary>
    public static SelectableTextBlock Watch(SelectableTextBlock block)
    {
        block.CopyingToClipboard += async (_, e) =>
        {
            e.Handled = true;
            await Put(block, block.SelectedText);
        };
        return block;
    }

    /// <summary>The same for a box, which can also be cut from.</summary>
    public static TextBox Watch(TextBox box)
    {
        box.CopyingToClipboard += async (_, e) =>
        {
            e.Handled = true;
            await Put(box, box.SelectedText);
        };
        box.CuttingToClipboard += async (_, e) =>
        {
            e.Handled = true;
            var text = box.SelectedText;
            // Taken out only once it is on the clipboard, and when the same is still chosen.
            if (await Put(box, text) && !box.IsReadOnly && box.SelectedText == text) box.SelectedText = "";
        };
        return box;
    }

    internal static DataTransferItem ForClipboard(string text)
    {
        var item = DataTransferItem.CreateText(text);
        if (OperatingSystem.IsWindows())
        {
            // Present at all for the first, a number 0 for the other two.
            foreach (var name in new[] { "ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
                item.Set(DataFormat.CreateBytesPlatformFormat(name), new byte[4]);
        }
        return item;
    }

    public static async Task<bool> Put(Control from, string text)
    {
#if FASTREMOTE_CHECKS
        if (Program.IsSelfTest) return false;
#endif
        if (text.Length == 0 || TopLevel.GetTopLevel(from)?.Clipboard is not { } clipboard) return false;
        var data = new DataTransfer();
        data.Add(ForClipboard(text));
        try { await clipboard.SetDataAsync(data); }
        catch (Exception problem) when (problem is System.Runtime.InteropServices.COMException or TimeoutException) { return false; }
        return true;
    }
}

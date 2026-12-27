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
    public static async Task<bool> Put(Control from, string text)
    {
        if (text.Length == 0 || TopLevel.GetTopLevel(from)?.Clipboard is not { } clipboard) return false;
        var item = DataTransferItem.CreateText(text);
        if (OperatingSystem.IsWindows())
        {
            // Present at all for the first, a number 0 for the other two.
            foreach (var name in new[] { "ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
                item.Set(DataFormat.CreateBytesPlatformFormat(name), new byte[4]);
        }
        var data = new DataTransfer();
        data.Add(item);
        try { await clipboard.SetDataAsync(data); }
        catch (Exception problem) when (problem is System.Runtime.InteropServices.COMException or TimeoutException) { return false; }
        return true;
    }
}

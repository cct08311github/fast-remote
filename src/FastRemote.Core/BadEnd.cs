namespace FastRemote.Core;

/// <summary>
/// The status of the tab of a connection that did not end well. In all four the program itself ended it, or its process
/// stopped by itself; a check must take each of them for a bad end.
/// </summary>
public static class BadEnd
{
    public const string Stopped = "停止運作";
    public const string Misbehaved = "行為異常";
    public const string NoRoom = "視窗放不下";
    public const string Unseen = "無法確認識別列";

    public static bool Is(string? detail) => detail is Stopped or Misbehaved or NoRoom or Unseen;
}

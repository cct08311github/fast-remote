namespace FastRemote.Core;

/// <summary>How fast a transfer goes, from what it has done at some moments.</summary>
public sealed class TransferPace
{
    private const long Window = 3000;
    private readonly Queue<(long At, long Done)> _seen = new();
    private (long At, long Done)? _last;
    private long? _first;

    /// <param name="milliseconds">A clock that only goes forward.</param>
    /// <param name="done">All the bytes that are done at that moment.</param>
    public void Add(long milliseconds, long done)
    {
        _first ??= milliseconds;
        _last = (milliseconds, done);
        _seen.Enqueue(_last.Value);
        // One from before the last three seconds stays, to measure from.
        while (_seen.Count > 2 && _seen.ElementAt(1).At <= milliseconds - Window) _seen.Dequeue();
    }

    public double? BytesPerSecond =>
        _last is { } last && _seen.TryPeek(out var from) && last.At > from.At ? Math.Max(0, last.Done - from.Done) * 1000.0 / (last.At - from.At) : null;

    /// <summary>Only after three seconds: a guess from less jumps about.</summary>
    public TimeSpan? Left(long total) =>
        _last is { } last && last.At - _first >= Window && BytesPerSecond is > 0 and var speed && total > last.Done
            ? TimeSpan.FromSeconds(Math.Min((total - last.Done) / speed, 100 * 3600)) : null;

    public static string Speed(double bytesPerSecond) => $"{FileList.Size((long)bytesPerSecond)}/秒";

    public static string Remaining(TimeSpan left)
    {
        var seconds = (long)Math.Ceiling(left.TotalSeconds);
        return seconds < 60 ? $"剩 {seconds} 秒" : seconds < 3600 ? $"剩 {seconds / 60} 分 {seconds % 60} 秒" : $"剩 {seconds / 3600} 小時 {seconds % 3600 / 60} 分";
    }

    public static string Amount(long done, long total) => $"{FileList.Size(done)} / {FileList.Size(total)}";

    public static int Percent(long done, long total) => total <= 0 ? 0 : (int)Math.Clamp(done * 100.0 / total, 0, 100);
}

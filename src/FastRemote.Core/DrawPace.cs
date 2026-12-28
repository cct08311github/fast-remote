namespace FastRemote.Core;

/// <summary>
/// When a view may be drawn again. Drawing goes before input in the thread of the window, so when output comes without end
/// and drawing is slow, drawing must leave time between for what the person does.
/// </summary>
public static class DrawPace
{
    /// <summary>Never more often than about 60 times a second.</summary>
    public static readonly TimeSpan Shortest = TimeSpan.FromSeconds(1.0 / 60);
    /// <summary>One drawing that was slow for another reason, such as a computer that slept, must not stop the screen for long.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// The soonest moment at which the next drawing may begin: after one that began at <paramref name="began"/> and took
    /// <paramref name="took"/> there is at least as much time again without drawing. A moment in the past means at once.
    /// </summary>
    public static TimeSpan Next(TimeSpan began, TimeSpan took) => began + TimeSpan.FromTicks(Math.Clamp(2 * took.Ticks, Shortest.Ticks, Longest.Ticks));
}

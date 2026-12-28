namespace FastRemote.Core;

/// <summary>What the line across the top of the main window says.</summary>
public static class BannerRule
{
    /// <summary>
    /// A list that cannot be used comes before all else, and a list that was changed by another program before what is
    /// left in an old file. That the list is not protected comes last: it is added, and pushes nothing out.
    /// </summary>
    /// <returns>Null when there is nothing to say.</returns>
    public static string? Text(string? problem, string? doubted, string? notice, string? exposed)
    {
        var first = problem ?? (doubted is null ? notice : notice is null ? doubted : $"{doubted}\n{notice}");
        return first is null ? exposed : exposed is null ? first : $"{first}\n{exposed}";
    }
}

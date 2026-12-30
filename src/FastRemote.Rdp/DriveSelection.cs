namespace FastRemote.Rdp;

/// <summary>The list that the control has just rescanned with new drives off.</summary>
internal interface IDriveList
{
    int Count { get; }
    string Name(int index);
    void Set(int index, bool selected);
    bool Get(int index);
}

// Fixed failure categories only. The Windows check must not log actual drive names or paths.
internal enum DriveStop
{
    InvalidRequest, DynamicWrite, DynamicRead, DynamicOn, Collection, MissingCollection, Rescan, Count, CountRange,
    ByIndex, Name, EmptyName, NameFormat, Duplicate, Unavailable, NoDrives, Read, Select, Clear, StillSelected,
    CountChanged, NameChanged, StateMismatch, FlagOne, FlagOther,
#if FASTREMOTE_CHECKS
    NameAllNull, NamePaddedRoot, NamePadded, NameInnerNull, NameSpaced, NameEndsWithDrive, NameStartsWithDrive,
    NameDriveAndLabel, NameDriveAndPath, NameNetwork, NameNoColon,
#endif
}

internal sealed class DriveError(DriveStop step, int result = 0) : Exception
{
    internal DriveStop Step => step;
    internal int Result => result;
}

internal static class DriveSelection
{
    internal static InvalidDataException Stop(DriveStop step, int result = 0) =>
        new("Drive selection could not be verified.", new DriveError(step, result));

    // The exact form used by HostOptions.Drives. No wildcards, paths, duplicates or case conversion on the wire.
    public static bool Valid(string? letters)
    {
        if (letters is null || letters.Length > 26) return false;
        for (var i = 0; i < letters.Length; i++)
            if (letters[i] is < 'A' or > 'Z' || i > 0 && letters[i] <= letters[i - 1]) return false;
        return true;
    }

#if FASTREMOTE_CHECKS
    // Identify only the form the control used. Never send a drive name, a label, a path or a machine identifier.
    private static DriveStop NameProblem(string name)
    {
        var end = name.AsSpan().TrimEnd('\0');
        if (end.IsEmpty) return DriveStop.NameAllNull;
        if (end.Length != name.Length)
            return end is [_, ':'] or [_, ':', '\\'] ? DriveStop.NamePaddedRoot : DriveStop.NamePadded;
        if (end.Contains('\0')) return DriveStop.NameInnerNull;
        if (end.Length != end.Trim().Length) return DriveStop.NameSpaced;
        if (end is [.., '(', var after, ':', ')'] && char.IsAsciiLetter(after)) return DriveStop.NameEndsWithDrive;
        if (end is ['(', var before, ':', ')', ..] && char.IsAsciiLetter(before)) return DriveStop.NameStartsWithDrive;
        if (end is [var letter, ':', ' ', ..] && char.IsAsciiLetter(letter)) return DriveStop.NameDriveAndLabel;
        if (end is [var root, ':', '\\', ..] && char.IsAsciiLetter(root)) return DriveStop.NameDriveAndPath;
        if (end is ['\\', '\\', ..]) return DriveStop.NameNetwork;
        if (!end.Contains(':')) return DriveStop.NameNoColon;
        return DriveStop.NameFormat;
    }
#endif

    private static char Letter(string name)
    {
        if (name.Length == 0) throw Stop(DriveStop.EmptyName);
        // The Windows control may pad a root in its BSTR. Only NULs after a complete root are padding.
        var root = name.AsSpan().TrimEnd('\0');
        if (root.IsEmpty || !char.IsAsciiLetter(root[0]) ||
            !(name.Length == 1 || root is [_, ':'] or [_, ':', '\\']))
        {
#if FASTREMOTE_CHECKS
            throw Stop(NameProblem(name));
#else
            throw Stop(DriveStop.NameFormat);
#endif
        }
        return char.ToUpperInvariant(name[0]);
    }

    // No connection follows any failure. Check the whole list again after writing: a write may affect other entries.
    public static void Apply(IDriveList drives, string letters)
    {
        if (!Valid(letters)) throw Stop(DriveStop.InvalidRequest);
        var count = drives.Count;
        if (count is < 0 or > 26) throw Stop(DriveStop.CountRange);
        Span<char> names = stackalloc char[count];
        for (var i = 0; i < count; i++)
        {
            drives.Set(i, false);
            var name = Letter(drives.Name(i));
            if (names[..i].Contains(name)) throw Stop(DriveStop.Duplicate);
            names[i] = name;
        }
        foreach (var letter in letters)
            if (!names.Contains(letter)) throw Stop(count == 0 ? DriveStop.NoDrives : DriveStop.Unavailable);
        for (var i = 0; i < count; i++)
            if (drives.Get(i)) throw Stop(DriveStop.StillSelected);
        for (var i = 0; i < count; i++)
            if (letters.Contains(names[i])) drives.Set(i, true);
        if (drives.Count != count) throw Stop(DriveStop.CountChanged);
        for (var i = 0; i < count; i++)
        {
            if (Letter(drives.Name(i)) != names[i]) throw Stop(DriveStop.NameChanged);
            if (drives.Get(i) != letters.Contains(names[i])) throw Stop(DriveStop.StateMismatch);
        }
    }
}

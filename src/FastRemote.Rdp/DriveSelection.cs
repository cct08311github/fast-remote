namespace FastRemote.Rdp;

/// <summary>The list that the control has just rescanned with new drives off.</summary>
internal interface IDriveList
{
    int Count { get; }
    string Name(int index);
    void Set(int index, bool selected);
    bool Get(int index);
}

internal static class DriveSelection
{
    // The exact form used by HostOptions.Drives. No wildcards, paths, duplicates or case conversion on the wire.
    public static bool Valid(string? letters)
    {
        if (letters is null || letters.Length > 26) return false;
        for (var i = 0; i < letters.Length; i++)
            if (letters[i] is < 'A' or > 'Z' || i > 0 && letters[i] <= letters[i - 1]) return false;
        return true;
    }

    private static char Letter(string name)
    {
        if (name.Length is < 1 or > 3 || !char.IsAsciiLetter(name[0]) || name[1..] is not ("" or ":" or ":\\"))
            throw new InvalidDataException();
        return char.ToUpperInvariant(name[0]);
    }

    // No connection follows any failure. Check the whole list again after writing: a write may affect other entries.
    public static void Apply(IDriveList drives, string letters)
    {
        if (!Valid(letters)) throw new InvalidDataException();
        var count = drives.Count;
        if (count is < 0 or > 26) throw new InvalidDataException();
        Span<char> names = stackalloc char[count];
        for (var i = 0; i < count; i++)
        {
            drives.Set(i, false);
            var name = Letter(drives.Name(i));
            if (names[..i].Contains(name)) throw new InvalidDataException();
            names[i] = name;
        }
        foreach (var letter in letters)
            if (!names.Contains(letter)) throw new InvalidDataException();
        for (var i = 0; i < count; i++)
            if (drives.Get(i)) throw new InvalidDataException();
        for (var i = 0; i < count; i++)
            if (letters.Contains(names[i])) drives.Set(i, true);
        if (drives.Count != count) throw new InvalidDataException();
        for (var i = 0; i < count; i++)
            if (Letter(drives.Name(i)) != names[i] || drives.Get(i) != letters.Contains(names[i])) throw new InvalidDataException();
    }
}

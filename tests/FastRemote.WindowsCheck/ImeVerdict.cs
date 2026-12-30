namespace FastRemote.WindowsCheck;

/// <summary>What the plain edit box of Windows got. Broken: the check itself did not work there.</summary>
internal enum Box { Chinese, NoChinese, Broken }

/// <summary>What the program got. Broken: it failed for another reason than the input method.</summary>
internal enum Typed { Chinese, NoChinese, Broken }

internal enum Verdict { Passed, Failed, Inconclusive }

/// <summary>The answer of the input method check. No calls to Windows, so that all combinations can be tried anywhere.</summary>
internal static class ImeVerdict
{
    // The release job must distinguish an unavailable input method from success and from a failed check.
    public static int ExitCode(Verdict verdict) => verdict switch
    {
        Verdict.Passed => 0,
        Verdict.Inconclusive => 3,
        _ => 1,
    };

    public static Verdict Decide(Box box, Typed program)
    {
        if (box == Box.Broken || program == Typed.Broken) return Verdict.Failed;
        // Without an input method that works on this computer, the program cannot be judged.
        if (box == Box.NoChinese) return Verdict.Inconclusive;
        return program == Typed.Chinese ? Verdict.Passed : Verdict.Failed;
    }

    /// <summary>
    /// From what the program said of each field: "ok", or else the characters that arrived, as code numbers. A field that
    /// was not reached, or that never got a single character, is a fault of the program or of the check.
    /// </summary>
    public static Typed Program(IReadOnlyDictionary<string, string> said, IReadOnlyList<string> fields)
    {
        if (fields.Any(field => !said.TryGetValue(field, out var what) || (what != "ok" && !what.Contains("U+", StringComparison.Ordinal)))) return Typed.Broken;
        return fields.All(field => said[field] == "ok") ? Typed.Chinese : Typed.NoChinese;
    }

    /// <summary>Tries every combination. Gives the ones that are wrong.</summary>
    public static List<string> Test()
    {
        var wrong = new List<string>();
        (Box, Typed, Verdict)[] all =
        [
            (Box.Chinese, Typed.Chinese, Verdict.Passed),
            (Box.Chinese, Typed.NoChinese, Verdict.Failed),
            (Box.Chinese, Typed.Broken, Verdict.Failed),
            (Box.NoChinese, Typed.Chinese, Verdict.Inconclusive),
            (Box.NoChinese, Typed.NoChinese, Verdict.Inconclusive),
            (Box.NoChinese, Typed.Broken, Verdict.Failed),
            (Box.Broken, Typed.Chinese, Verdict.Failed),
            (Box.Broken, Typed.NoChinese, Verdict.Failed),
            (Box.Broken, Typed.Broken, Verdict.Failed),
        ];
        if (all.Select(c => (c.Item1, c.Item2)).Distinct().Count() != Enum.GetValues<Box>().Length * Enum.GetValues<Typed>().Length) wrong.Add("Not all combinations are in the table.");
        foreach (var (box, program, verdict) in all)
            if (Decide(box, program) != verdict) wrong.Add($"{box}, {program}: {Decide(box, program)} instead of {verdict}");

        string[] fields = ["a", "b"];
        const string letters = "no-input-method U+0035 U+006A (compositions started 0)";
        const string nothing = "other nothing (compositions started 0), nothing (compositions started 0)";
        (string? A, string? B, Typed Typed)[] programs =
        [
            ("ok", "ok", Typed.Chinese),
            ("ok", letters, Typed.NoChinese),
            (letters, letters, Typed.NoChinese),
            ("ok", nothing, Typed.Broken),
            (letters, nothing, Typed.Broken),
            ("ok", null, Typed.Broken),
            (null, null, Typed.Broken),
        ];
        foreach (var (a, b, typed) in programs)
        {
            var said = new Dictionary<string, string>();
            if (a is not null) said["a"] = a;
            if (b is not null) said["b"] = b;
            if (Program(said, fields) != typed) wrong.Add($"{a ?? "not reached"} and {b ?? "not reached"}: {Program(said, fields)} instead of {typed}");
        }
        return wrong;
    }
}

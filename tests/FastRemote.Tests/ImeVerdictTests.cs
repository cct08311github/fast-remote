using FastRemote.WindowsCheck;
using Xunit;

namespace FastRemote.Tests;

public sealed class ImeVerdictTests
{
    [Fact]
    public void All_plain_box_and_application_outcomes_are_checked()
    {
        Assert.Empty(ImeVerdict.Test());
    }

    [Fact]
    public void Only_a_working_input_method_and_all_four_fields_can_pass()
    {
        string[] fields = ["name", "note", "search", "terminal"];
        var said = fields.ToDictionary(field => field, _ => "ok");
        Verdict Result(Box box) => ImeVerdict.Decide(box, ImeVerdict.Program(said, fields));

        Assert.Equal(0, ImeVerdict.ExitCode(Result(Box.Chinese)));
        Assert.Equal(Verdict.Inconclusive, Result(Box.NoChinese));
        Assert.Equal(3, ImeVerdict.ExitCode(Result(Box.NoChinese)));
        Assert.Equal(1, ImeVerdict.ExitCode(Result(Box.Broken)));
        foreach (var field in fields)
        {
            said[field] = "letters U+0035";
            Assert.Equal(1, ImeVerdict.ExitCode(Result(Box.Chinese)));
            Assert.Equal(3, ImeVerdict.ExitCode(Result(Box.NoChinese)));
            said.Remove(field);
            Assert.Equal(1, ImeVerdict.ExitCode(Result(Box.NoChinese)));
            said[field] = "ok";
        }
    }
}

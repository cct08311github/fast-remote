using System.Text;
using FastRemote.WindowsCheck;
using Xunit;

namespace FastRemote.Tests;

public sealed class ReleaseVerdictTests
{
    private static readonly byte[] Checks = [0, .. "--for-tests"u8, .. Encoding.Unicode.GetBytes("--selftest")];

    [Fact]
    public void Both_switches_must_be_found_in_the_checks_build_and_neither_in_the_release()
    {
        Assert.Null(ReleaseVerdict.Wrong("--rdp-session"u8, Checks));
        Assert.NotNull(ReleaseVerdict.Wrong([], Checks));
        Assert.NotNull(ReleaseVerdict.Wrong(Checks, Checks));
        Assert.NotNull(ReleaseVerdict.Wrong("program"u8, []));
        Assert.NotNull(ReleaseVerdict.Wrong("program"u8, "--selftest"u8));
        Assert.NotNull(ReleaseVerdict.Wrong("program"u8, "--for-tests"u8));
    }

    [Theory]
    [InlineData("--selftest")]
    [InlineData("--selftest-ime")]
    [InlineData("--selftest-bin")]
    [InlineData("--for-tests")]
    public void Either_encoding_also_between_other_bytes_is_rejected(string argument)
    {
        Assert.NotNull(ReleaseVerdict.Wrong([0xff, .. Encoding.UTF8.GetBytes(argument), 0xfe], Checks));
        Assert.NotNull(ReleaseVerdict.Wrong([0xff, .. Encoding.Unicode.GetBytes(argument), 0xfe], Checks));
    }
}

using System.Text;
using FastRemote.Rdp;
using Xunit;

namespace FastRemote.Tests;

public sealed class PipeTests
{
    private const string Made = "made-up 密碼 p@ss";

    private static SessionCommand Connect(string account = "account-42") => new("connect")
    {
        Settings = new ConnectionSettings { Host = "192.0.2.7", User = "made-up", AccountId = account, ProtectedPassword = [211, 212, 213] },
    };

    private static byte[] Utf16(string text) => Encoding.Unicode.GetBytes(text);

    private static MemoryStream Written(params SessionCommand[] commands)
    {
        var pipe = new MemoryStream();
        foreach (var command in commands) Assert.Null(CommandPipe.Write(pipe, command, (_, _) => Utf16(Made)));
        return new MemoryStream(pipe.ToArray());
    }

    [Fact]
    public void The_password_goes_behind_the_line_and_the_encrypted_one_does_not_go_at_all()
    {
        var bytes = Written(Connect()).ToArray();
        var line = Encoding.UTF8.GetString(bytes, 0, Array.IndexOf(bytes, (byte)'\n'));
        Assert.DoesNotContain("p@ss", line);
        Assert.DoesNotContain("account-42", line);
        Assert.DoesNotContain(Convert.ToBase64String([211, 212, 213]), line);
        Assert.Equal(Utf16(Made), bytes[(Array.IndexOf(bytes, (byte)'\n') + 1)..]);
    }

    [Fact]
    public void The_reader_takes_exactly_one_command_at_a_time()
    {
        var pipe = Written(Connect(), new SessionCommand("ping"), Connect(), new SessionCommand("exit"));
        var first = CommandPipe.Read(pipe)!;
        Assert.Equal(("connect", "192.0.2.7", Made), (first.Do, first.Settings!.Host, Encoding.Unicode.GetString(first.Settings.Password!)));
        Assert.Null(first.Settings.ProtectedPassword);
        Assert.Equal("ping", CommandPipe.Read(pipe)!.Do);
        Assert.Equal(Made, Encoding.Unicode.GetString(CommandPipe.Read(pipe)!.Settings!.Password!));
        Assert.Equal("exit", CommandPipe.Read(pipe)!.Do);
        Assert.Null(CommandPipe.Read(pipe));
    }

    [Fact]
    public void The_opened_password_is_wiped_after_it_went_out_and_when_the_pipe_breaks()
    {
        foreach (var pipe in new Stream[] { new MemoryStream(), new Broken() })
        {
            var opened = Utf16(Made);
            var (asked, account) = (0, "");
            var problem = Record.Exception(() => CommandPipe.Write(pipe, Connect(), (_, id) => { (asked, account) = (asked + 1, id); return opened; }));
            Assert.Equal(pipe is Broken, problem is IOException);
            Assert.Equal((1, "account-42"), (asked, account));
            Assert.All(opened, b => Assert.Equal(0, b));
        }
    }

    [Fact]
    public void A_password_that_does_not_open_is_reported_and_nothing_goes_out()
    {
        var pipe = new MemoryStream();
        var refused = new InvalidOperationException("The data is not valid.");
        var report = CommandPipe.Write(pipe, Connect(), (_, _) => throw refused)!;
        Assert.Equal(("problem", refused.HResult, "InvalidOperationException: The data is not valid."), (report.Kind, report.Code, report.Text));
        Assert.Equal(0, pipe.Length);
    }

    [Fact]
    public void No_password_and_an_empty_one_stay_apart()
    {
        var none = Connect() with { Settings = Connect().Settings! with { ProtectedPassword = null, PasswordLength = 8 } };
        var pipe = new MemoryStream();
        CommandPipe.Write(pipe, none, (_, _) => throw new InvalidOperationException());
        CommandPipe.Write(pipe, Connect(), (_, _) => []);
        pipe.Position = 0;
        Assert.Null(CommandPipe.Read(pipe)!.Settings!.Password);
        Assert.Empty(CommandPipe.Read(pipe)!.Settings!.Password!);
    }

    [Fact]
    public void A_password_that_is_cut_off_is_the_end_of_the_pipe()
    {
        var bytes = Written(Connect()).ToArray();
        Assert.Null(CommandPipe.Read(new MemoryStream(bytes[..^1])));
        Assert.Null(CommandPipe.Read(new MemoryStream(bytes[..10])));
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(3)]
    [InlineData(CommandPipe.LongestPassword + 2)]
    public void A_length_that_cannot_be_is_refused(int length)
    {
        var line = ProtocolJson.Write(Connect() with { Settings = Connect().Settings! with { PasswordLength = length } });
        Assert.Throws<InvalidDataException>(() => CommandPipe.Read(new MemoryStream(Encoding.UTF8.GetBytes(line + "\n"))));
    }

    [Fact]
    public void Wiping_the_settings_zeroes_the_password()
    {
        var password = Utf16(Made);
        new ConnectionSettings { Host = "192.0.2.7", Password = password }.Wipe();
        Assert.All(password, b => Assert.Equal(0, b));
        new ConnectionSettings { Host = "192.0.2.7" }.Wipe();
    }

    [Theory]
    [InlineData("--rdp-session", "--rdp-session")]
    [InlineData("", "\"\"")]
    [InlineData("two words", "\"two words\"")]
    [InlineData(@"C:\a b\", @"""C:\a b\\""")]
    [InlineData("say \"x\"", "\"say \\\"x\\\"\"")]
    [InlineData("a\\\"b", "\"a\\\\\\\"b\"")]
    public void An_argument_is_quoted_so_that_Windows_reads_it_back(string argument, string quoted) =>
        Assert.Equal($"\"C:\\Program Files\\FastRemote\\FastRemote.exe\" {quoted}", CommandLine.For(@"C:\Program Files\FastRemote\FastRemote.exe", argument));

    [Fact]
    public void A_path_with_a_quotation_mark_is_refused() => Assert.Throws<ArgumentException>(() => CommandLine.For("a\"b"));

    private sealed class Broken : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer) => throw new IOException("The pipe is broken.");
        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("The pipe is broken.");
    }
}

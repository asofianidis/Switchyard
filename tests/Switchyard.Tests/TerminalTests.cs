using System.Text;
using Switchyard.Core.Terminal;
using static Switchyard.Tests.TestHost;

namespace Switchyard.Tests;

public class TerminalTests
{
    static Screen Show(string text, int columns = 10, int rows = 4)
    {
        var screen = new Screen(columns, rows);
        foreach (var b in Encoding.UTF8.GetBytes(text)) screen.Write([b]); // One byte at a time, as the worst case of reading.
        return screen;
    }

    [Theory]
    [InlineData("ab\r\ncd", "ab\ncd")]
    [InlineData("0123456789ab", "0123456789\nab")]
    [InlineData("0123456789\r\nab", "0123456789\nab")] // Exactly full: no empty line.
    [InlineData("1\r\n2\r\n3\r\n4\r\n5", "1\n2\n3\n4\n5")]
    [InlineData("abc\b\bX", "aXc")]
    [InlineData("abcdef\u001b[3D\u001b[K", "abc")]
    [InlineData("abcdef\r\u001b[2P", "cdef")]
    [InlineData("abc\r\u001b[2@", "  abc")]
    [InlineData("a\u001b[3;4Hb", "a\n\n   b")]
    [InlineData("a\r\nb\r\nc\u001b[2;1H\u001b[L", "a\n\nb\nc")]
    [InlineData("a\r\nb\r\nc\u001b[1;1H\u001b[M", "b\nc")]
    [InlineData("a\r\nb\r\nc\u001b[2;3r\u001b[3;1H\n-", "a\nc\n-")] // Only the region moves.
    [InlineData("shell\u001b[?1049heditor\u001b[?1049l!", "shell!")]
    [InlineData("\u001b]0;title\u0007a\u001b]52;c;eA==\u001b\\b", "ab")]
    [InlineData("\u001b(0lqk\u001b(Bq", "┌─┐q")]
    [InlineData("é日本x", "é日本x")]
    [InlineData("日本\u001b[2Dx", "日x")]
    [InlineData("a\u001b[3b", "aaaa")]
    [InlineData("abc\u001b[2J\u001b[Hx", "x")]
    public void The_screen_shows_what_a_terminal_would(string output, string expected) => Assert.Equal(expected, Show(output).ToString());

    [Fact]
    public void Colours_questions_and_sizes()
    {
        var screen = new Screen(10, 4);
        var replies = new List<string>();
        screen.Reply += replies.Add;
        screen.Write("\u001b[1;31ma\u001b[38;5;200mb\u001b[38;2;1;2;3mc\u001b[48:2::4:5:6md\u001b[0me\u001b[6n\u001b[c"u8);
        var line = screen.Line(0).ToArray();
        Assert.Equal(new CellStyle(1, -1, CellFlags.Bold), line[0].Style);
        Assert.Equal(200, line[1].Style.Foreground);
        Assert.Equal(1 << 24 | 0x010203, line[2].Style.Foreground);
        Assert.Equal(1 << 24 | 0x040506, line[3].Style.Background);
        Assert.Equal(CellStyle.Default, line[4].Style);
        Assert.Equal(["\u001b[1;6R", "\u001b[?62;22c"], replies);

        screen.Write("\r\n1\r\n2\r\n3"u8);
        screen.Resize(3, 2);
        Assert.Equal((1, 1), (screen.X, screen.Y));
        screen.Resize(10, 4);
        Assert.Equal("abcde\n1\n2\n3", screen.ToString()); // Nothing was lost.
    }

    [Theory]
    [InlineData("", MouseAction.Press, 0, null)]
    [InlineData("\u001b[?1000h", MouseAction.Press, 0, "\u001b[M #$")]
    [InlineData("\u001b[?1000h", MouseAction.Release, 2, "\u001b[M##$")]
    [InlineData("\u001b[?1000h\u001b[?1006h", MouseAction.Press, 64, "\u001b[<64;3;4M")]
    [InlineData("\u001b[?1000h\u001b[?1006h", MouseAction.Release, 2, "\u001b[<2;3;4m")]
    [InlineData("\u001b[?1000h", MouseAction.Move, 0, null)]
    [InlineData("\u001b[?1002;1006h", MouseAction.Move, 0, "\u001b[<32;3;4M")]
    [InlineData("\u001b[?1002;1006h", MouseAction.Move, 3, null)]
    [InlineData("\u001b[?1003;1006h", MouseAction.Move, 3, "\u001b[<35;3;4M")]
    [InlineData("\u001b[?1003;1006h\u001b[?1003l", MouseAction.Press, 0, null)]
    public void Programs_hear_of_the_mouse_when_they_ask(string asked, MouseAction action, int button, string? expected) =>
        Assert.Equal(expected, Show(asked).DescribeMouse(action, button, 0, 2, 3));

    [Fact]
    public void Garbage_never_breaks_it()
    {
        var random = new Random(3);
        var screen = new Screen(12, 5);
        const string alphabet = "\u001b\u001b\u001b[[[?;;0123456789999999999ABCDEFGHJKLMPSTXrhlmu@`bd\r\n\t\b日x";
        for (var i = 0; i < 200_000; i++)
        {
            screen.Write(Encoding.UTF8.GetBytes(alphabet[random.Next(alphabet.Length)].ToString()));
            if (i % 997 == 0) screen.Resize(random.Next(1, 30), random.Next(1, 12));
        }
        Assert.InRange(screen.X, 0, screen.Columns - 1);
        Assert.InRange(screen.Y, 0, screen.Rows - 1);
        _ = screen.ToString();
    }

    static string Text(TerminalSession session) { lock (session.Screen.Gate) return session.Screen.ToString(); }

    [Fact]
    public async Task A_shell_runs_in_the_folder_and_can_be_interrupted_and_restarted()
    {
        await using var host = new TestHost();
        File.WriteAllText(Path.Combine(host.Project.Path, "marker file.txt"), "");
        using var session = new TerminalSession(host.Project.Path);
        session.Fit(100, 30);
        await WaitAsync(() => session.IsRunning && Text(session).Length > 0, 60); // The prompt.
        async Task Until(string text)
        {
            var until = DateTime.UtcNow.AddSeconds(40);
            while (!Text(session).Contains(text)) { Assert.True(DateTime.UtcNow < until, $"Never showed “{text}”:\n{Text(session)}"); await Task.Delay(50); }
        }
        session.Send(OperatingSystem.IsWindows() ? "Get-ChildItem -Name; \"sum $(40+2)\"\r" : "ls; echo sum $((40+2))\r");
        await Until("sum 42");
        await Until("marker file.txt");

        session.Fit(90, 20);
        session.Send(OperatingSystem.IsWindows() ? "\"width $($Host.UI.RawUI.WindowSize.Width)\"\r" : "echo width $(stty size)\r");
        await Until(OperatingSystem.IsWindows() ? "width 90" : "width 20 90");

        session.Send(OperatingSystem.IsWindows() ? "Start-Sleep 300\r" : "sleep 300\r");
        await Task.Delay(1000);
        session.Send("\u0003");
        await Task.Delay(500);
        session.Send(OperatingSystem.IsWindows() ? "\"after $(1+1)\"\r" : "echo after $((1+1))\r");
        await Until("after 2");

        session.Send("exit\r");
        await Until("The shell has ended");
        Assert.False(session.IsRunning);
        session.Send("\r");
        await WaitAsync(() => session.IsRunning, 30);
        session.Send(OperatingSystem.IsWindows() ? "\"again $(2+1)\"\r" : "echo again $((2+1))\r");
        await Until("again 3");
    }

    [Fact]
    public void Pasted_text_cannot_end_the_paste()
    {
        using var session = new TerminalSession("nowhere");
        session.Paste("a\u001b[201~b"); // Without a shell, this only must not fail.
        Assert.False(session.IsRunning);
    }
}

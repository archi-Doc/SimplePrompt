// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Globalization;
using System.Text;
using Arc.Unit;
using SimplePrompt;

namespace xUnitTest;

/// <summary>
/// Checks what the output displays, both without a pending read and above the active input.
/// </summary>
public class OutputTest
{
    [Theory]
    [InlineData("50%", 0, "50%\r")] // Progress display
    [InlineData("5%", 0, "100%\r", "5%\r")]
    [InlineData("5%", 0, "100%", "\r5%\r")]
    [InlineData("5%", 2, "100%", "\r5%")]
    [InlineData("50%", 0, "50%", "\r")]
    [InlineData("50%", 0, "50%\r", "\r")]
    [InlineData("50%", 0, "50%\r", "\e[0m")]
    [InlineData("/", 0, "|\b", "/\b")] // Spinner
    [InlineData("ab", 2, "abc", "\b \b")]
    [InlineData("abx", 3, "abc", "\b", "x")]
    [InlineData("a       b", 9, "a\tb")]
    public void OutputDoesNotEraseItsOwnText(string expected, int left, params string[] output)
    {
        var simulator = new ConsoleSimulator(60, 10);
        simulator.WriteLine("log");
        foreach (var x in output)
        {
            simulator.Write(x);
        }

        simulator.AssertCursor("Written");
        simulator.AssertRows("log", expected, string.Empty);
        Assert.Equal((left, 1), simulator.Terminal.Cursor);

        simulator.WriteLine(string.Empty);
        simulator.AssertCursor("Next line");
        simulator.AssertRows("log", expected, string.Empty);
        Assert.Equal((0, 2), simulator.Terminal.Cursor);
    }

    [Theory]
    [InlineData("a\tb", "a       b")]
    [InlineData("\e[32m\tx\e[0m", "        x")]
    [InlineData("50%\r", "50%")]
    [InlineData("\r5%", "5%")]
    [InlineData("abc\b\bx", "axc")]
    [InlineData("\r", "")]
    [InlineData("\e[32m", "")]
    public void OutputReplacesTheRowsOfTheInput(string text, string expected)
    {
        var simulator = new ConsoleSimulator(60, 10);
        _ = simulator.Console.ReadLineAsync(new(), TestContext.Current.CancellationToken);
        simulator.Type("hello world, hello world");
        simulator.Key(ConsoleKey.LeftArrow);
        simulator.Write(text);
        simulator.AssertScreen("Written");
        simulator.AssertRows(expected, "> hello world, hello world", string.Empty);
    }

    [Fact]
    public void TabsInWrappedOutputDoNotDisplayTheInputBelow()
    {
        var simulator = new ConsoleSimulator(30, 10);
        _ = simulator.Console.ReadLineAsync(new(), TestContext.Current.CancellationToken);
        simulator.Type(new string('x', 80));
        simulator.WriteLine(new string('a', 35) + "\tb\nc\td");
        simulator.AssertScreen("Written");
        simulator.AssertRows(new string('a', 30), "aaaaa   b", "c       d", "> " + new string('x', 28), new string('x', 30), new string('x', 22), string.Empty);
    }

    [Theory]
    [InlineData("\b", 58, 0)] // The terminal has not wrapped yet.
    [InlineData("\r", 0, 0)]
    [InlineData("\t", 0, 1)] // A tab does not wrap, but the wrap is completed after the output.
    public void ControlCharactersFollowTheDeferredWrap(string character, int left, int top)
    {
        var simulator = new ConsoleSimulator(60, 10);
        simulator.Write(new string('a', 60) + character);
        simulator.AssertCursor("Written");
        simulator.AssertRows(new string('a', 60), string.Empty);
        Assert.Equal((left, top), simulator.Terminal.Cursor);
    }

    [Theory]
    [InlineData("e\u0301", 1)] // Combining mark
    [InlineData("☀", 1)]
    [InlineData("☀\uFE0F", 2)] // Displayed as an emoji
    [InlineData("☀\uFE0F\uFE0F", 2)]
    [InlineData("😀\uFE0F", 2)]
    [InlineData("❯ ✓ ▶", 5)]
    [InlineData("日本", 4)]
    public void CharactersOccupyTheirDisplayedColumns(string text, int width)
    {
        var simulator = new ConsoleSimulator(60, 10);
        simulator.Write(text + "|");
        simulator.AssertCursor("Written");
        Assert.Equal((width + 1, 0), simulator.Terminal.Cursor);
    }

    [Theory]
    [InlineData("b", 0)] // The deferred wrap is completed.
    [InlineData("e\u0301", 0)]
    [InlineData("日", 2)] // A wide character does not fit in the last column.
    [InlineData("😀", 2)]
    public void CharactersWrapAtTheRightMargin(string text, int left)
    {
        var simulator = new ConsoleSimulator(60, 10);
        simulator.Write(new string('a', 59) + text);
        simulator.AssertCursor("Written");
        Assert.Equal((left, 1), simulator.Terminal.Cursor);

        simulator.WriteLine(new string('a', 59 - left) + text);
        simulator.AssertCursor("Written with a newline");
        Assert.Equal((0, left == 0 ? 2 : 3), simulator.Terminal.Cursor);
    }

    [Fact]
    public void SurrogatePairsWrittenSeparatelyAreJoined()
    {
        var simulator = new ConsoleSimulator(60, 10);
        foreach (var c in "a😀b")
        {
            simulator.Console.Write(c);
        }

        simulator.Update();
        simulator.AssertCursor("Idle");
        Assert.Equal((4, 0), simulator.Terminal.Cursor);
        simulator.AssertRows("a😀b");

        simulator.Console.Write("😀"[0]);
        simulator.WriteLine(string.Empty); // The second half does not arrive.
        simulator.AssertCursor("Unpaired");
        Assert.Equal((0, 1), simulator.Terminal.Cursor);

        _ = simulator.Console.ReadLineAsync(new(), TestContext.Current.CancellationToken);
        simulator.Type("input");
        simulator.Console.Write("log 😀"[..5]);
        simulator.Console.Write("log 😀"[5]);
        simulator.Update();
        simulator.AssertScreen("Reading");
        Assert.Equal("log", simulator.Terminal.GetRow(1)); // Each output ends its line while a read is pending.
        Assert.Equal("😀", simulator.Terminal.GetRow(2));
        Assert.Equal("> input", simulator.Terminal.GetRow(3));
    }

    [Fact]
    public void EachUpdateIsWrittenAtOnce()
    {
        var simulator = new ConsoleSimulator(60, 20);
        _ = simulator.Console.ReadLineAsync(new() { Prompt = "Title\n> ", MultilineDelimiter = "|", InputColor = ConsoleColor.Green }, TestContext.Current.CancellationToken);
        Action[] actions =
        [
            () => simulator.Type("|abc"),
            () => simulator.Key(ConsoleKey.LeftArrow),
            () => simulator.Type("日本"),
            () => simulator.Key(ConsoleKey.Enter),
            () => simulator.Type(new string('x', 200)),
            () => simulator.WriteLine("log 1\nlog 2"),
            () => simulator.Console.WriteLine("log 3", ConsoleColor.Red),
            () => simulator.Key(ConsoleKey.Backspace),
            () => simulator.Key(ConsoleKey.U, control: true),
            () => simulator.Resize(50, 20),
            () => simulator.Console.Clear(false),
        ];

        for (var i = 0; i < actions.Length; i++)
        {
            var count = simulator.Console.RawConsole.WriteCount;
            actions[i]();
            Assert.True(simulator.Console.RawConsole.WriteCount == count + 1, $"Action {i} wrote {simulator.Console.RawConsole.WriteCount - count} times.");
            simulator.Update();
            simulator.AssertScreen($"Action {i}");
        }
    }

    [Fact]
    public void RedrawingLongMaskedInputExceedsTheWriteBuffer()
    {
        var simulator = new ConsoleSimulator(200, 50);
        _ = simulator.Console.ReadLineAsync(new() { MaskingCharacter = '*' }, TestContext.Current.CancellationToken);
        for (var i = 0; i < 8; i++)
        {
            simulator.Type(new string('a', 1000));
        }

        simulator.WriteLine("log");
        simulator.AssertScreen("Written");
        Assert.Equal("log", simulator.Terminal.GetRow(0));
        Assert.Equal(8000, Enumerable.Range(1, 49).Sum(x => simulator.Terminal.GetRow(x).Count(static c => c == '*')));
    }

    [Fact]
    public void NumbersMayExceedTheFormattingBuffer()
    {
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NaNSymbol = new string('n', 100);
        using var writer = new StringWriter(culture);
        var console = new SimpleConsole(writer);
        console.Write(double.NaN);
        console.WriteLine(float.NaN);
        Assert.Equal(200, writer.ToString().Count(static c => c == 'n'));
    }

    [Fact]
    public async Task OutputErrorsAreIgnored()
    {
        using var writer = new FailingWriter();
        var console = new SimpleConsole(writer);
        console.WriteLine("log");
        var task = console.ReadLineAsync(new(), TestContext.Current.CancellationToken);
        console.EnqueueLine("input");
        console.Process();
        Assert.Equal("input", (await task).Text);
        Assert.True(writer.Count > 0);
    }

    private sealed class FailingWriter : TextWriter
    {
        public int Count { get; private set; }

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
            => this.Fail();

        public override void Write(ReadOnlySpan<char> buffer)
            => this.Fail();

        private void Fail()
        {
            this.Count++;
            throw new IOException("The output has been closed.");
        }
    }
}

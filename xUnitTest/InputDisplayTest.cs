// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Arc.Unit;
using SimplePrompt;

namespace xUnitTest;

/// <summary>
/// Checks how prompts and input with escape sequences, control characters and combining characters are displayed and edited.
/// </summary>
public class InputDisplayTest
{
    [Theory]
    [InlineData("\e[1;32muser\e[0m> ", "user> ", 6)]
    [InlineData("\e]0;title\a$ ", "$ ", 2)]
    [InlineData("\a> ", "> ", 2)]
    [InlineData("a\tb> ", "a       b> ", 11)]
    [InlineData("日\t> ", "日      > ", 10)]
    [InlineData("x\b\v> ", "x> ", 3)] // Characters which would move the cursor are omitted.
    [InlineData("☀\uFE0F> ", "☀\uFE0F> ", 4)]
    public void PromptsOccupyTheirVisibleColumns(string prompt, string expected, int width)
    {
        var simulator = new ConsoleSimulator(60, 10);
        _ = simulator.Console.ReadLineAsync(new() { Prompt = prompt }, TestContext.Current.CancellationToken);
        simulator.Type("abc");
        simulator.Key(ConsoleKey.Home);
        simulator.Type("x");
        simulator.AssertScreen("Edited");
        simulator.AssertRows(expected + "xabc", string.Empty);
        Assert.Equal((width + 1, 0), simulator.Terminal.Cursor);

        simulator.WriteLine("log");
        simulator.AssertScreen("Redrawn");
        simulator.AssertRows("log", expected + "xabc", string.Empty);
    }

    [Fact]
    public async Task ControlCharactersInQueuedTextAreNotDisplayed()
    {
        const string Text = "a\tb\r\nc\e[31md";
        var simulator = new ConsoleSimulator(60, 10);
        var submitted = 0;
        var task = simulator.Console.ReadLineAsync(new() { SubmitHook = x => submitted++ == 0 ? null : x }, TestContext.Current.CancellationToken);
        simulator.Console.EnqueueLine(Text);
        simulator.Console.EnqueueLine(Text);
        simulator.Process();
        simulator.AssertScreen("Rejected");
        simulator.AssertRows("> abc[31md", ">", string.Empty); // Only the characters which would control the terminal are omitted.

        simulator.Process();
        simulator.AssertCursor("Submitted");
        simulator.AssertRows("> abc[31md", "> abc[31md", string.Empty);
        Assert.Equal(Text, (await task).Text);
    }

    [Fact]
    public void CombiningMarksAreDrawnWithTheirCharacter()
    {
        var simulator = new ConsoleSimulator(60, 10);
        _ = simulator.Console.ReadLineAsync(new(), TestContext.Current.CancellationToken);
        simulator.Type("e");
        simulator.Type("\u0301"); // Arrives later than its character.
        simulator.AssertScreen("Combined");
        simulator.AssertRows("> e\u0301", string.Empty);

        simulator.Key(ConsoleKey.LeftArrow);
        simulator.Type("o"); // The mark now follows another character.
        simulator.AssertScreen("Inserted");
        simulator.AssertRows("> eo\u0301", string.Empty);

        simulator.Key(ConsoleKey.Backspace);
        simulator.AssertScreen("Restored");
        simulator.AssertRows("> e\u0301", string.Empty);

        simulator.Key(ConsoleKey.Delete);
        simulator.AssertScreen("Deleted");
        simulator.AssertRows("> e", string.Empty);
    }

    [Fact]
    public void ClearingTheLineKeepsThePromptBeforeACombiningMark()
    {
        var simulator = new ConsoleSimulator(60, 10);
        _ = simulator.Console.ReadLineAsync(new() { Prompt = "?" }, TestContext.Current.CancellationToken);
        simulator.Type("\u0301abc"); // The mark is displayed with the last character of the prompt.
        simulator.AssertScreen("Typed");
        simulator.AssertRows("?\u0301abc", string.Empty);
        simulator.Key(ConsoleKey.U, control: true);
        simulator.AssertScreen("Cleared");
        simulator.AssertRows("?", string.Empty);
    }

    [Fact]
    public void VariationSelectorWidensTheSymbolBeforeIt()
    {
        var simulator = new ConsoleSimulator(60, 10);
        _ = simulator.Console.ReadLineAsync(new(), TestContext.Current.CancellationToken);
        simulator.Type("☀x");
        Assert.Equal((4, 0), simulator.Terminal.Cursor);
        simulator.Key(ConsoleKey.LeftArrow);
        simulator.Type("\uFE0F");
        simulator.AssertScreen("Widened");
        Assert.Equal((4, 0), simulator.Terminal.Cursor);
        simulator.AssertRows("> ☀\uFE0Fx", string.Empty);

        simulator.Key(ConsoleKey.LeftArrow);
        simulator.Type("😀"); // Already wide, so that the selector no longer adds a column.
        simulator.AssertScreen("Followed by another character");
        Assert.Equal((5, 0), simulator.Terminal.Cursor);

        simulator.Key(ConsoleKey.Backspace);
        simulator.AssertScreen("Restored");
        simulator.AssertRows("> ☀\uFE0Fx", string.Empty);
    }

    [Theory]
    [InlineData("☀\uFE0F")]
    [InlineData("日\u3099")]
    [InlineData("😀")]
    public void CharactersWithSeveralCodeUnitsWrapAsAWhole(string character)
    {
        var simulator = new ConsoleSimulator(30, 10);
        _ = simulator.Console.ReadLineAsync(new(), TestContext.Current.CancellationToken);
        simulator.Type(new string('a', 27) + character + "b");
        simulator.AssertScreen("Wrapped");
        simulator.AssertRows("> " + new string('a', 27), character + "b", string.Empty);

        simulator.Key(ConsoleKey.Home);
        simulator.Key(ConsoleKey.Delete); // The character fits in the first row again.
        simulator.AssertScreen("Joined");
        simulator.AssertRows("> " + new string('a', 26) + character, "b", string.Empty);

        simulator.Type("a");
        simulator.AssertScreen("Wrapped again");
        simulator.AssertRows("> " + new string('a', 27), character + "b", string.Empty);
    }

    [Fact]
    public void VerticalMovesFindTheNearestCharacter()
    {
        var simulator = new ConsoleSimulator(30, 10);
        _ = simulator.Console.ReadLineAsync(new() { MultilineDelimiter = "|" }, TestContext.Current.CancellationToken);
        simulator.Type("|");
        simulator.Key(ConsoleKey.Enter);
        simulator.Type(new string('a', 26) + "e\u0301日" + new string('b', 28) + "ccc"); // Rows: "# a..e", "日b..", "ccc"
        simulator.AssertScreen("Typed");
        Assert.Equal((3, 3), simulator.Terminal.Cursor);

        for (var i = 0; i < 4; i++)
        {
            simulator.Key(ConsoleKey.LeftArrow);
        }

        Assert.Equal((29, 2), simulator.Terminal.Cursor);
        Press(ConsoleKey.UpArrow, 28, 1); // The end of the wrapped row belongs to the next one, so the caret stays before its last character.
        Press(ConsoleKey.UpArrow, 3, 0); // The first line is shorter.
        Press(ConsoleKey.UpArrow, 3, 0);
        Press(ConsoleKey.DownArrow, 3, 1);
        Press(ConsoleKey.DownArrow, 3, 2);
        Press(ConsoleKey.DownArrow, 3, 3);
        Press(ConsoleKey.DownArrow, 3, 3);

        simulator.Key(ConsoleKey.Home);
        Assert.Equal((2, 1), simulator.Terminal.Cursor);
        Press(ConsoleKey.DownArrow, 2, 2);
        simulator.Key(ConsoleKey.LeftArrow);
        Press(ConsoleKey.UpArrow, 2, 1); // Not into the prompt

        void Press(ConsoleKey key, int left, int top)
        {
            simulator.Key(key);
            simulator.AssertScreen($"{key}, ({left}, {top})");
            Assert.Equal((left, top), simulator.Terminal.Cursor);
        }
    }

    [Fact]
    public async Task ExceptionInANestedReadRestoresTheOuterOne()
    {
        var simulator = new ConsoleSimulator(60, 10);
        var outer = simulator.Console.ReadLineAsync(new() { Prompt = "outer> " }, TestContext.Current.CancellationToken);
        simulator.Type("abc");
        simulator.Key(ConsoleKey.LeftArrow);
        var inner = simulator.Console.ReadLineAsync(
            new() { Prompt = "inner> ", KeyInputHook = static (ref ConsoleKeyInfo _) => throw new InvalidOperationException("hook") },
            TestContext.Current.CancellationToken);
        simulator.Type("x");
        await Assert.ThrowsAsync<InvalidOperationException>(() => inner);
        simulator.AssertScreen("Outer");
        simulator.AssertRows("outer> abc", "inner>", "outer> abc", string.Empty);

        simulator.Type("y");
        simulator.AssertScreen("Edited");
        simulator.Key(ConsoleKey.Enter);
        Assert.Equal("abyc", (await outer).Text);
    }

    [Fact]
    public async Task RejectedInputStaysAboveTheNextPrompt()
    {
        var simulator = new ConsoleSimulator(60, 10);
        Task<InputResult>? inner = null;
        var outer = simulator.Console.ReadLineAsync(
            new()
            {
                MultilineDelimiter = "|",
                SubmitHook = x =>
                {
                    if (x == "nest")
                    {
                        inner = simulator.Console.ReadLineAsync(new() { Prompt = "inner> " }, TestContext.Current.CancellationToken);
                    }

                    return x == "ok" ? x : null;
                },
            },
            TestContext.Current.CancellationToken);
        simulator.Type("|1");
        simulator.Key(ConsoleKey.Enter);
        simulator.Type("2|");
        simulator.Key(ConsoleKey.Enter);
        simulator.AssertScreen("Rejected");
        simulator.AssertRows("> |1", "# 2|", ">", string.Empty);

        // The hook starts another read before it rejects the input.
        simulator.Type("nest");
        simulator.Key(ConsoleKey.Enter);
        simulator.AssertScreen("Nested");
        simulator.AssertRows("> |1", "# 2|", "> nest", "inner>", string.Empty);
        simulator.Type("x");
        simulator.Key(ConsoleKey.Enter);
        Assert.True(inner is { IsCompletedSuccessfully: true, Result.Text: "x" });
        simulator.AssertScreen("Resumed");
        simulator.AssertRows("> |1", "# 2|", "> nest", "inner> x", ">", string.Empty);

        simulator.Type("ok");
        simulator.Key(ConsoleKey.Enter);
        Assert.Equal("ok", (await outer).Text);
    }

    [Fact]
    public void InputColorDoesNotExtendToThePrompt()
    {
        var simulator = new ConsoleSimulator(60, 10);
        _ = simulator.Console.ReadLineAsync(new() { InputColor = ConsoleColor.Green }, TestContext.Current.CancellationToken);
        simulator.Type("abc");
        var writer = simulator.Console.UnderlyingTextWriter;
        simulator.Console.WriteLine("log");
        Assert.Contains($"> {ConsoleHelper.GetForegroundColorEscapeCode(ConsoleColor.Green)}abc\e[0m", writer.ToString());
    }
}

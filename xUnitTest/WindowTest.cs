// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using SimplePrompt;

namespace xUnitTest;

/// <summary>
/// Checks what is displayed when the window is small or resized.
/// </summary>
public class WindowTest
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResizingWrapsTheInputAgainInPlace(bool reflow)
    {
        var simulator = new ConsoleSimulator(60, 10, reflow);
        simulator.WriteLine("log");
        _ = simulator.Console.ReadLineAsync(new() { Prompt = "Title\n> " }, TestContext.Current.CancellationToken);
        simulator.Type(new string('a', 30) + new string('b', 20));
        simulator.Key(ConsoleKey.LeftArrow);

        simulator.Resize(32, 10);
        simulator.AssertScreen("Narrowed");
        simulator.AssertRows("log", "Title", "> " + new string('a', 30), new string('b', 20), string.Empty);

        simulator.Resize(40, 12);
        simulator.AssertScreen("Widened");
        simulator.AssertRows("log", "Title", "> " + new string('a', 30) + new string('b', 8), new string('b', 12), string.Empty);

        simulator.Resize(60, 10);
        simulator.AssertScreen("Restored");
        simulator.AssertRows("log", "Title", "> " + new string('a', 30) + new string('b', 20), string.Empty);

        simulator.Type("x");
        simulator.AssertScreen("Edited");
        simulator.AssertRows("log", "Title", "> " + new string('a', 30) + new string('b', 19) + "xb", string.Empty);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ResizingToTheInputWidthKeepsTheOutputAboveIt(int lines)
    {// The terminal keeps the cursor at the end of a full row, and does not add the empty row where the caret is.
        var simulator = new ConsoleSimulator(60, 10);
        simulator.WriteLine("log");
        _ = simulator.Console.ReadLineAsync(new() { MultilineDelimiter = "|" }, TestContext.Current.CancellationToken);
        simulator.Type("|" + new string('a', 37));
        if (lines == 2)
        {
            simulator.Key(ConsoleKey.Enter);
        }

        simulator.Resize(40, 10);
        simulator.AssertScreen("Resized");
        simulator.AssertRows("log", "> |" + new string('a', 37), string.Empty, lines == 2 ? "#" : string.Empty, string.Empty);
    }

    [Fact]
    public void ResizingWhileIdleReadsTheCursor()
    {
        var simulator = new ConsoleSimulator(60, 10);
        simulator.WriteLine(new string('a', 50));
        simulator.WriteLine(new string('b', 50));
        simulator.Resize(40, 10); // The terminal wraps both lines, which moves the cursor.
        simulator.AssertCursor("Resized");
        Assert.Equal((0, 4), simulator.Terminal.Cursor);

        _ = simulator.Console.ReadLineAsync(new(), TestContext.Current.CancellationToken);
        simulator.Type("x");
        simulator.AssertScreen("Reading");
        simulator.AssertRows(new string('a', 40), new string('a', 10), new string('b', 40), new string('b', 10), "> x", string.Empty);
    }

    [Fact]
    public void ReturningToThePreviousSizeReadsTheCursor()
    {
        var simulator = new ConsoleSimulator(60, 10);
        for (var i = 0; i < 12; i++)
        {
            simulator.WriteLine($"log {i}");
        }

        _ = simulator.Console.ReadLineAsync(new(), TestContext.Current.CancellationToken);
        simulator.Type("abc");
        simulator.Terminal.Resize(60, 13, true); // Displays rows of the scrollback again.
        simulator.Terminal.Resize(60, 12, false);
        simulator.Resize(60, 10);
        simulator.AssertScreen("Resized twice");

        simulator.Terminal.Resize(60, 8, true);
        simulator.Resize(60, 10);
        simulator.AssertScreen("Returned");
        simulator.Type("d");
        simulator.AssertScreen("Edited");
        Assert.Equal("> abcd", simulator.Terminal.GetRow(simulator.Terminal.Top));
    }

    [Fact]
    public async Task ResizingArrangesReadsWaitingForANestedOne()
    {
        var simulator = new ConsoleSimulator(60, 12);
        var outer = simulator.Console.ReadLineAsync(new() { Prompt = "outer> " }, TestContext.Current.CancellationToken);
        simulator.Type(new string('a', 40));
        var inner = simulator.Console.ReadLineAsync(new() { Prompt = "inner> " }, TestContext.Current.CancellationToken);
        simulator.Type(new string('b', 40));
        simulator.AssertScreen("Nested");

        simulator.Resize(30, 12);
        simulator.AssertScreen("Resized");
        simulator.Key(ConsoleKey.Enter);
        Assert.Equal(new string('b', 40), (await inner).Text);
        simulator.AssertScreen("Returned to the outer read");
        Assert.Equal(new string('a', 17), simulator.Terminal.GetRow(simulator.Terminal.Top));
        Assert.Equal("outer> " + new string('a', 23), simulator.Terminal.GetRow(simulator.Terminal.Top - 1));

        simulator.Key(ConsoleKey.Enter);
        Assert.Equal(new string('a', 40), (await outer).Text);
    }

    [Fact]
    public void OutputDuringTheCursorQueryPostponesTheResize()
    {
        var simulator = new ConsoleSimulator(60, 10);
        _ = simulator.Console.ReadLineAsync(new(), TestContext.Current.CancellationToken);
        simulator.Type(new string('a', 50));
        var queries = 0;
        simulator.Console.CursorPositionReader = _ =>
        {
            var cursor = simulator.Terminal.Cursor;
            if (queries++ < 3)
            {// Another thread writes before the reply of the terminal is used.
                simulator.WriteLine($"log {queries}");
            }

            return cursor;
        };

        simulator.Terminal.Resize(40, 10, true);
        simulator.Console.RequestWindowAdjustment();
        for (var i = 1; i <= 4; i++)
        {
            simulator.Process();
            Assert.Equal(i, queries);
            Assert.Equal(i < 4 ? 60 : 40, simulator.Console._windowWidth);
        }

        simulator.AssertScreen("Resized");
    }

    [Fact]
    public void ContinuousOutputDoesNotPreventTheResize()
    {
        var simulator = new ConsoleSimulator(60, 10);
        simulator.Console.CursorPositionReader = _ =>
        {
            var cursor = simulator.Terminal.Cursor;
            simulator.WriteLine("log");
            return cursor;
        };

        simulator.Terminal.Resize(40, 10, true);
        simulator.Console.RequestWindowAdjustment();
        for (var i = 0; i < 20; i++)
        {
            simulator.Process();
        }

        Assert.Equal(40, simulator.Console._windowWidth);
    }

    [Fact]
    public void UnreadableWindowSizeKeepsThePreviousOne()
    {
        var simulator = new ConsoleSimulator(60, 10);
        _ = simulator.Console.ReadLineAsync(new(), TestContext.Current.CancellationToken);
        simulator.Console.WindowSizeReader = static () => null;
        simulator.Console.RequestWindowAdjustment();
        simulator.Type("abc");
        simulator.AssertScreen("Unreadable");
        Assert.Equal((60, 10), (simulator.Console._windowWidth, simulator.Console._windowHeight));
    }

    [Fact]
    public void WindowSizeHasALowerLimit()
    {
        var simulator = new ConsoleSimulator(60, 10);
        simulator.Console.WindowSizeReader = static () => (0, 0);
        simulator.Console.RequestWindowAdjustment();
        simulator.Process();
        Assert.Equal((30, 10), (simulator.Console._windowWidth, simulator.Console._windowHeight));
    }

    [Fact]
    public void OutputAboveTallInputDoesNotRepeatItsRows()
    {
        var simulator = new ConsoleSimulator(30, 10);
        _ = simulator.Console.ReadLineAsync(new(), TestContext.Current.CancellationToken);
        for (var i = 0; i < 15; i++)
        {
            simulator.Type(new string((char)('a' + i), i == 0 ? 28 : 30));
        }

        simulator.AssertScreen("Typed");
        var scrollback = simulator.Terminal.GetScrollback();
        Assert.Equal(6, scrollback.Length); // The first rows
        Assert.Equal("> " + new string('a', 28), scrollback[0]);
        simulator.WriteLine("log 0");
        simulator.WriteLine("log 1");
        simulator.AssertScreen("Written");
        Assert.Equal([.. scrollback, "log 0", "log 1"], simulator.Terminal.GetScrollback());
        Assert.Equal(new string('o', 30), simulator.Terminal.GetRow(8));
        Assert.Equal(string.Empty, simulator.Terminal.GetRow(9));
    }

    [Fact]
    public async Task ShorteningTallInputDisplaysItsFirstRowsAgain()
    {
        var simulator = new ConsoleSimulator(30, 10);
        var task = simulator.Console.ReadLineAsync(new() { MultilineDelimiter = "|", Prompt = "Title\n> " }, TestContext.Current.CancellationToken);
        simulator.Type("|first");
        simulator.Key(ConsoleKey.Enter);
        simulator.Type(new string('a', 400));
        simulator.AssertScreen("Tall");
        Assert.Contains("Title", simulator.Terminal.GetScrollback());

        simulator.Key(ConsoleKey.U, control: true);
        simulator.AssertScreen("Cleared");
        simulator.AssertRows("Title", "> |first", "#", string.Empty);

        simulator.Type("last|");
        simulator.Key(ConsoleKey.Enter);
        Assert.Equal("|first\nlast|", (await task).Text);
    }

    [Theory]
    [InlineData(1, true, false)]
    [InlineData(2, false, false)]
    [InlineData(3, true, true)]
    [InlineData(4, false, true)]
    public void RandomEditingInASmallWindow(int seed, bool reflow, bool masked)
    {// The input is often taller than the window.
        string[] characters = ["a", "b", "日", "😀", "\u0301", "☀\uFE0F"];
        for (var i = 0; i < 40; i++)
        {
            var options = new ReadLineOptions()
            {
                Prompt = "日本\n\e[32mtest\e[0m> ",
                MaskingCharacter = masked ? '*' : default,
            };

            EditRandomly((seed * 1000) + i, (10, 14), reflow, options, characters, false);
        }
    }

    [Theory]
    [InlineData(5, "> ")]
    [InlineData(6, "日本語の見出し\n> ")]
    [InlineData(7, "")]
    public void RandomResizingKeepsTheOutputAboveTheInput(int seed, string prompt)
    {// The input always fits in the window, and the terminal wraps the text again when it is resized.
        string[] characters = ["a", "b", "日", "😀"];
        for (var i = 0; i < 40; i++)
        {
            EditRandomly((seed * 1000) + i, (18, 24), true, new() { Prompt = prompt, MaxInputLength = 100 }, characters, true);
        }
    }

    private static void EditRandomly(int seed, (int Min, int Max) heights, bool reflow, ReadLineOptions options, string[] characters, bool checkLogs)
    {
        var random = new Random(seed);
        var (width, height) = (random.Next(30, 60), random.Next(heights.Min, heights.Max));
        var simulator = new ConsoleSimulator(width, height, reflow);
        options = options with
        {
            MultilineDelimiter = "|",
            CancelOnEscape = true,
            SubmitHook = _ => null, // Every submission is rejected and prompts again.
        };
        var task = simulator.Console.ReadLineAsync(options, TestContext.Current.CancellationToken);
        simulator.Process();
        simulator.Type("|");
        simulator.Key(ConsoleKey.Enter);
        var history = new List<string>();
        var logs = 0;
        for (var step = 0; step < 100; step++)
        {
            var previousScreen = simulator.Terminal.Dump();
            var action = random.Next(20);
            history.Add($"{action}");
            switch (action)
            {
                case 0:
                    simulator.Type(characters[random.Next(characters.Length)]);
                    break;
                case 1:
                case 2:
                    simulator.Type(string.Concat(Enumerable.Range(0, random.Next(100)).Select(_ => characters[random.Next(characters.Length)])));
                    break;
                case 3:
                    simulator.Type(new string('a', width - simulator.Terminal.Left)); // Fills the row.
                    break;
                case 4:
                    simulator.Type("|"); // Toggles the delimiter count of the line.
                    break;
                case 5:
                    simulator.Key(ConsoleKey.LeftArrow);
                    break;
                case 6:
                    simulator.Key(ConsoleKey.RightArrow);
                    break;
                case 7:
                    simulator.Key(ConsoleKey.UpArrow);
                    break;
                case 8:
                    simulator.Key(ConsoleKey.DownArrow);
                    break;
                case 9:
                    simulator.Key(ConsoleKey.Home);
                    break;
                case 10:
                    simulator.Key(ConsoleKey.End);
                    break;
                case 11:
                    simulator.Key(ConsoleKey.Backspace);
                    break;
                case 12:
                    simulator.Key(ConsoleKey.Delete);
                    break;
                case 13:
                    simulator.Key(ConsoleKey.U, control: true);
                    break;
                case 14:
                    if (checkLogs && simulator.Console.TryGetActiveInstance(out var instance) && instance.LineList.Count > 5)
                    {// Keep the input within the window.
                        simulator.Key(ConsoleKey.Backspace);
                    }

                    simulator.Key(ConsoleKey.Enter);
                    break;
                case 15:
                case 16:
                    simulator.WriteLine($"log {logs++}");
                    break;
                case 17: // Drag the border.
                    width = Math.Clamp(width + random.Next(-1, 2), 30, 59);
                    simulator.Resize(width, height);
                    break;
                default:
                    (width, height) = (random.Next(30, 60), random.Next(heights.Min, heights.Max));
                    simulator.Resize(width, height);
                    break;
            }

            var message = $"Seed {seed}, step {step}, actions {string.Join(",", history)}\n{previousScreen}->\n{simulator.Terminal.Dump()}";
            simulator.AssertScreen(message);
            if (checkLogs)
            {
                var rows = simulator.Terminal.GetScrollback().Concat(Enumerable.Range(0, simulator.Terminal.Height).Select(simulator.Terminal.GetRow));
                var displayedLogs = rows.Where(static x => x.StartsWith("log ", StringComparison.Ordinal)).ToArray();
                var expectedLogs = Enumerable.Range(0, logs).Select(static x => $"log {x}").ToArray();
                Assert.True(displayedLogs.SequenceEqual(expectedLogs), $"{message}: the logs are {string.Join(",", displayedLogs)}.");
            }
        }

        simulator.Key(ConsoleKey.Escape);
        Assert.True(task.IsCompletedSuccessfully && task.Result.IsCanceled);
        simulator.AssertCursor($"Seed {seed}");
    }
}

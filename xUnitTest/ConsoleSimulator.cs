// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Text;
using SimplePrompt;

namespace xUnitTest;

/// <summary>
/// A console that is independent of <see cref="SimpleConsole.Instance"/>, together with the terminal which displays its output.<br/>
/// It has no worker: each operation processes the input before it returns, so that long scenarios are fast and reproducible.
/// </summary>
internal sealed class ConsoleSimulator
{
    private readonly StringBuilder output = new();
    private readonly bool reflow;

    /// <summary>
    /// Initializes a new instance of the <see cref="ConsoleSimulator"/> class.
    /// </summary>
    /// <param name="width">The window width.</param>
    /// <param name="height">The window height.</param>
    /// <param name="reflow">Whether the terminal wraps the text again when it is resized.</param>
    public ConsoleSimulator(int width, int height, bool reflow = true)
    {
        this.reflow = reflow;
        this.Terminal = new(width, height, default);
        this.Console = new(new StringWriter(this.output))
        {
            WindowSizeReader = () => (this.Terminal.Width, this.Terminal.Height),
            CursorPositionReader = queryTerminal => queryTerminal ? this.Terminal.Cursor : null, // As on Unix
        };
        this.Process();
    }

    public SimpleConsole Console { get; }

    public VirtualTerminal Terminal { get; }

    /// <summary>
    /// Processes the queued input, and displays the output.
    /// </summary>
    public void Process()
    {
        this.Console.Process();
        this.Update();
    }

    /// <summary>
    /// Displays the output.
    /// </summary>
    public void Update()
    {
        this.Terminal.Feed(this.output.ToString());
        this.output.Clear();
    }

    /// <summary>
    /// Types the text and processes it at once.
    /// </summary>
    /// <param name="text">The text.</param>
    public void Type(string text)
    {
        foreach (var c in text)
        {
            this.Console.EnqueueKey(new(c, default, false, false, false));
        }

        this.Process();
    }

    /// <summary>
    /// Presses the key.
    /// </summary>
    /// <param name="key">The key.</param>
    /// <param name="control">Whether the Control key is pressed.</param>
    public void Key(ConsoleKey key, bool control = false)
    {
        this.Console.EnqueueKey(new(default, key, false, false, control));
        this.Process();
    }

    public void Write(string text)
    {
        this.Console.Write(text);
        this.Update();
    }

    public void WriteLine(string text)
    {
        this.Console.WriteLine(text);
        this.Update();
    }

    /// <summary>
    /// Resizes the terminal, and lets the console notice it.
    /// </summary>
    /// <param name="width">The window width.</param>
    /// <param name="height">The window height.</param>
    public void Resize(int width, int height)
    {
        this.Terminal.Resize(width, height, this.reflow);
        this.Console.RequestWindowAdjustment();
        this.Process();
    }

    /// <summary>
    /// Checks that the tracked cursor matches the terminal cursor.
    /// </summary>
    /// <param name="message">The message describing the state.</param>
    public void AssertCursor(string message)
    {
        Assert.False(this.Terminal.PendingWrap, $"{message}: the cursor was left in the deferred wrap state.");
        var tracked = (this.Console._cursorLeft, this.Console._cursorTop);
        Assert.True(this.Terminal.Cursor == tracked, $"{message}: the terminal cursor is {this.Terminal.Cursor}, but {tracked} is tracked.");
    }

    /// <summary>
    /// Checks the text of the first rows.
    /// </summary>
    /// <param name="expected">The expected rows, without trailing blanks.</param>
    public void AssertRows(params string[] expected)
    {
        var rows = Enumerable.Range(0, expected.Length).Select(this.Terminal.GetRow);
        Assert.True(expected.SequenceEqual(rows), this.Terminal.Dump());
    }

    /// <summary>
    /// Checks the cursor and what the active read displays.
    /// </summary>
    /// <param name="message">The message describing the state.</param>
    public void AssertScreen(string message)
    {
        this.AssertCursor(message);
        this.Terminal.AssertActiveRead(this.Console, message);
    }
}

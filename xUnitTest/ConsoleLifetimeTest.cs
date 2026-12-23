// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Text;
using Arc.Threading;
using Arc.Unit;
using SimplePrompt;

namespace xUnitTest;

/// <summary>
/// Tests the initialization and termination of the console, and the order of its locks.
/// </summary>
/// <param name="fixture">The shared console fixture.</param>
[Collection(SimpleConsoleTests.Name)]
public class ConsoleLifetimeTest(SimpleConsoleFixture fixture)
{
    [Fact]
    public async Task TerminationCompletesEveryRead()
    {
        await fixture.WaitForIdle();
        var group = new ExecutionRoot();
        using var writer = new StringWriter();
        var console = new SimpleConsole(writer)
        {
            CursorPositionReader = static _ => (500, 5), // Limited to the window
            WindowSizeReader = static () => (80, 20),
            ExecutionGroup = group,
        };

        try
        {
            console.Initialize();
            Assert.Equal((80, 20), (console._windowWidth, console._windowHeight));
            Assert.Equal((79, 5), (console._cursorLeft, console._cursorTop));
            Assert.NotSame(fixture.ConsoleOut, Console.Out);
            Console.Write("output");

            var outer = console.ReadLineAsync(new() { Prompt = "outer> " }, TestContext.Current.CancellationToken);
            var inner = console.ReadLineAsync(new() { Prompt = "inner> " }, TestContext.Current.CancellationToken);
            Assert.True(console.IsReadLineInProgress);
            group.RequestTermination();
            Assert.True((await SimpleConsoleFixture.WaitAny(inner)).IsTerminated);
            Assert.True((await SimpleConsoleFixture.WaitAny(outer)).IsTerminated);
            Assert.False(console.IsReadLineInProgress);

            console.ExecutionGroup = null; // The worker does not start again.
            Assert.True((await console.ReadLineAsync(new(), TestContext.Current.CancellationToken)).IsTerminated);
            Assert.Null(Console.ReadLine());
        }
        finally
        {
            Console.SetOut(fixture.ConsoleOut);
            Console.SetIn(fixture.ConsoleIn);
        }

        Assert.Same(fixture.ConsoleOut, Console.Out);
        var output = writer.ToString();
        Assert.Contains("output", output);
        Assert.Contains("outer> ", output);
        Assert.Contains("inner> ", output);
    }

    [Fact]
    public async Task TerminatedGroupCompletesTheActiveRead()
    {
        var simulator = new ConsoleSimulator(60, 10);
        var task = simulator.Console.ReadLineAsync(new(), TestContext.Current.CancellationToken);
        var group = new ExecutionRoot();
        simulator.Console.ExecutionGroup = group;
        simulator.Type("abc");
        Assert.False(task.IsCompleted);
        group.RequestTermination();
        simulator.Type("def");
        Assert.True((await task).IsTerminated);
        Assert.True((await simulator.Console.ReadLineAsync(new(), TestContext.Current.CancellationToken)).IsTerminated);
        simulator.AssertRows("> abc", string.Empty);
    }

    [Fact]
    public async Task AbortDuringAHookDoesNotCompleteTheReadTwice()
    {
        var simulator = new ConsoleSimulator(60, 10);
        var task = simulator.Console.ReadLineAsync(
            new()
            {
                SubmitHook = x =>
                {
                    simulator.Console.Abort();
                    return x;
                },
            },
            TestContext.Current.CancellationToken);
        simulator.Type("abc");
        simulator.Key(ConsoleKey.Enter);
        Assert.True((await task).IsTerminated);
        simulator.AssertCursor("Aborted");
        Assert.Equal((0, 1), simulator.Terminal.Cursor);
    }

    [Theory]
    [InlineData("WriteLine")]
    [InlineData("ReadLineAsync")]
    [InlineData("Key")]
    [InlineData("HookException")]
    [InlineData("Resize")]
    [InlineData("Clear")]
    [InlineData("ClearScreenBuffer")]
    [InlineData("Flush")]
    public async Task ConsoleOutIsLockedBeforeTheConsole(string operation)
    {// On Unix, every write to the console locks Console.Out, whereas Console.WriteLine() locks it before SimpleConsole.
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Writing to the console does not lock Console.Out on Windows.");
        Assert.SkipUnless(operation != "ClearScreenBuffer" || Console.IsOutputRedirected, "This test would clear the console it runs in.");
        await fixture.WaitForIdle();
        using var streamWriter = new ConsoleStreamWriter();
        var windowSize = (Width: 80, Height: 20);
        var console = new SimpleConsole(streamWriter)
        {
            CursorPositionReader = static _ => null,
            WindowSizeReader = () => windowSize,
        };

        if (operation != "ReadLineAsync")
        {
            var options = ReadLineOptions.SingleLine with { KeyInputHook = (ref ConsoleKeyInfo _) => operation == "HookException" ? throw new InvalidOperationException() : KeyInputHookResult.NotHandled };
            _ = console.ReadLineAsync(options, TestContext.Current.CancellationToken);
        }

        Action action = operation switch
        {
            "WriteLine" => () => console.WriteLine("text"),
            "ReadLineAsync" => () => console.ReadLineAsync(null, TestContext.Current.CancellationToken),
            "Clear" => () => console.Clear(false),
            "ClearScreenBuffer" => () => console.Clear(true),
            "Flush" => console.FlushOutput,
            _ => console.Process,
        };

        if (operation == "Resize")
        {
            windowSize = (60, 20);
            console.RequestWindowAdjustment();
        }
        else
        {
            console.EnqueueKey(new('a', ConsoleKey.A, false, false, false));
        }

        for (var i = 0; i < 2; i++)
        {
            using var entered = new ManualResetEventSlim();
            var writer = Run(() =>
            {
                lock (Console.Out)
                {
                    entered.Set();
                    Thread.Sleep(20); // The other thread waits for a lock.
                    console.WriteLine("log");
                }
            });
            entered.Wait(TestContext.Current.CancellationToken);
            var other = Run(action);
            Assert.True(await SimpleConsoleFixture.WaitAny(writer));
            Assert.True(await SimpleConsoleFixture.WaitAny(other));
            Assert.False(streamWriter.IsBlocked);
        }

        static Task<bool> Run(Action action)
            => Task.Run(() =>
            {
                action();
                return true;
            });
    }

    [Fact]
    public async Task ClearingTheScreenBufferRedrawsTheInput()
    {
        Assert.SkipUnless(Console.IsOutputRedirected, "This test would clear the console it runs in.");
        await fixture.WaitForIdle();
        fixture.Console.WriteLine("log");
        var task = fixture.ReadLineAsync(new() { Prompt = "kept> ", KeyInputHook = fixture.SettleHook });
        fixture.Type("input");
        await fixture.Settle();
        fixture.ClearOutput();
        fixture.Console.Clear(true);
        Assert.Equal((11, 0), SimpleConsole.GetCursorPosition());
        Assert.EndsWith("input\e[0m\e[K\e[?25h", fixture.TakeOutput());

        fixture.Key(ConsoleKey.Enter);
        Assert.Equal("input", await fixture.Wait(task));
    }

    [Fact]
    public void ConsoleWithoutATerminalReportsNoCursorPosition()
    {
        Assert.SkipUnless(Console.IsOutputRedirected && Console.IsInputRedirected, "Standard input and output must be redirected.");
        using var writer = new StringWriter();
        var console = new SimpleConsole(writer);
        console.Write("abc");
        Assert.False(console.SynchronizeCursorPosition());
        Assert.Equal((3, 0), (console._cursorLeft, console._cursorTop));
        Assert.Null(console.CursorPositionReader(true));

        IConsoleService service = console;
        Assert.Equal(default, service.ReadKey(true));
        Assert.False(service.KeyAvailable);
    }

    /// <summary>
    /// Locks <see cref="Console.Out"/> on every write, as the console's stream does on Unix.
    /// </summary>
    private sealed class ConsoleStreamWriter : TextWriter
    {
        /// <summary>
        /// Gets a value indicating whether a write was blocked, since the owner of the lock waited for the console.
        /// </summary>
        public bool IsBlocked { get; private set; }

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
            => this.Write([value]);

        public override void Write(ReadOnlySpan<char> buffer)
        {
            var consoleOut = Console.Out;
            if (Monitor.TryEnter(consoleOut, TimeSpan.FromSeconds(3)))
            {
                Monitor.Exit(consoleOut);
            }
            else
            {// Continue, so that a regression cannot strand the threads and block the other tests.
                this.IsBlocked = true;
            }
        }

        public override void Flush()
            => this.Write([]);
    }
}

// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Arc.Threading;
using Arc.Unit;
using SimplePrompt.Internal;

#pragma warning disable CA1001 // Types that own disposable fields should be disposable
#pragma warning disable SA1202 // Elements should be ordered by access
#pragma warning disable SA1204 // Static elements should appear before instance elements
#pragma warning disable SA1401 // Fields should be private

namespace SimplePrompt;

/// <summary>
/// Provides asynchronous console input with line editing, custom prompts, and output above active input.
/// </summary>
/// <remarks>
/// While a read is pending, nonempty Write calls also end the output line before redrawing the prompt.
/// Numeric output uses <see cref="UnderlyingTextWriter"/>'s format provider.
/// WriteLine appends a newline even when the message already ends with one.
/// </remarks>
public partial class SimpleConsole : IConsoleService // , IDisposable
{
    private const int MaxQueuedKeys = 32 * 1024;
    private const int InitialWindowWidth = 120;
    private const int InitialWindowHeight = 30;
    private const int MinimumWindowWidth = 30;
    private const int MinimumWindowHeight = 10;
    private const int AdjustWindowIntervalInMilliseconds = 100;
    private const int UnreadableWindowIntervalInMilliseconds = 1000;
    private const int MaxAdjustWindowRetries = 10;

    private static readonly Task<InputResult> CanceledReadTask = Task.FromResult(new InputResult(InputResultKind.Canceled));
    private static readonly Task<InputResult> TerminatedReadTask = Task.FromResult(new InputResult(InputResultKind.Terminated));

    private static readonly Lazy<SimpleConsole> LazyInstance = new(CreateInstance, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    /// Gets the singleton console, initialized once on first access.
    /// </summary>
    /// <remarks>
    /// Replaces <see cref="Console.Out"/> and <see cref="Console.In"/>, routing output and synchronous
    /// <see cref="Console.ReadLine"/> calls through this instance. The reader overrides synchronous ReadLine only.
    /// Synchronous ReadLine returns null after worker termination.
    /// Leaves <see cref="Console.ReadKey()"/>, <see cref="Console.KeyAvailable"/>, and <see cref="Console.Error"/> unchanged.
    /// </remarks>
    public static SimpleConsole Instance => LazyInstance.Value;

    /// <summary>
    /// Gets the foreground color escape code for the specified color,<br/>
    /// or an empty span if colors are disabled or the default color is specified.
    /// </summary>
    /// <param name="color">The console color.</param>
    /// <returns>The escape code.</returns>
    internal ReadOnlySpan<char> GetColorEscapeCode(ConsoleColor color)
        => (this.EnableColor && color != ConsoleHelper.DefaultColor) ? ConsoleHelper.GetForegroundColorEscapeCode(color) : default;

    #region FieldAndProperty

    /// <summary>
    /// Gets or sets the execution group controlling the input worker's lifetime.
    /// </summary>
    /// <remarks>
    /// Defaults to null, which leaves the worker running until process exit.
    /// Group termination stops the worker permanently; pending and subsequent reads return <see cref="InputResultKind.Terminated"/>.
    /// Termination is observed on the next input poll, normally within 10 milliseconds.
    /// The installed console streams remain in place; synchronous ReadLine returns null after termination.
    /// </remarks>
    public ExecutionGroup? ExecutionGroup { get; set; }

    /// <summary>
    /// Gets or sets the global hook for terminal keys and keys injected by <see cref="EnqueueKey"/>.
    /// </summary>
    /// <remarks>
    /// Runs before the per-read hook, including while idle. Any result other than
    /// <see cref="KeyInputHookResult.NotHandled"/> discards the key without canceling a read.
    /// </remarks>
    public KeyInputHook? KeyInputHook { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether SimplePrompt emits color sequences. Defaults to <see langword="true"/>.
    /// </summary>
    /// <remarks>Does not remove caller-supplied escape sequences or disable cursor control.</remarks>
    public bool EnableColor { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether keys received while idle are kept for the next read. Defaults to <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// Retains up to 32768 idle key events and discards excess keys. Active reads process larger bursts over multiple polls.
    /// Does not affect <see cref="EnqueueLine"/>.
    /// </remarks>
    public bool BufferKeyInputWhileIdle { get; set; } = true;

    /// <summary>
    /// Gets or sets the options used when <see cref="ReadLineAsync(ReadLineOptions?, CancellationToken)"/> is called without options.
    /// </summary>
    /// <remarks>Initially uses a new <see cref="ReadLineOptions"/> with default settings.</remarks>
    public ReadLineOptions DefaultReadLineOptions { get; set; }

    /// <summary>
    /// Gets the output writer captured when this instance was created.
    /// </summary>
    /// <remarks>
    /// Has the same destination as rendered output. Direct writes bypass prompt redrawing and cursor tracking;
    /// see <see cref="SynchronizeCursorPosition"/>.
    /// </remarks>
    public TextWriter UnderlyingTextWriter => this.simpleTextWriter.UnderlyingTextWriter;

    /// <summary>
    /// Gets a value indicating whether at least one <see cref="ReadLineAsync(ReadLineOptions?, CancellationToken)"/> operation is in progress.
    /// </summary>
    public bool IsReadLineInProgress
    {
        get
        {
            using (this.syncObject.EnterScope())
            {
                return this.instanceList.Count > 0;
            }
        }
    }

    internal RawConsole RawConsole { get; }

    /// <summary>
    /// Gets the writer which receives rendered output. Used only within the lock of this console.
    /// </summary>
    internal TextWriter OutputWriter { get; }

    /// <summary>
    /// Gets or sets the function that reads the console's cursor position relative to the window, or returns null if it cannot be read.<br/>
    /// The argument specifies whether the terminal may be queried on Unix. The reply arrives on stdin, so only initialization and the worker,
    /// which reads key input from stdin, may query it.<br/>
    /// Tests replace it, since their output does not reach the console.
    /// </summary>
    internal Func<bool, (int Left, int Top)?> CursorPositionReader { get; set; } = GetConsoleCursorPosition;

    /// <summary>
    /// Gets or sets the function that reads the console's window size, or returns null if it cannot be read.
    /// </summary>
    internal Func<(int Width, int Height)?> WindowSizeReader { get; set; } = GetConsoleWindowSize;

    internal int _windowWidth;
    internal int _windowHeight;
    internal int _cursorLeft;
    internal int _cursorTop;

    private readonly SimpleConsoleWorker worker;
    private readonly SimpleTextWriter simpleTextWriter;
    private readonly SimpleTextReader simpleTextReader;
    private readonly SimpleArrange simpleArrange;
    private readonly ConcurrentQueue<string?> concurrentTextQueue = new();
    private readonly ConcurrentQueue<ConsoleKeyInfo> concurrentKeyQueue = new();
    private readonly Queue<ConsoleKeyInfo> inputKeyQueue = new(); // Not thread-safe, but it is only used by Process().

    private readonly Lock syncObject = new(); // Output must not be written within this lock alone; see EnterOutputScope().
    private readonly List<ReadLineInstance> instanceList = [];

    private PosixSignalRegistration? posixSignalRegistration;
    private ConsoleKeyInfo? deferredKey;
    private char pendingHighSurrogate;
    private long nextAdjustWindowTime;
    private int adjustWindowRetries;
    private volatile bool windowResized;

    #endregion

    /// <summary>
    /// Initializes a new instance of the <see cref="SimpleConsole"/> class, which does not affect the console
    /// until <see cref="Initialize"/> is called. Tests use such instances to call <see cref="Process"/> themselves.
    /// </summary>
    /// <param name="underlyingTextWriter">The writer to be provided as <see cref="UnderlyingTextWriter"/>.</param>
    /// <param name="outputWriter">The writer which receives rendered output, or null to use <paramref name="underlyingTextWriter"/>.</param>
    internal SimpleConsole(TextWriter underlyingTextWriter, TextWriter? outputWriter = null)
    {
        this._windowWidth = InitialWindowWidth;
        this._windowHeight = InitialWindowHeight;
        this.simpleTextWriter = new(this, underlyingTextWriter);
        this.OutputWriter = outputWriter ?? underlyingTextWriter;
        this.simpleTextReader = new(this);
        this.RawConsole = new(this);
        this.simpleArrange = new(this);
        this.DefaultReadLineOptions = new();
        this.worker = new(this);
    }

    /// <summary>
    /// Asynchronously reads console input using the specified editing and validation options.
    /// </summary>
    /// <param name="options">The input options, or null to use <see cref="DefaultReadLineOptions"/>.</param>
    /// <param name="cancellationToken">The token used to cancel this read.</param>
    /// <returns>A task whose result indicates success, cancellation, or execution group termination.</returns>
    /// <remarks>
    /// The latest read receives input; an earlier pending read resumes when it completes.
    /// Hooks may start nested reads but must not synchronously wait for their completion.
    /// After termination and cancellation checks, reusing the same options object returns its pending task
    /// and retains that read's original cancellation token. New reads take a copy of the options.
    /// Cancellation returns a result rather than canceling the task. Hook exceptions fault the task.
    /// </remarks>
    public Task<InputResult> ReadLineAsync(ReadLineOptions? options = default, CancellationToken cancellationToken = default)
    {
        options ??= this.DefaultReadLineOptions;
        using (this.EnterOutputScope())
        {
            if (this.worker.IsTerminated || this.ExecutionGroup?.IsTerminated == true)
            {
                return TerminatedReadTask;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return CanceledReadTask;
            }

            foreach (var x in this.instanceList)
            {// If a ReadLine with the same options is already in progress, return its task.
                if (object.ReferenceEquals(x.OptionsSource, options))
                {
                    return x.TaskCompletionSource.Task;
                }
            }

            if (this.TryGetActiveInstance(out var activeInstance))
            {
                activeInstance.CurrentLocation.CursorLast();
            }
            else if (this.TryReadCursorPosition(out var cursor))
            {// Output that bypassed this instance, such as a child process sharing the console, may have moved the cursor.
                (this._cursorLeft, this._cursorTop) = cursor;
            }

            if (this._cursorLeft > 0)
            {
                this.WriteNewLine();
            }

            // Create and prepare a ReadLineInstance.
            var currentInstance = ReadLineInstance.Rent(this, options, cancellationToken);
            this.instanceList.Add(currentInstance);
            currentInstance.Prepare();

            return currentInstance.TaskCompletionSource.Task;
        }
    }

    /// <summary>
    /// Clears the console and redraws any active prompt and input.
    /// </summary>
    /// <param name="clearScreenBuffer">
    /// True to clear the screen buffer by calling <see cref="Console.Clear"/>; false to erase only the visible screen using an ANSI sequence.
    /// </param>
    /// <remarks>Scrollback behavior depends on the terminal; clearing scrollback is not guaranteed.</remarks>
    public void Clear(bool clearScreenBuffer)
    {
        using (this.EnterOutputScope())
        {
            if (clearScreenBuffer)
            {
                this._cursorTop = 0;
                this._cursorLeft = 0;

                try
                {
                    Console.Clear();
                }
                catch
                {
                }
            }
            else
            {
                this.RawConsole.WriteInternal("\e[2J"); // Erase the entire screen.
                this.SetCursorPosition(0, 0, CursorOperation.ForceSet);
            }

            this.RedrawActiveInstance(true);
        }
    }

    /// <summary>
    /// Replaces the tracked cursor position with the console's actual position.<br/>
    /// Call this after output that bypassed this instance, such as writes to the raw standard streams,
    /// <see cref="Console.Error"/>, or a child process sharing the console.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> if the position was read; <see langword="false"/> if it cannot be read,
    /// in which case the tracked position is unchanged.
    /// </returns>
    /// <remarks>
    /// The position is read only on Windows, when standard output is a console. On Unix, reading it requires a terminal query
    /// whose reply would compete with key input, so this method returns <see langword="false"/>.<br/>
    /// Afterwards, <see cref="CursorLeft"/> tells whether the output left the cursor in the middle of a line.
    /// If a read is pending and the cursor has moved, its prompt and input are redrawn below that output.<br/>
    /// A new read synchronizes in the same way before drawing its prompt, which then starts at the beginning of a line.
    /// </remarks>
    public bool SynchronizeCursorPosition()
    {
        using (this.EnterOutputScope())
        {
            if (!this.TryReadCursorPosition(out var cursor))
            {
                return false;
            }

            if (cursor == (this._cursorLeft, this._cursorTop))
            {// Nothing has moved the cursor; an active read is still displayed as tracked.
                return true;
            }

            (this._cursorLeft, this._cursorTop) = cursor;
            if (this.instanceList.Count > 0)
            {// The output overwrote or scrolled the input, so draw it again below the output.
                if (this._cursorLeft > 0)
                {
                    this.WriteNewLine();
                }

                this.RedrawActiveInstance();
            }

            return true;
        }
    }

    /// <summary>
    /// Queues a line of literal input text followed by one submission attempt.
    /// </summary>
    /// <param name="text">The text to enqueue, or null to submit empty input.</param>
    /// <remarks>
    /// Consumed only while the active read's input is empty; otherwise it remains queued.
    /// Bypasses key hooks but still applies input limits, multiline rules, and <see cref="ReadLineOptions.SubmitHook"/>.
    /// Embedded newlines are text, not separate Enter key events. Control characters are kept in the result but not displayed.
    /// </remarks>
    public void EnqueueLine(string? text)
    {
        this.concurrentTextQueue.Enqueue(text);
    }

    /// <summary>
    /// Queues a key for processing through the global and active read's key hooks.
    /// </summary>
    /// <param name="keyInfo">The key code, character, and modifiers to enqueue.</param>
    /// <remarks>Keys processed while idle follow <see cref="BufferKeyInputWhileIdle"/>.</remarks>
    public void EnqueueKey(ConsoleKeyInfo keyInfo)
    {
        this.concurrentKeyQueue.Enqueue(keyInfo);
    }

    Task<InputResult> IConsoleService.ReadLineAsync(CancellationToken cancellationToken)
        => this.ReadLineAsync(default, cancellationToken);

    #region Write

    /// <summary>
    /// Writes a value, ending the output line if a read is pending.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void Write(bool value, ConsoleColor color = ConsoleHelper.DefaultColor)
        => this.WriteSpan(value.ToString(), false, color);

    /// <summary>
    /// Writes the text representation of the specified value to the console, followed by a newline.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void WriteLine(bool value, ConsoleColor color = ConsoleHelper.DefaultColor)
        => this.WriteSpan(value.ToString(), true, color);

    /// <summary>
    /// Writes a value, ending the output line if a read is pending.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void Write(char value, ConsoleColor color = ConsoleHelper.DefaultColor)
        => this.WriteSpan([value], false, color);

    /// <summary>
    /// Writes the text representation of the specified value to the console, followed by a newline.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void WriteLine(char value, ConsoleColor color = ConsoleHelper.DefaultColor)
        => this.WriteSpan([value], true, color);

    /// <summary>
    /// Writes a value, ending the output line if a read is pending.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void Write(decimal value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, false, color);
    }

    /// <summary>
    /// Writes the text representation of the specified value to the console, followed by a newline.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void WriteLine(decimal value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, true, color);
    }

    /// <summary>
    /// Writes a value, ending the output line if a read is pending.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void Write(double value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, false, color);
    }

    /// <summary>
    /// Writes the text representation of the specified value to the console, followed by a newline.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void WriteLine(double value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, true, color);
    }

    /// <summary>
    /// Writes a value, ending the output line if a read is pending.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void Write(float value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, false, color);
    }

    /// <summary>
    /// Writes the text representation of the specified value to the console, followed by a newline.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void WriteLine(float value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, true, color);
    }

    /// <summary>
    /// Writes a value, ending the output line if a read is pending.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void Write(int value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, false, color);
    }

    /// <summary>
    /// Writes the text representation of the specified value to the console, followed by a newline.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void WriteLine(int value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, true, color);
    }

    /// <summary>
    /// Writes a value, ending the output line if a read is pending.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void Write(uint value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, false, color);
    }

    /// <summary>
    /// Writes the text representation of the specified value to the console, followed by a newline.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void WriteLine(uint value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, true, color);
    }

    /// <summary>
    /// Writes a value, ending the output line if a read is pending.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void Write(long value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, false, color);
    }

    /// <summary>
    /// Writes the text representation of the specified value to the console, followed by a newline.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void WriteLine(long value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, true, color);
    }

    /// <summary>
    /// Writes a value, ending the output line if a read is pending.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void Write(ulong value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, false, color);
    }

    /// <summary>
    /// Writes the text representation of the specified value to the console, followed by a newline.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void WriteLine(ulong value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, true, color);
    }

    /// <summary>
    /// Writes the specified text to the console without a newline.<br/>
    /// Note that while <see cref="ReadLineAsync(ReadLineOptions?, CancellationToken)"/> is waiting for input,<br/>
    /// a newline is appended so that the text does not overlap the input line.
    /// </summary>
    /// <param name="message">The text to write. If empty, nothing is written.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void Write(ReadOnlySpan<char> message = default, ConsoleColor color = ConsoleHelper.DefaultColor)
        => this.WriteSpan(message, false, color);

    /// <summary>
    /// Writes the specified text to the console followed by a newline.<br/>
    /// If a <see cref="ReadLineAsync(ReadLineOptions?, CancellationToken)"/> operation is in progress,<br/>
    /// the text is written above the prompt and the input line is redrawn.
    /// </summary>
    /// <param name="message">The text to write. If empty, only a newline is written.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void WriteLine(ReadOnlySpan<char> message, ConsoleColor color = ConsoleHelper.DefaultColor)
        => this.WriteSpan(message, true, color);

    /// <summary>
    /// Writes the specified text to the console without a newline.<br/>
    /// Note that while <see cref="ReadLineAsync(ReadLineOptions?, CancellationToken)"/> is waiting for input,<br/>
    /// a newline is appended so that the text does not overlap the input line.
    /// </summary>
    /// <param name="message">The text to write. If <see langword="null"/> or empty, nothing is written.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void Write(string? message, ConsoleColor color = ConsoleHelper.DefaultColor)
        => this.WriteSpan(message, false, color);

    /// <summary>
    /// Writes the specified text to the console followed by a newline.<br/>
    /// If a <see cref="ReadLineAsync(ReadLineOptions?, CancellationToken)"/> operation is in progress,<br/>
    /// the text is written above the prompt and the input line is redrawn.
    /// </summary>
    /// <param name="message">The text to write. If <see langword="null"/> or empty, only a newline is written.</param>
    /// <param name="color">The foreground color. Omit to leave the color unchanged.</param>
    public void WriteLine(string? message = null, ConsoleColor color = ConsoleHelper.DefaultColor)
        => this.WriteSpan(message, true, color);

    /// <summary>
    /// Gets the options snapshot of the read currently accepting input, if any.
    /// </summary>
    /// <param name="options">The active read's options copy, or null if no read is pending.</param>
    /// <returns><see langword="true"/> if a ReadLine operation is in progress; otherwise, <see langword="false"/>.</returns>
    public bool TryGetCurrentReadLineOptions([MaybeNullWhen(false)] out ReadLineOptions options)
    {
        using (this.syncObject.EnterScope())
        {
            if (this.TryGetActiveInstance(out var instance))
            {
                options = instance.Options;
                return true;
            }
            else
            {
                options = default;
                return false;
            }
        }
    }

    #endregion

    ConsoleKeyInfo IConsoleService.ReadKey(bool intercept)
    {// Reads a key directly from the console, blocking until one is pressed.
     // Note that it bypasses the input queue of SimpleConsole, so it competes with a ReadLine operation in progress.
        try
        {
            return Console.ReadKey(intercept);
        }
        catch
        {
            return default;
        }
    }

    bool IConsoleService.KeyAvailable
    {
        get
        {
            try
            {
                return Console.KeyAvailable;
            }
            catch
            {
                return false;
            }
        }
    }

    internal void Abort()
    {
        using (this.EnterOutputScope())
        {
            if (this.TryGetActiveInstance(out var activeInstance))
            {// New line
                activeInstance.CurrentLocation.MoveToEnd();
                this.WriteNewLine();
            }

            foreach (var x in this.instanceList)
            {
                x.TaskCompletionSource.TrySetResult(new(InputResultKind.Terminated));
                ReadLineInstance.Return(x);
            }

            this.instanceList.Clear();
        }
    }

    internal void Process()
    {// Called by the worker thread at each IntervalTimeSpan.
        ReadLineInstance? currentInstance = null;
        try
        {
            ConsoleKeyInfo keyInfo;
            InputResult inputResult;
            string? result = null;

            // Detect window resize.
            var current = Environment.TickCount64;
            var windowResized = this.windowResized;
            if (windowResized || current >= this.nextAdjustWindowTime)
            {
                this.windowResized = false;
                var interval = this.AdjustWindow(windowResized) ? AdjustWindowIntervalInMilliseconds : UnreadableWindowIntervalInMilliseconds;
                this.nextAdjustWindowTime = current + interval;
            }

            // Bound each poll and leave excess active input at its source until there is room.
            // Idle input still uses the fixed retention limit in EnqueueKeyInput.
            var remainingKeys = this.IsReadLineInProgress ? MaxQueuedKeys - this.inputKeyQueue.Count : MaxQueuedKeys;

            // Read key -> InputKeyQueue
            while (remainingKeys > 0 && this.RawConsole.TryRead(out keyInfo))
            {
                remainingKeys--;
                this.EnqueueKeyInput(ref keyInfo);
            }

            // KeyInfo queue (EnqueueKey) -> InputKeyQueue
            while (remainingKeys > 0 && this.concurrentKeyQueue.TryDequeue(out keyInfo))
            {
                remainingKeys--;
                this.EnqueueKeyInput(ref keyInfo);
            }

            // Get the current instance
            using (this.EnterOutputScope())
            {
                for (var i = 0; i < this.instanceList.Count - 1; i++)
                {// If there are any canceled instances among the pending ReadLineInstances, notify and remove them.
                    var instance = this.instanceList[i];
                    if (instance.CancellationToken.IsCancellationRequested)
                    {
                        this.instanceList.RemoveAt(i--);
                        instance.TaskCompletionSource.TrySetResult(new(InputResultKind.Canceled));
                        ReadLineInstance.Return(instance);
                    }
                }

                if (!this.TryGetActiveInstance(out currentInstance))
                {// No active instance
                    return;
                }

                if (currentInstance.CancellationToken.IsCancellationRequested)
                {// Canceled
                    inputResult = new(InputResultKind.Canceled);
                    goto CompleteInstance;
                }
                else if (this.ExecutionGroup?.IsTerminated == true)
                {// Terminated
                    inputResult = new(InputResultKind.Terminated);
                    goto CompleteInstance;
                }

                if (!this.concurrentTextQueue.IsEmpty &&
                    currentInstance.IsEmptyInput() &&
                    this.concurrentTextQueue.TryDequeue(out var queuedMessage))
                {
                    result = currentInstance.ProcessInput(SimplePromptHelper.EnterKeyInfo, queuedMessage.AsSpan());
                }
            }

            if (result is not null)
            {
                result = ProcessSubmitHook(result);
                if (result is not null)
                {
                    inputResult = new(result);
                    goto CompleteInstance;
                }
            }

            while (true)
            {// Dequeue key input and process it.
                using (this.syncObject.EnterScope())
                {
                    if (!this.IsActiveInstance(currentInstance))
                    {// A hook or another thread started a nested read; preserve the remaining input for it.
                        return;
                    }

                    if (this.deferredKey is { } deferred)
                    {
                        keyInfo = deferred;
                        this.deferredKey = null;
                    }
                    else if (!this.inputKeyQueue.TryDequeue(out keyInfo))
                    {
                        break;
                    }
                }

                if (keyInfo.KeyChar == '\n' ||
                    keyInfo.Key == ConsoleKey.Enter)
                {
                    keyInfo = SimplePromptHelper.EnterKeyInfo;
                }
                else if (keyInfo.KeyChar == '\t' ||
                    keyInfo.Key == ConsoleKey.Tab)
                {// Tab; in the future, input completion.
                }
                else if (keyInfo.KeyChar == '\r')
                {// CrLf -> Lf
                    continue;
                }
                else if (currentInstance.Options.CancelOnEscape &&
                    keyInfo.Key == ConsoleKey.Escape)
                {
                    inputResult = new(InputResultKind.Canceled);
                    goto CompleteInstance;
                }

                if (currentInstance.Options.KeyInputHook is { } keyInputHook)
                {
                    var hookResult = keyInputHook(ref keyInfo);
                    if (hookResult == KeyInputHookResult.Handled)
                    {
                        continue;
                    }
                    else if (hookResult == KeyInputHookResult.Cancel)
                    {
                        inputResult = new(InputResultKind.Canceled);
                        goto CompleteInstance;
                    }
                }

                using (this.EnterOutputScope())
                {
                    if (!this.IsActiveInstance(currentInstance))
                    {// Retry the unhandled key against the new read without applying the global hook twice.
                        this.deferredKey = keyInfo;
                        return;
                    }

                    if (!IsControl(keyInfo))
                    {// Accumulate characters so that consecutive input is inserted and rendered at once.
                        currentInstance.CharBuffer[currentInstance.CharPosition++] = keyInfo.KeyChar;
                        if (currentInstance.CharPosition < ReadLineInstance.CharBufferSize)
                        {
                            continue;
                        }

                        keyInfo = default; // The buffer is full.
                    }

                    result = ProcessCharacters(keyInfo);
                }

                if (result is not null)
                {
                    result = ProcessSubmitHook(result);
                    if (result is not null)
                    {
                        inputResult = new(result);
                        goto CompleteInstance;
                    }
                }
            }

            // Render the characters accumulated so far, including those followed by a discarded key.
            ProcessCharacters(default);
            return;

CompleteInstance:
            this.CompleteRead(currentInstance, inputResult, null);

            string? ProcessCharacters(ConsoleKeyInfo keyInfo)
            {// Inserts the accumulated characters and processes the key.
             // Without a key, a trailing high surrogate is kept until its low surrogate arrives, so that a surrogate pair is never split.
                using var scope = this.EnterOutputScope();
                if (!this.IsActiveInstance(currentInstance))
                {
                    return null;
                }

                var charBuffer = currentInstance.CharBuffer;
                var charPosition = currentInstance.CharPosition;
                var length = charPosition;
                if (keyInfo.Key == ConsoleKey.None)
                {
                    if (length > 0 && char.IsHighSurrogate(charBuffer[length - 1]))
                    {
                        length--;
                    }

                    if (length == 0)
                    {
                        return null;
                    }
                }

                var result = currentInstance.ProcessInput(keyInfo, charBuffer.AsSpan(0, length));

                if (length < charPosition)
                {
                    charBuffer[0] = charBuffer[length];
                }

                currentInstance.CharPosition = charPosition - length;
                return result;
            }

            string? ProcessSubmitHook(string result)
            {// Called outside the lock: the hook may write to Console.Out, whose lock another thread may hold while waiting for this console.
                if (currentInstance.Options.SubmitHook is not { } submitHook)
                {
                    return result;
                }

                var newResult = submitHook(result);
                if (newResult is null)
                {// Rejected by the hook delegate: keep the rejected input and prompt again below it.
                    using (this.EnterOutputScope())
                    {
                        if (this.IsActiveInstance(currentInstance))
                        {
                            currentInstance.CurrentLocation.MoveToEnd();
                            this.WriteNewLine();
                            currentInstance.Reset();
                            currentInstance.Redraw();
                            currentInstance.CurrentLocation.Reset(CursorOperation.Show);
                        }
                        else
                        {// Another read has started meanwhile; this one is redrawn when it becomes active again.
                            currentInstance.Reset();
                        }
                    }
                }

                return newResult;
            }
        }
        catch (Exception exception)
        {
            using (this.EnterOutputScope())
            {
                if (currentInstance is not null || this.TryGetActiveInstance(out currentInstance))
                {
                    this.CompleteRead(currentInstance, default, exception);
                }
            }
        }
    }

    /// <summary>
    /// Advances the tracked cursor over text written to the terminal.
    /// </summary>
    /// <param name="text">The text, which may contain escape sequences and carriage returns but no line feeds.</param>
    /// <param name="newLine">Whether a newline follows the text.</param>
    /// <returns>
    /// <see langword="true"/> if the text ends exactly at the right margin. The tracked cursor is then on the next row,
    /// whereas the terminal defers the wrap until the next character, and erasing in that state also erases the last character.
    /// </returns>
    internal bool AdvanceCursor(ReadOnlySpan<char> text, bool newLine)
    {
        var left = this._cursorLeft;
        var top = this._cursorTop;
        var windowWidth = this._windowWidth;
        var atMargin = false;
        var displayedWidth = 0; // The width of the last character.

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is >= ' ' and <= '~')
            {// ASCII characters
                var length = text.Slice(i).IndexOfAnyExcept(SimplePromptHelper.PrintableAsciiCharacters);
                if (length < 0)
                {
                    length = text.Length - i;
                }

                top += Math.DivRem(left + length, windowWidth, out left);
                atMargin = left == 0;
                displayedWidth = 1;
                i += length - 1;
                continue;
            }
            else if (c == '\e')
            {// Escape sequences do not move the cursor.
                i = SimplePromptHelper.GetEscapeSequenceEnd(text, i);
                continue;
            }
            else if (c is '\r' or '\b')
            {
                if (atMargin)
                {// The deferred wrap has not taken place, so the cursor is still in the last column of the text.
                    top--;
                    left = windowWidth - 1;
                    atMargin = false;
                }

                left = c == '\r' ? 0 : Math.Max(0, left - 1);
                displayedWidth = 0;
                continue;
            }
            else if (c == '\t')
            {
                if (!atMargin)
                {// Next tab stop (every 8 columns), without wrapping.
                    left = Math.Min(((left / SimplePromptHelper.TabWidth) + 1) * SimplePromptHelper.TabWidth, windowWidth - 1);
                }

                displayedWidth = 0;
                continue;
            }

            int codePoint = c;
            if (char.IsHighSurrogate(c) && (i + 1) < text.Length && char.IsLowSurrogate(text[i + 1]))
            {// A surrogate pair occupies the width of a single character.
                codePoint = char.ConvertToUtf32(c, text[++i]);
            }

            var width = SimplePromptHelper.GetCharWidth(codePoint, ref displayedWidth);
            if (width == 0)
            {// Control characters and combining marks.
                continue;
            }

            left += width;
            if (left < windowWidth)
            {
                atMargin = false;
            }
            else if (left == windowWidth)
            {
                left = 0;
                top++;
                atMargin = true;
            }
            else
            {// A wide character that does not fit wraps to the next row.
                left = width;
                top++;
                atMargin = false;
            }
        }

        if (newLine && !atMargin)
        {// At the margin, the newline completes the deferred wrap.
            left = 0;
            top++;
        }

        this.TrackCursor(left, top);
        return atMargin;
    }

    /// <summary>
    /// Sets the tracked cursor after output that has moved the terminal cursor, and scrolls if it is below the window.
    /// </summary>
    /// <param name="cursorLeft">The zero-based column.</param>
    /// <param name="cursorTop">The zero-based row, relative to the window before the output.</param>
    internal void TrackCursor(int cursorLeft, int cursorTop)
    {
        this._cursorLeft = cursorLeft;
        this._cursorTop = cursorTop;

        // Scroll if needed.
        var scroll = cursorTop - this._windowHeight + 1;
        if (scroll > 0)
        {
            this._cursorTop -= scroll;
            this.Scroll(scroll);
        }
    }

    /// <summary>
    /// Writes a newline and advances the tracked cursor. Output errors are ignored, as for other rendering.
    /// </summary>
    internal void WriteNewLine()
    {
        this.RawConsole.WriteInternal(ConsoleHelper.NewLineSpan);
        this.TrackCursor(0, this._cursorTop + 1);
    }

    /// <summary>
    /// Scrolls the terminal so that the rows above <paramref name="bottom"/> are within the window.
    /// </summary>
    /// <param name="bottom">The row below the last row to be displayed.</param>
    /// <remarks>Moving the cursor below the window does not scroll the terminal, so newlines are written on the last row.</remarks>
    internal void ScrollToFit(int bottom)
    {
        var scroll = bottom - this._windowHeight;
        if (scroll <= 0)
        {
            return;
        }

        this.SetCursorPosition(0, this._windowHeight - 1, CursorOperation.Hide);
        for (var i = 0; i < scroll; i++)
        {
            this.RawConsole.WriteInternal(ConsoleHelper.NewLineSpan);
        }

        this.Scroll(scroll);
    }

    private void Scroll(int scroll)
    {
        if (this.TryGetActiveInstance(out var activeInstance))
        {
            foreach (var x in activeInstance.LineList)
            {
                x.Top -= scroll;
            }
        }
    }

    /// <summary>
    /// Moves the cursor within the window unless it is already there, and changes its visibility if specified.
    /// </summary>
    /// <param name="cursorLeft">The zero-based column, limited to the window.</param>
    /// <param name="cursorTop">The zero-based row, limited to the window.</param>
    /// <param name="cursorOperation">The cursor operation.</param>
    internal void SetCursorPosition(int cursorLeft, int cursorTop, CursorOperation cursorOperation)
    {
        cursorLeft = Math.Min(cursorLeft, this._windowWidth - 1);
        cursorTop = Math.Clamp(cursorTop, 0, this._windowHeight - 1);
        if (cursorOperation == CursorOperation.Hide)
        {
            this.RawConsole.WriteInternal(ConsoleHelper.HideCursorSpan);
        }

        if (this._cursorLeft != cursorLeft ||
            this._cursorTop != cursorTop ||
            cursorOperation is CursorOperation.Hide or CursorOperation.ForceSet)
        {
            this.RawConsole.WriteCursorPosition(cursorLeft, cursorTop);
            this._cursorLeft = cursorLeft;
            this._cursorTop = cursorTop;
        }

        if (cursorOperation == CursorOperation.Show)
        {
            this.RawConsole.WriteInternal(ConsoleHelper.ShowCursorSpan);
        }
    }

    internal bool TryGetActiveInstance([MaybeNullWhen(false)] out ReadLineInstance instance)
    {
        if (this.instanceList.Count == 0)
        {
            instance = null;
            return false;
        }

        instance = this.instanceList[^1];
        return true;
    }

    internal void WriteSpan(ReadOnlySpan<char> message, bool newLine, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        if (message.Length == 0 && !newLine)
        {
            return;
        }

        using (this.EnterOutputScope())
        {
            if (this.pendingHighSurrogate != default)
            {// Join the surrogate pair whose first half ended the previous output.
                var length = message.Length + 1;
                var buffer = ArrayPool<char>.Shared.Rent(length);
                buffer[0] = this.pendingHighSurrogate;
                message.CopyTo(buffer.AsSpan(1));
                this.pendingHighSurrogate = default;
                this.WriteSpan(buffer.AsSpan(0, length), newLine, color);
                ArrayPool<char>.Shared.Return(buffer);
                return;
            }

            if (!newLine && char.IsHighSurrogate(message[^1]))
            {// Text written one char at a time. An escape sequence or a newline would split the surrogate pair, so wait for the second half.
                this.pendingHighSurrogate = message[^1];
                message = message.Slice(0, message.Length - 1);
                if (message.Length == 0)
                {
                    return;
                }
            }

            if (!this.TryGetActiveInstance(out var activeInstance))
            {
                this.WriteInternal(message, newLine, color);
                return;
            }

            activeInstance.ResetCursor(CursorOperation.Hide);

            // End the output line (unless the message already does) so that the prompt is redrawn below it.
            this.WriteInternal(message, newLine || message[^1] != '\n', color);

            this.RedrawActiveInstance();
        }
    }

    internal void ClearRow(int top)
    {
        if (top >= 0 && top < this._windowHeight)
        {
            this.SetCursorPosition(0, top, CursorOperation.Hide);
            this.RawConsole.WriteInternal(ConsoleHelper.EraseEntireLineSpan);
        }
    }

    /// <summary>
    /// Reads the window size on the next poll of the worker.
    /// </summary>
    internal void RequestWindowAdjustment()
        => this.windowResized = true;

    /// <summary>
    /// Flushes the writer which receives rendered output. A writer set by the application may buffer the output.
    /// </summary>
    internal void FlushOutput()
    {
        using (this.EnterOutputScope())
        {
            this.OutputWriter.Flush();
        }
    }

    private static SimpleConsole CreateInstance()
    {
        var previousOut = Console.Out;
        try
        {// This must precede the capture of Console.Out, which is created with the encoding.
            Console.OutputEncoding = System.Text.Encoding.UTF8;
        }
        catch
        {
        }

        var consoleOut = Console.Out;
        TextWriter? outputWriter = null;
        if (!object.ReferenceEquals(consoleOut, previousOut))
        {// The encoding replaces the standard writer, but not a writer set by the application. Write to the console directly instead:
         // The buffer of the standard writer would split the updates, and its lock could cause a deadlock with direct writes on Unix.
            outputWriter = new StreamWriter(Console.OpenStandardOutput(), consoleOut.Encoding, RawConsole.WriteBufferCapacity, leaveOpen: true) { AutoFlush = true };
        }

        var instance = new SimpleConsole(consoleOut, outputWriter);
        instance.Initialize();
        return instance;
    }

    /// <summary>
    /// Enters the locks, and collects the output so that the terminal receives each update at once.
    /// </summary>
    /// <returns>The scope, which writes the output and exits the locks when it is disposed. Scopes can be nested.</returns>
    private OutputScope EnterOutputScope()
    {
        // On Unix, writing to the console locks Console.Out. Console.WriteLine() locks it before this console, so keep the same order.
        var consoleOut = OperatingSystem.IsWindows() ? null : Console.Out;
        if (consoleOut is not null)
        {
            Monitor.Enter(consoleOut);
        }

        this.syncObject.Enter();
        this.RawConsole.BeginWrite();
        return new(this, consoleOut);
    }

    /// <summary>
    /// Updates the window size, and arranges pending reads if it has changed. Called only by the worker.
    /// </summary>
    /// <param name="windowResized">
    /// Whether the window is known to have been resized. It may have returned to the previous size, but the terminal may have moved the text.
    /// </param>
    /// <returns><see langword="false"/> if the window size cannot be read.</returns>
    private bool AdjustWindow(bool windowResized)
    {
        if (this.WindowSizeReader() is not { } windowSize)
        {
            return false;
        }

        windowSize = LimitWindowSize(windowSize);
        if (!windowResized && windowSize == (this._windowWidth, this._windowHeight))
        {
            return true;
        }

        // The worker reads stdin itself, so it may query the terminal on Unix.
        // The query locks Console.Out there, so it must not be made within the lock of this console.
        var writeCount = this.RawConsole.WriteCount;
        var newCursor = this.CursorPositionReader(true);
        using (this.EnterOutputScope())
        {
            if (writeCount != this.RawConsole.WriteCount && this.adjustWindowRetries < MaxAdjustWindowRetries)
            {// Another thread has moved the cursor meanwhile.
                this.adjustWindowRetries++;
                this.windowResized = true;
                return true;
            }

            this.adjustWindowRetries = 0;
            var widthChanged = this._windowWidth != windowSize.Width;
            (this._windowWidth, this._windowHeight) = windowSize;
            var cursor = this.LimitCursorPosition(newCursor ?? (this._cursorLeft, this._cursorTop));
            for (var i = 0; i < this.instanceList.Count - 1; i++)
            {// These reads are drawn when they become active again.
                this.instanceList[i].ArrangeRows();
            }

            if (this.TryGetActiveInstance(out var activeInstance))
            {
                this.simpleArrange.Arrange(activeInstance, cursor, widthChanged);
            }
            else
            {
                (this._cursorLeft, this._cursorTop) = cursor;
            }
        }

        return true;
    }

    private static (int Width, int Height)? GetConsoleWindowSize()
    {
        try
        {
            return (Console.WindowWidth, Console.WindowHeight);
        }
        catch
        {
            return null;
        }
    }

    private static (int Width, int Height) LimitWindowSize((int Width, int Height) windowSize)
        => (Math.Max(windowSize.Width, MinimumWindowWidth), Math.Max(windowSize.Height, MinimumWindowHeight));

    /// <summary>
    /// Gets the console's cursor position relative to the window.
    /// </summary>
    /// <param name="queryTerminal">
    /// Whether the terminal may be queried on Unix. The reply arrives on stdin, so only initialization and the worker,
    /// which reads key input from stdin, may query it.
    /// </param>
    /// <returns>The zero-based column and row, or null if the position cannot be read.</returns>
    private static (int Left, int Top)? GetConsoleCursorPosition(bool queryTerminal)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (Console.IsOutputRedirected)
                {// The console API would report the position of another standard handle attached to the console.
                    return null;
                }

                var (left, top) = Console.GetCursorPosition();

                // The screen buffer may be taller than the window (conhost), whereas cursor sequences address the window.
                return (left, Math.Max(0, top - Console.WindowTop));
            }
            else if (queryTerminal && !Console.IsInputRedirected && !Console.IsOutputRedirected)
            {
                return Console.GetCursorPosition();
            }
        }
        catch
        {
        }

        return null;
    }

    /// <summary>
    /// Reads the console's cursor position for synchronizing the tracked cursor, limited to the window.
    /// </summary>
    /// <param name="cursor">The zero-based column and row.</param>
    /// <returns>Whether the position was read.</returns>
    private bool TryReadCursorPosition(out (int Left, int Top) cursor)
    {
        try
        {
            if (this.CursorPositionReader(false) is { } position)
            {
                cursor = this.LimitCursorPosition(position);
                if (cursor != position)
                {// The window has been resized.
                    this.RequestWindowAdjustment();
                }

                return true;
            }
        }
        catch
        {
        }

        cursor = default;
        return false;
    }

    private (int Left, int Top) LimitCursorPosition((int Left, int Top) position)
        => (Math.Clamp(position.Left, 0, this._windowWidth - 1), Math.Clamp(position.Top, 0, this._windowHeight - 1));

    private bool IsActiveInstance(ReadLineInstance instance)
        => this.instanceList.Count > 0 && this.instanceList[^1] == instance;

    /// <summary>
    /// Removes a read and completes its task. If the read was active, the previous one is drawn below it.
    /// </summary>
    /// <param name="instance">The read.</param>
    /// <param name="result">The result.</param>
    /// <param name="exception">The exception which faults the task, or null to set the result.</param>
    private void CompleteRead(ReadLineInstance instance, InputResult result, Exception? exception)
    {
        using (this.EnterOutputScope())
        {
            var index = this.instanceList.IndexOf(instance);
            if (index < 0)
            {// Already completed.
                return;
            }

            // If another read has started meanwhile, the lines are left as they are.
            var wasActive = index == this.instanceList.Count - 1;
            this.instanceList.RemoveAt(index);
            var completion = instance.TaskCompletionSource;
            try
            {
                if (wasActive)
                {
                    instance.CurrentLocation.MoveToEnd();
                    this.WriteNewLine();
                    this.RedrawActiveInstance();
                }
            }
            finally
            {// A failure to draw must not leave the task pending.
                ReadLineInstance.Return(instance);
                if (exception is null)
                {
                    completion.TrySetResult(result);
                }
                else
                {
                    completion.TrySetException(exception);
                }
            }
        }
    }

    private void RedrawActiveInstance(bool includeHiddenRows = false)
    {
        if (this.TryGetActiveInstance(out var activeInstance))
        {
            activeInstance.Redraw(includeHiddenRows);
            activeInstance.CurrentLocation.Restore(CursorOperation.Show);
        }
    }

    private void WriteFormatted<T>(T value, bool newLine, ConsoleColor color)
        where T : ISpanFormattable
    {
        Span<char> buffer = stackalloc char[64];
        var provider = this.UnderlyingTextWriter.FormatProvider;
        if (value.TryFormat(buffer, out var written, default, provider))
        {
            this.WriteSpan(buffer.Slice(0, written), newLine, color);
        }
        else
        {
            // Custom cultures can contain signs, separators or NaN symbols of arbitrary length.
            this.WriteSpan(value.ToString(null, provider), newLine, color);
        }
    }

    private void WriteInternal(ReadOnlySpan<char> message, bool newLine, ConsoleColor color)
    {
        var colorSpan = message.Length == 0 ? default : this.GetColorEscapeCode(color);
        this.RawConsole.WriteInternal(colorSpan);

        int i;
        while ((i = message.IndexOf('\n')) >= 0)
        {// text\n or text\r\n
            this.WriteOutputLine(message.Slice(0, i > 0 && message[i - 1] == '\r' ? i - 1 : i), true);
            message = message.Slice(i + 1);
        }

        if (message.Length > 0 || newLine)
        {
            this.WriteOutputLine(message, newLine);
        }

        if (colorSpan.Length > 0)
        {
            this.RawConsole.WriteInternal(ConsoleHelper.ResetAttributesSpan);
        }
    }

    /// <summary>
    /// Writes text at the cursor, and erases what its last row displayed before, but none of the text itself.
    /// </summary>
    /// <param name="text">The text, which may contain escape sequences and control characters but no line feeds.</param>
    /// <param name="newLine">Whether to write a newline after the text.</param>
    private void WriteOutputLine(ReadOnlySpan<char> text, bool newLine)
    {
        var isReading = this.instanceList.Count > 0; // The text is written over the prompt and input, which are redrawn below it.
        var start = text.IndexOfAnyExcept('\r');
        var body = start < 0 ? default : text.Slice(start);

        // Without visible characters, the cursor may still be at the beginning of the previous output, such as "50%\r".
        var erase = isReading || SimplePromptHelper.HasVisibleCharacters(body);
        if (erase && body.ContainsAny('\r', '\b', '\t'))
        {// The cursor returns to the text or skips columns, so erase before the text.
            erase = false;
            this.RawConsole.WriteInternal(text.Slice(0, start));
            this.RawConsole.WriteInternal(isReading ? SimplePromptHelper.EraseToEndOfScreen : ConsoleHelper.EraseToEndOfLineSpan);
            this.RawConsole.WriteInternal(body);
        }
        else
        {
            this.RawConsole.WriteInternal(text);
        }

        if (this.AdvanceCursor(text, newLine))
        {// The text fills the row. Erasing in this state would also erase its last character, so complete the deferred wrap instead.
            this.RawConsole.WriteInternal(newLine ? ConsoleHelper.NewLineSpan : SimplePromptHelper.ForceNewLineCursor);
            return;
        }

        if (erase)
        {
            this.RawConsole.WriteInternal(ConsoleHelper.EraseToEndOfLineSpan);
        }

        if (newLine)
        {
            this.RawConsole.WriteInternal(ConsoleHelper.NewLineSpan);
        }
    }

    /// <summary>
    /// Takes over the standard streams and starts the worker.
    /// </summary>
    internal void Initialize()
    {
        try
        {
            Console.SetOut(this.simpleTextWriter);
            Console.SetIn(this.simpleTextReader);
            if (OperatingSystem.IsWindows())
            {
                Interop.Kernel32.EnableVirtualTerminalProcessing();
            }
            else
            {// Rearrange on the next poll of the worker. Querying the cursor here would race with the worker,
             // which reads the terminal's reply from stdin as key input.
                this.posixSignalRegistration = PosixSignalRegistration.Create(PosixSignal.SIGWINCH, _ => this.RequestWindowAdjustment());
            }
        }
        catch
        {
        }

        if (this.WindowSizeReader() is { } windowSize)
        {
            (this._windowWidth, this._windowHeight) = LimitWindowSize(windowSize);
        }

        if (this.CursorPositionReader(true) is { } cursor)
        {
            (this._cursorLeft, this._cursorTop) = this.LimitCursorPosition(cursor);
        }

        this.worker.Start(); // After the cursor query, whose reply the worker would otherwise read as key input.
    }

    private void EnqueueKeyInput(ref ConsoleKeyInfo keyInfo)
    {// Applies KeyInputHook and queues the key. Called only by Process(), since inputKeyQueue is not thread-safe.
        if (this.KeyInputHook is { } keyInputHook &&
            keyInputHook(ref keyInfo) != KeyInputHookResult.NotHandled)
        {// Handled
            return;
        }

        if (this.BufferKeyInputWhileIdle ||
            this.IsReadLineInProgress)
        {
            if (this.inputKeyQueue.Count < MaxQueuedKeys || this.IsReadLineInProgress)
            {
                this.inputKeyQueue.Enqueue(keyInfo);
            }
        }
    }

    private static bool IsControl(ConsoleKeyInfo keyInfo)
    {
        if (keyInfo.KeyChar == 0)
        {
            return true;
        }

        var modifiers = keyInfo.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt);
        if (modifiers != 0 &&
            (modifiers != (ConsoleModifiers.Control | ConsoleModifiers.Alt) || char.IsControl(keyInfo.KeyChar)))
        {// Control or Alt shortcut. AltGr is reported as Control+Alt with a printable character, which is text input.
            return true;
        }

        return keyInfo.Key is ConsoleKey.Enter or ConsoleKey.Backspace or ConsoleKey.Escape or ConsoleKey.Tab;
    }

    private readonly ref struct OutputScope(SimpleConsole simpleConsole, TextWriter? consoleOut)
    {
        public void Dispose()
        {
            simpleConsole.RawConsole.EndWrite();
            simpleConsole.syncObject.Exit();
            if (consoleOut is not null)
            {
                Monitor.Exit(consoleOut);
            }
        }
    }
}

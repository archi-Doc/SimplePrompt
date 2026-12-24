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
/// Reads console input with line editing, custom prompts, and validation, and displays output above the input being typed.
/// </summary>
/// <remarks>
/// <para>
/// Use the only instance, <see cref="Instance"/>. There is no public constructor, and nothing needs to be disposed.
/// All members can be called from any thread.
/// </para>
/// <para>
/// While a read is pending, output from this class and from <see cref="Console.Out"/> appears above the prompt.
/// Every write then ends its line, so write a complete line with a single call.
/// Numbers are formatted with the format provider of <see cref="UnderlyingTextWriter"/>, normally the current culture.
/// </para>
/// <para>
/// The cursor position is tracked, not queried. Do not use members of <see cref="Console"/> that move the cursor or read keys, such as
/// <see cref="Console.Clear"/> and <see cref="Console.ReadKey()"/>. Use <see cref="Clear"/> and key hooks instead.
/// </para>
/// <para>
/// As an <see cref="IConsoleService"/>, this class reads with <see cref="DefaultReadLineOptions"/>.
/// ReadKey and KeyAvailable of that interface call <see cref="Console"/> directly and compete with pending reads for keys.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// using Arc.Unit; // InputResult, InputResultKind
/// using SimplePrompt;
///
/// var simpleConsole = SimpleConsole.Instance;
/// var options = ReadLineOptions.SingleLine with { Prompt = "Name> ", CancelOnEscape = true };
/// var result = await simpleConsole.ReadLineAsync(options);
/// if (result.IsSuccess)
/// {
///     simpleConsole.WriteLine($"Hello, {result.Text}!", ConsoleColor.Green);
/// }
/// </code>
/// </example>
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
    /// Gets the only instance. The first access replaces <see cref="Console.Out"/> and <see cref="Console.In"/>, and starts the input worker.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Access it at startup, before other code stores <see cref="Console.Out"/> or <see cref="Console.In"/>, and do not replace them afterwards.
    /// To redirect or capture the output, call <see cref="Console.SetOut"/> before the first access.
    /// The output encoding is set to UTF-8 if possible.
    /// </para>
    /// <para>
    /// <see cref="Console.ReadLine"/> then reads a single line of up to 1024 UTF-16 code units, which may be empty, without a prompt.
    /// It returns <see langword="null"/> after the <see cref="ExecutionGroup"/> has terminated.
    /// <see cref="Console.Read"/> and the other methods that read characters report the end of input.
    /// </para>
    /// <para>
    /// Only keys from a terminal are read. Standard input that is redirected from a file or a pipe is ignored, so reads wait for
    /// <see cref="EnqueueLine"/>, <see cref="EnqueueKey"/>, or cancellation. If the program accepts redirected input, read it from
    /// <see cref="Console.In"/> before the first access.
    /// </para>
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
    /// Gets or sets the group whose termination shuts down input. Defaults to <see langword="null"/>, which accepts input until the process exits.
    /// </summary>
    /// <remarks>
    /// After the group has terminated, pending reads complete with <see cref="InputResultKind.Terminated"/>, normally within 10 milliseconds.
    /// The shutdown is permanent: every later read returns <see cref="InputResultKind.Terminated"/>, even if this property is changed,
    /// and <see cref="Console.ReadLine"/> returns <see langword="null"/>. Output still works.
    /// </remarks>
    /// <example>
    /// <code>
    /// using Arc.Threading; // ExecutionRoot
    ///
    /// // Shut down input when Ctrl+C is pressed. By default, Ctrl+C ends the process.
    /// var root = new ExecutionRoot();
    /// SimpleConsole.Instance.ExecutionGroup = root;
    /// Console.CancelKeyPress += (_, e) =>
    /// {
    ///     e.Cancel = true;
    ///     root.RequestTermination();
    /// };
    /// </code>
    /// </example>
    public ExecutionGroup? ExecutionGroup { get; set; }

    /// <summary>
    /// Gets or sets the hook that receives every key first, even while no read is pending. Defaults to <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// Receives keys from the terminal and from <see cref="EnqueueKey"/>, but not text from <see cref="EnqueueLine"/>.
    /// Any result other than <see cref="KeyInputHookResult.NotHandled"/> discards the key.
    /// <see cref="KeyInputHookResult.Cancel"/> does not cancel a read here; use <see cref="ReadLineOptions.KeyInputHook"/> for that.
    /// </remarks>
    public KeyInputHook? KeyInputHook { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether <c>color</c> arguments and <see cref="ReadLineOptions.InputColor"/> are applied.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    /// <remarks>Escape sequences in the text itself, and those that move the cursor or erase text, are written in either case.</remarks>
    public bool EnableColor { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether keys pressed while no read is pending are kept for the next read.
    /// Defaults to <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// Up to 32768 keys are kept, and the rest are discarded. To ignore such keys, set <see langword="false"/> at startup,
    /// because keys that are already kept remain. Text from <see cref="EnqueueLine"/> is always kept.
    /// </remarks>
    public bool BufferKeyInputWhileIdle { get; set; } = true;

    /// <summary>
    /// Gets or sets the options of reads that do not specify any. Defaults to <c>new ReadLineOptions()</c>, which allows multiline input.
    /// </summary>
    /// <remarks>
    /// Changes apply to later reads. <see cref="Console.ReadLine"/> does not use these options.
    /// If only single lines are expected, assign options based on <see cref="ReadLineOptions.SingleLine"/>.
    /// </remarks>
    public ReadLineOptions DefaultReadLineOptions { get; set; }

    /// <summary>
    /// Gets the writer that <see cref="Console.Out"/> referred to before it was replaced.
    /// </summary>
    /// <remarks>
    /// Writes text as it is, whereas other output contains escape sequences even if it is redirected, so use this writer for
    /// output that is read by other programs. In a terminal, it bypasses the prompt and the tracked cursor: do not use it while a read is pending,
    /// and see <see cref="SynchronizeCursorPosition"/>.
    /// </remarks>
    public TextWriter UnderlyingTextWriter => this.simpleTextWriter.UnderlyingTextWriter;

    /// <summary>
    /// Gets a value indicating whether any read is pending, including one started by <see cref="Console.ReadLine"/>.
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
    /// Displays a prompt and reads input until it is submitted with Enter, canceled, or terminated.
    /// </summary>
    /// <param name="options">
    /// The prompt, editing, and validation options, or <see langword="null"/> to use <see cref="DefaultReadLineOptions"/>.
    /// </param>
    /// <param name="cancellationToken">
    /// The token that cancels this read, for example after a timeout. The task then returns <see cref="InputResultKind.Canceled"/>
    /// instead of throwing an exception.
    /// </param>
    /// <returns>
    /// A task that returns the text in <see cref="InputResult.Text"/> and one of the following in <see cref="InputResult.Kind"/>.
    /// <list type="bullet">
    /// <item><description>
    /// <see cref="InputResultKind.Success"/>: the input was submitted.
    /// </description></item>
    /// <item><description>
    /// <see cref="InputResultKind.Canceled"/>: the token, <see cref="ReadLineOptions.CancelOnEscape"/>, or
    /// <see cref="ReadLineOptions.KeyInputHook"/> canceled the read. The text is empty.
    /// </description></item>
    /// <item><description>
    /// <see cref="InputResultKind.Terminated"/>: the <see cref="ExecutionGroup"/> has terminated. The text is empty.
    /// Leave input loops, because every later read returns this immediately.
    /// </description></item>
    /// </list>
    /// <see cref="InputResultKind.No"/> is never returned.
    /// </returns>
    /// <remarks>
    /// <para>
    /// If another read is pending, the new read is nested: it receives the input first, and the earlier read continues after it completes.
    /// However, if the options object is the same as that of a pending read, the task of that read is returned, and it keeps its original
    /// cancellation token. This includes two reads that use <see cref="DefaultReadLineOptions"/>. Pass a copy (<c>options with { }</c>) to nest them.
    /// </para>
    /// <para>
    /// The prompt always starts at the beginning of a line, below any text written before the read.
    /// Use <see cref="ReadLineOptions.Prompt"/> for a label before the input. The prompt stays on the screen after the read, even if it was canceled.
    /// </para>
    /// <para>
    /// The task fails only if a hook throws an exception. Hooks may start a read, but must not wait for it.
    /// On Unix, do not wait for a read while holding a lock on <see cref="Console.Out"/>. In both cases, the read would never complete.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    /// var options = ReadLineOptions.SingleLine with { Prompt = "Name> " };
    /// var result = await SimpleConsole.Instance.ReadLineAsync(options, cts.Token);
    /// var name = result.IsSuccess ? result.Text : "(none)";
    /// </code>
    /// </example>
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
    /// Clears the screen, moves the cursor to the top left, and displays the prompt and input of a pending read again.
    /// </summary>
    /// <param name="clearScreenBuffer">
    /// <see langword="true"/> to clear the whole screen buffer with <see cref="Console.Clear"/>;
    /// <see langword="false"/> to erase only the visible screen with an escape sequence.
    /// </param>
    /// <remarks>Use this method instead of <see cref="Console.Clear"/>. Whether the scrollback is cleared depends on the terminal.</remarks>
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
    /// Reads the actual cursor position from the console after output that bypassed this class. Works only on Windows.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> if the position was read; <see langword="false"/> on Unix or if standard output is redirected.
    /// The tracked position is then unchanged.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Output bypasses this class if it is written by a child process that shares the console, to <see cref="Console.Error"/>,
    /// to a stream from <see cref="Console.OpenStandardOutput()"/>, or to <see cref="UnderlyingTextWriter"/>.
    /// Call this method after such output and before writing with this class.
    /// <see cref="CursorLeft"/> then tells whether the output ended in the middle of a line.
    /// </para>
    /// <para>
    /// A read that starts while no other read is pending does this by itself.
    /// If a read is pending and the cursor has moved, its prompt and input are displayed again below the output.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// // After a child process that shares the console has exited:
    /// if (simpleConsole.SynchronizeCursorPosition() &amp;&amp; SimpleConsole.CursorLeft > 0)
    /// {
    ///     simpleConsole.WriteLine();
    /// }
    /// </code>
    /// </example>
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
    /// Queues text that is entered and submitted as if it had been typed, for automation and tests.
    /// </summary>
    /// <param name="text">The text without a trailing newline. <see langword="null"/> or an empty string submits empty input.</param>
    /// <remarks>
    /// <para>
    /// Queued texts are submitted one by one, in order. Each waits for a pending read whose input is empty, so it is never mixed with typed text.
    /// It is entered before keys that are still waiting, including those from <see cref="EnqueueKey"/>.
    /// </para>
    /// <para>
    /// A text cannot continue multiline input. Pass all lines as one text instead, separated by <c>\n</c>;
    /// these newlines are part of the input and do not submit it.
    /// </para>
    /// <para>
    /// The text does not pass through key hooks, but the other options apply, such as <see cref="ReadLineOptions.MaxInputLength"/>,
    /// <see cref="ReadLineOptions.AllowEmptyInput"/>, and <see cref="ReadLineOptions.SubmitHook"/>.
    /// Control characters are returned but not displayed.
    /// </para>
    /// </remarks>
    public void EnqueueLine(string? text)
    {
        this.concurrentTextQueue.Enqueue(text);
    }

    /// <summary>
    /// Queues a key that is processed as if it had been pressed in the terminal, for automation and tests.
    /// </summary>
    /// <param name="keyInfo">
    /// The key. Its <see cref="ConsoleKeyInfo.KeyChar"/> is entered as text, unless it is <c>\0</c>, the key is Enter, Backspace, Escape,
    /// or Tab, or either Control or Alt is pressed. Both together (AltGr) enter text.
    /// </param>
    /// <remarks>
    /// The key passes through <see cref="KeyInputHook"/> and <see cref="ReadLineOptions.KeyInputHook"/>.
    /// If no read is pending, <see cref="BufferKeyInputWhileIdle"/> determines whether it is kept.
    /// To enter whole lines, use <see cref="EnqueueLine"/>. Waiting texts are entered before waiting keys, regardless of the order of the calls.
    /// </remarks>
    /// <example>
    /// <code>
    /// simpleConsole.EnqueueKey(new ConsoleKeyInfo('a', ConsoleKey.A, shift: false, alt: false, control: false));
    /// simpleConsole.EnqueueKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, shift: false, alt: false, control: false));
    /// </code>
    /// </example>
    public void EnqueueKey(ConsoleKeyInfo keyInfo)
    {
        this.concurrentKeyQueue.Enqueue(keyInfo);
    }

    /// <summary>
    /// Reads input using <see cref="DefaultReadLineOptions"/>. See <see cref="ReadLineAsync(ReadLineOptions?, CancellationToken)"/>.
    /// </summary>
    /// <param name="cancellationToken">The token that cancels this read.</param>
    /// <returns>A task that returns the result.</returns>
    Task<InputResult> IConsoleService.ReadLineAsync(CancellationToken cancellationToken)
        => this.ReadLineAsync(default, cancellationToken);

    #region Write

    /// <summary>
    /// Writes a Boolean value (<c>True</c> or <c>False</c>) without a newline. While a read is pending, it appears on its own line above the prompt.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    public void Write(bool value, ConsoleColor color = ConsoleHelper.DefaultColor)
        => this.WriteSpan(value.ToString(), false, color);

    /// <summary>
    /// Writes a Boolean value (<c>True</c> or <c>False</c>) followed by a newline. While a read is pending, it appears above the prompt.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    public void WriteLine(bool value, ConsoleColor color = ConsoleHelper.DefaultColor)
        => this.WriteSpan(value.ToString(), true, color);

    /// <summary>
    /// Writes a character without a newline. While a read is pending, it appears on its own line above the prompt.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    public void Write(char value, ConsoleColor color = ConsoleHelper.DefaultColor)
        => this.WriteSpan([value], false, color);

    /// <summary>
    /// Writes a character followed by a newline. While a read is pending, it appears above the prompt.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    public void WriteLine(char value, ConsoleColor color = ConsoleHelper.DefaultColor)
        => this.WriteSpan([value], true, color);

    /// <summary>
    /// Writes a number without a newline. While a read is pending, it appears on its own line above the prompt.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    public void Write(decimal value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, false, color);
    }

    /// <summary>
    /// Writes a number followed by a newline. While a read is pending, it appears above the prompt.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    public void WriteLine(decimal value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, true, color);
    }

    /// <summary>
    /// Writes a number without a newline. While a read is pending, it appears on its own line above the prompt.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    public void Write(double value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, false, color);
    }

    /// <summary>
    /// Writes a number followed by a newline. While a read is pending, it appears above the prompt.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    public void WriteLine(double value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, true, color);
    }

    /// <summary>
    /// Writes a number without a newline. While a read is pending, it appears on its own line above the prompt.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    public void Write(float value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, false, color);
    }

    /// <summary>
    /// Writes a number followed by a newline. While a read is pending, it appears above the prompt.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    public void WriteLine(float value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, true, color);
    }

    /// <summary>
    /// Writes a number without a newline. While a read is pending, it appears on its own line above the prompt.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    public void Write(int value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, false, color);
    }

    /// <summary>
    /// Writes a number followed by a newline. While a read is pending, it appears above the prompt.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    public void WriteLine(int value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, true, color);
    }

    /// <summary>
    /// Writes a number without a newline. While a read is pending, it appears on its own line above the prompt.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    public void Write(uint value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, false, color);
    }

    /// <summary>
    /// Writes a number followed by a newline. While a read is pending, it appears above the prompt.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    public void WriteLine(uint value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, true, color);
    }

    /// <summary>
    /// Writes a number without a newline. While a read is pending, it appears on its own line above the prompt.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    public void Write(long value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, false, color);
    }

    /// <summary>
    /// Writes a number followed by a newline. While a read is pending, it appears above the prompt.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    public void WriteLine(long value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, true, color);
    }

    /// <summary>
    /// Writes a number without a newline. While a read is pending, it appears on its own line above the prompt.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    public void Write(ulong value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, false, color);
    }

    /// <summary>
    /// Writes a number followed by a newline. While a read is pending, it appears above the prompt.
    /// </summary>
    /// <param name="value">The value to write.</param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    public void WriteLine(ulong value, ConsoleColor color = ConsoleHelper.DefaultColor)
    {
        this.WriteFormatted(value, true, color);
    }

    /// <summary>
    /// Writes text without a newline. While a read is pending, it appears on its own line above the prompt.
    /// </summary>
    /// <param name="message">
    /// The text, which may contain newlines and color escape sequences. An empty span writes nothing.
    /// </param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    /// <remarks>
    /// While a read is pending, every call ends its line, so write a complete line with a single call.
    /// Otherwise, later output continues on the same line, and <c>\r</c> returns to its beginning, for example to update a progress display.
    /// </remarks>
    public void Write(ReadOnlySpan<char> message = default, ConsoleColor color = ConsoleHelper.DefaultColor)
        => this.WriteSpan(message, false, color);

    /// <summary>
    /// Writes text followed by a newline. While a read is pending, it appears above the prompt.
    /// </summary>
    /// <param name="message">
    /// The text, which may contain newlines and color escape sequences. An empty span writes only a newline.
    /// </param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    /// <remarks>The newline is added even if the text already ends with one.</remarks>
    public void WriteLine(ReadOnlySpan<char> message, ConsoleColor color = ConsoleHelper.DefaultColor)
        => this.WriteSpan(message, true, color);

    /// <summary>
    /// Writes text without a newline. While a read is pending, it appears on its own line above the prompt.
    /// </summary>
    /// <param name="message">
    /// The text, which may contain newlines and color escape sequences. <see langword="null"/> or an empty string writes nothing.
    /// </param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    /// <remarks>
    /// While a read is pending, every call ends its line, so write a complete line with a single call.
    /// Otherwise, later output continues on the same line, and <c>\r</c> returns to its beginning, for example to update a progress display.
    /// </remarks>
    public void Write(string? message, ConsoleColor color = ConsoleHelper.DefaultColor)
        => this.WriteSpan(message, false, color);

    /// <summary>
    /// Writes text followed by a newline. While a read is pending, it appears above the prompt.
    /// </summary>
    /// <param name="message">
    /// The text, which may contain newlines and color escape sequences. <see langword="null"/> or an empty string writes only a newline.
    /// </param>
    /// <param name="color">The text color. Omit it to keep the current color.</param>
    /// <remarks>The newline is added even if the text already ends with one.</remarks>
    public void WriteLine(string? message = null, ConsoleColor color = ConsoleHelper.DefaultColor)
        => this.WriteSpan(message, true, color);

    /// <summary>
    /// Gets the options of the read that currently receives input.
    /// </summary>
    /// <param name="options">
    /// When this method returns, a copy of the options passed to the read, or <see langword="null"/> if no read is pending.
    /// </param>
    /// <returns><see langword="true"/> if a read is pending; otherwise, <see langword="false"/>.</returns>
    /// <remarks>
    /// Tells, for example, which <see cref="ReadLineOptions.Prompt"/> is waiting for input.
    /// The copy is equal to the original, but it is another object, so passing it to a read starts a nested read.
    /// </remarks>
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

    /// <summary>
    /// Waits for a key with <see cref="Console.ReadKey(bool)"/>. Prefer a key hook, because this method competes with pending reads for keys,
    /// and does not receive keys from <see cref="EnqueueKey"/>.
    /// </summary>
    /// <param name="intercept"><see langword="true"/> to not display the key.</param>
    /// <returns>The key, or the default value if it cannot be read.</returns>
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

    /// <summary>
    /// Gets a value indicating whether <see cref="Console.KeyAvailable"/> reports a key. <see langword="false"/> if it cannot be determined.
    /// </summary>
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

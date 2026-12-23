# SimplePrompt

![NuGet](https://img.shields.io/nuget/v/SimplePrompt) ![Build and Test](https://github.com/archi-Doc/SimplePrompt/actions/workflows/test.yml/badge.svg)

A .NET console library for editable prompts, multiline input, and output above an active prompt.

- Line editing with custom prompts, input limits, and masking.
- Background output that preserves the prompt and text being edited.
- Input validation, key hooks, nested reads, and programmatic input.
- CJK display widths, surrogate-pair editing, and NativeAOT support.

## Contents

- [Requirements](#requirements)
- [Quick Start](#quick-start)
- [Console Integration](#console-integration)
- [ReadLineOptions](#readlineoptions)
- [Key Bindings](#key-bindings)
- [Features](#features)
  - [Output While Reading](#output-while-reading)
  - [Multiline Input](#multiline-input)
  - [Masked Input](#masked-input)
  - [Input Hooks](#input-hooks)
  - [Nested Reads](#nested-reads)
  - [Queued Input](#queued-input)
  - [Cancellation and Shutdown](#cancellation-and-shutdown)
  - [Screen and Cursor](#screen-and-cursor)
- [SimpleConsole Members](#simpleconsole-members)
- [NativeAOT](#nativeaot)
- [Testing and Coverage](#testing-and-coverage)
- [Performance](#performance)
- [Repository Projects](#repository-projects)

## Requirements

SimplePrompt targets **.NET 11**. Use the .NET 11 SDK (11.0.100 or later) to build this repository.

Interactive input requires a terminal that supports ANSI/VT cursor control, such as Windows Terminal or a Linux/macOS terminal. SimplePrompt enables this support in Windows console windows, where it is off by default. On Unix, SimplePrompt reads terminal input directly and decodes key sequences.

## Quick Start

Add the package to a console application:

```sh
dotnet add package SimplePrompt
```

```csharp
using Arc.Unit;
using SimplePrompt;

var simpleConsole = SimpleConsole.Instance;
simpleConsole.DefaultReadLineOptions = ReadLineOptions.SingleLine with
{
    Prompt = "Command> ",
    CancelOnEscape = true,
};

simpleConsole.WriteLine("Enter a command, press Escape to cancel, or type exit.");
while (true)
{
    var result = await simpleConsole.ReadLineAsync();
    if (result.Kind == InputResultKind.Terminated)
    {
        break;
    }

    if (result.Kind == InputResultKind.Canceled)
    {
        simpleConsole.WriteLine("Canceled.");
        continue;
    }

    if (string.Equals(result.Text, "exit", StringComparison.OrdinalIgnoreCase))
    {
        break;
    }

    simpleConsole.WriteLine($"Command: {result.Text}");
}
```

`ReadLineAsync()` returns `Task<InputResult>`. `InputResult` is provided by `Arc.Unit`:

| Member | Meaning |
| --- | --- |
| `Text` | Submitted text on success; empty for cancellation or termination. |
| `Kind` | `Success`, `Canceled`, or `Terminated`. |
| `IsSuccess` / `IsCanceled` / `IsTerminated` | Shortcuts for testing `Kind`. |

The following examples assume `simpleConsole = SimpleConsole.Instance` and `using SimplePrompt;`.

## Console Integration

Accessing `SimpleConsole.Instance` initializes the singleton once, attempts to select UTF-8 output, and replaces `Console.Out` and `Console.In`.

- `Console.Write()`, `Console.WriteLine()`, and writes through `Console.Out` use SimplePrompt's output handling. They can be called from any thread while a read is pending.
- Synchronous `Console.ReadLine()` and `Console.In.ReadLine()` use single-line input with no prompt, a 1024-code-unit limit, and empty input allowed. They use their own options, independently of `DefaultReadLineOptions`.
- These synchronous reads return null after worker termination, allowing normal end-of-input loops to stop.
- The installed reader only overrides synchronous `ReadLine`; it does not forward general character or block reads to the original reader.
- `Console.Error`, `Console.ReadKey()`, and `Console.KeyAvailable` keep their original behavior. Direct key reads do not consume queued input and may compete with SimplePrompt's input worker.

`SimpleConsole` implements `Arc.Unit.IConsoleService`. Its interface `ReadLineAsync(cancellationToken)` uses `DefaultReadLineOptions`; interface `ReadKey` and `KeyAvailable` call the corresponding `Console` APIs directly.

Rendered output goes to standard output, including when it is redirected, or to the writer that the application installed with `Console.SetOut()` before initialization. Cursor escape sequences can still appear in redirected output. Reading a file or pipe through redirected stdin is not supported by `SimpleConsole.ReadLineAsync()`; preserve the original `Console.In` before initialization if your application needs to read it.

## ReadLineOptions

`ReadLineOptions` is an immutable record. Use `with` to customize a preset, then pass it to `ReadLineAsync(options)` or assign it to `DefaultReadLineOptions`.

```csharp
var options = ReadLineOptions.SingleLine with
{
    Prompt = "Name> ",
    MaxInputLength = 32,
};
var result = await simpleConsole.ReadLineAsync(options);
```

These defaults apply to `new ReadLineOptions()`:

| Property | Default | Meaning |
| --- | --- | --- |
| `Prompt` | `"> "` | Input prompt. May contain newlines, tabs, and escape sequences such as colors; input starts on its last line. |
| `InputColor` | `ConsoleColor.Yellow` | Input text color. |
| `MaxInputLength` | `65536` | Input limit in UTF-16 code units; excess input is discarded. |
| `AllowEmptyInput` | `false` | Allows Enter to submit input with no characters. Blank lines within nonempty multiline input are allowed regardless. |
| `CancelOnEscape` | `false` | Cancels the read when Escape is processed. |
| `MaskingCharacter` | `'\0'` | Display mask; zero disables masking. Does not change the result text. |
| `MultilineDelimiter` | `"""` (three double quotes) | Delimiter for multiline mode. Null or empty disables delimiter mode only. |
| `ContinuationPrompt` | `"# "` | Prompt for subsequent input lines in delimiter or continuation mode. |
| `LineContinuationCharacter` | `'\0'` | Trailing character that continues input onto the next line; zero disables continuation. |
| `KeyInputHook` | `null` | Per-read key interception. See [Input Hooks](#input-hooks). |
| `SubmitHook` | `null` | Submission validation or transformation. See [Input Hooks](#input-hooks). |

`MaxInputLength` excludes prompts, counts a surrogate pair as two code units, and counts each separator between input lines as one. Excess input is truncated without splitting a surrogate pair; nonpositive limits accept no characters. This also applies to continuation lines whose separators are removed from the final result. Text returned by `SubmitHook` is not subject to this limit.

| Preset | Settings |
| --- | --- |
| `SingleLine` | Multiline modes disabled, limit 1024, empty input rejected. |
| `Multiline` | Default options, including the `"""` delimiter. |
| `YesNo` | Single-line input, limit 3 including whitespace, accepting y/yes/n/no after trimming and ignoring case. Returns accepted text unchanged; invalid input prompts again. |

## Key Bindings

| Key | Action |
| --- | --- |
| Enter | Submits input or continues multiline input. |
| Escape | Cancels the read when `CancelOnEscape` is enabled. |
| Backspace | Deletes the preceding character; removes an empty input line when it is not the first. |
| Delete | Deletes the character at the cursor; removes an empty input line when it is neither the first nor the last. |
| Home / End | Moves to the start / end of the current logical input line. |
| Left / Right | Moves by one character, keeping surrogate pairs together. |
| Up / Down | Moves between displayed rows and input lines in multiline mode. |
| Ctrl+U | Clears the current input line. |

Tab, Insert, and command history are not implemented. Editing preserves surrogate pairs but does not treat every Unicode grapheme cluster as a single unit: combining marks and variation selectors are displayed with the preceding character but edited separately. Rendered widths also depend on the terminal.

On Unix, a standalone Escape waits about 100 milliseconds to distinguish it from a terminal key sequence, plus the usual input polling delay.

## Features

### Output While Reading

While a read is pending, output from any thread is placed above the prompt, then the prompt, input, and caret are restored.

```csharp
simpleConsole.WriteLine("Background task completed.", ConsoleColor.Green);
Console.Out.WriteLine("Output through Console.Out works too.");
```

During a pending read, a nonempty `Write()` also ends the output line before redrawing the prompt. Without a pending read, `Write()` does not append a newline. Numeric overloads use the underlying writer's format provider.

`WriteLine()` always appends a newline, including when its argument already ends in `\n`. Calling `Write("text")` followed by `WriteLine()` preserves the text. `Console.Out` also accepts `StringBuilder`, `Rune`, and formatted objects. The halves of a surrogate pair written one after the other are joined.

Carriage returns, backspaces, and tabs keep their usual effect, so progress displays such as `Write("50%\r")` and spinners work while no read is pending. Each output replaces what its row displayed before.

Omit the color argument to leave the output color unchanged. `EnableColor = false` suppresses SimplePrompt-generated color sequences, but does not strip caller-supplied ANSI sequences or disable cursor control. Direct writes to `UnderlyingTextWriter` bypass prompt redrawing and cursor tracking.

On Unix, .NET locks `Console.Out` during every write to the console, and so does SimplePrompt. Do not wait for input while holding that lock, as in `lock (Console.Out) { Console.ReadLine(); }`; the read would never complete.

### Multiline Input

On Enter, an odd number of `MultilineDelimiter` occurrences on the first input line starts delimiter mode. An odd count on a later line ends it. Lines are joined with `\n`, preserving delimiters and blank lines.

```text
> """
# first line
# second line"""
```

The result is `"""\nfirst line\nsecond line"""`.

Alternatively, configure a continuation character:

```csharp
var options = ReadLineOptions.SingleLine with
{
    LineContinuationCharacter = '\\',
};
var result = await simpleConsole.ReadLineAsync(options);
```

```text
> abc\
# def
```

The result is `abcdef`: continuation lines are joined without newlines, removing trailing continuation markers from nonfinal lines. A line without the marker completes the input. Starting from `SingleLine` keeps delimiter mode disabled.

### Masked Input

Use a printable, single-column masking character:

```csharp
var options = ReadLineOptions.SingleLine with
{
    Prompt = "Password> ",
    MaskingCharacter = '*',
};
var result = await simpleConsole.ReadLineAsync(options);
```

Masking preserves input display width, so a wide character can produce multiple mask characters. `result.Text` contains the actual input.

### Input Hooks

`SimpleConsole.KeyInputHook` processes terminal keys and `EnqueueKey()` events before the per-read hook, including while idle. It may rewrite the key through its `ref` parameter. Both `Handled` and `Cancel` discard the key at this global level without canceling a read.

`ReadLineOptions.KeyInputHook` runs after the global hook, key normalization, and the `CancelOnEscape` check. It can return `NotHandled` to continue, `Handled` to discard the key, or `Cancel` to cancel the read:

```csharp
var options = ReadLineOptions.SingleLine with
{
    KeyInputHook = (ref ConsoleKeyInfo keyInfo) =>
        keyInfo.Key == ConsoleKey.F1
            ? KeyInputHookResult.Cancel
            : KeyInputHookResult.NotHandled,
};
var result = await simpleConsole.ReadLineAsync(options);
```

With `CancelOnEscape` enabled, Escape cancels before the per-read hook runs; the global hook can still intercept it. Text queued with `EnqueueLine()` bypasses both key hooks.

`SubmitHook` receives submitted text after multiline processing, input limits, and the empty-input check. Return a string to accept or transform it, or null to start fresh input below the rejected submission:

```csharp
var options = ReadLineOptions.SingleLine with
{
    SubmitHook = text => int.TryParse(text, out _) ? text : null,
};
var result = await simpleConsole.ReadLineAsync(options);
```

The transformed text is not checked again for length or emptiness. Hooks run synchronously on the input worker; keep them short and do not block waiting for another read. A thrown exception faults the read whose hook is running; a global hook exception faults the active read, if any.

### Nested Reads

A new read can start while another is pending. The latest read receives input, and the earlier read resumes when it completes:

```csharp
var outer = simpleConsole.ReadLineAsync(ReadLineOptions.SingleLine with { Prompt = "Outer> " });
var inner = simpleConsole.ReadLineAsync(ReadLineOptions.SingleLine with { Prompt = "Inner> " });

var innerResult = await inner;
var outerResult = await outer;
```

After checking termination and cancellation, passing the same options object as an existing read returns that read's task. It retains the original cancellation token. Distinct options objects can create nested reads even when their values are equal. Omitting options uses the current `DefaultReadLineOptions` object.

Each new read takes a shallow copy of its options; hook delegates and their captured state are shared. `TryGetCurrentReadLineOptions(out var options)` returns that active snapshot, or false with null when no read is pending.

A per-read key hook may start a nested read; remaining keys go to that read. If the hook returns `NotHandled`, the triggering key, including any rewrite, also reaches the new read's key hook. The global hook is not repeated. Return `Handled` to consume the triggering key.

### Queued Input

`EnqueueLine()` queues literal text followed by one submission attempt. It is consumed only when the active read's input is empty; otherwise it remains queued. Input limits, multiline rules, and `SubmitHook` still apply.

```csharp
simpleConsole.EnqueueLine("example");
var result = await simpleConsole.ReadLineAsync(ReadLineOptions.SingleLine);
```

Null or empty text attempts an empty submission. Embedded newlines are literal text, not separate Enter events. Control characters are kept in the result but not displayed. Use `EnqueueKey()` for editing keys or an Enter event; these pass through the key hooks:

```csharp
simpleConsole.EnqueueKey(new ConsoleKeyInfo('a', ConsoleKey.A, false, false, false));
simpleConsole.EnqueueKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false));
```

`BufferKeyInputWhileIdle` defaults to true and retains up to 32768 key events received while no read is pending. Excess keys are discarded. Setting it to false discards keys processed while idle. This setting does not affect queued text.

Larger key bursts during an active read are processed over multiple polls. Accepted text remains subject to `MaxInputLength`.

### Cancellation and Shutdown

A canceled token, Escape with `CancelOnEscape`, or `Cancel` from the per-read key hook completes the read with `InputResultKind.Canceled`. The returned task is not canceled and does not throw `OperationCanceledException` for these normal cancellation paths.

```csharp
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var result = await simpleConsole.ReadLineAsync(
    ReadLineOptions.SingleLine with { CancelOnEscape = true }, cts.Token);
```

Optionally assign an `Arc.Threading.ExecutionGroup` to `ExecutionGroup` to control the worker's lifetime. Termination is observed on the next input poll, normally within 10 milliseconds. It stops input polling and completes pending reads with `InputResultKind.Terminated`. This is permanent shutdown: subsequent reads also return `Terminated`, even if the group is replaced or cleared. With no group assigned, the worker runs until process exit.

Shutdown leaves the installed `Console.In` and `Console.Out` in place. Synchronous `Console.ReadLine()` returns null; output remains available.

### Screen and Cursor

`Clear(false)` erases the visible screen with an ANSI sequence. `Clear(true)` calls `Console.Clear()`. Both redraw active input; clearing terminal scrollback is not guaranteed.

`CursorLeft`, `CursorTop`, and `GetCursorPosition()` return tracked zero-based coordinates. They do not query the terminal when read. `WindowWidth` and `WindowHeight` are refreshed periodically, with minimum values of 30 columns and 10 rows. Accessing these static members also initializes the singleton.

After the window has been resized, the active prompt and input are drawn again at the new width. Input taller than the window displays its last rows; the others appear again when there is room.

Output that bypasses SimplePrompt is not tracked: writes to `Console.OpenStandardOutput()`, `Console.Error`, or `UnderlyingTextWriter`, and child processes sharing the console. On Windows, each new read reads the console's cursor position before drawing its prompt, so the prompt starts at the beginning of a line and editing stays on the prompt row. To write after such output, call `SynchronizeCursorPosition()` first; `CursorLeft` then tells whether the output ended in the middle of a line:

```csharp
// After a child process that shares the console exits.
if (simpleConsole.SynchronizeCursorPosition() && SimpleConsole.CursorLeft > 0)
{
    simpleConsole.WriteLine();
}

simpleConsole.WriteLine("Command cancelled.");
```

`SynchronizeCursorPosition()` returns false and keeps the tracked position when standard output is redirected, and on Unix, where reading the position requires a terminal query whose reply would compete with key input. If a read is pending and the cursor has moved, its prompt and input are redrawn below the output.

## SimpleConsole Members

| Member | Purpose |
| --- | --- |
| `Instance` | Lazily initialized singleton. |
| `ReadLineAsync(options, cancellationToken)` | Starts or retrieves a pending read and returns `Task<InputResult>`. |
| `Write(...)` / `WriteLine(...)` | Writes with optional foreground color; supports bool, char, decimal, double, float, int, uint, long, ulong, string, and `ReadOnlySpan<char>`. |
| `Clear(clearScreenBuffer)` | Clears the screen and redraws active input. |
| `EnqueueLine(text)` / `EnqueueKey(keyInfo)` | Queues a line to submit or a key event. |
| `DefaultReadLineOptions` | Options for reads without explicit options. Initially a new `ReadLineOptions`. |
| `KeyInputHook` | Global key interception. |
| `EnableColor` | Enables library-generated color sequences; initially true. |
| `BufferKeyInputWhileIdle` | Retains idle key input; initially true. |
| `IsReadLineInProgress` | Reports whether any read is pending. |
| `TryGetCurrentReadLineOptions(out options)` | Retrieves the active read's options snapshot. |
| `UnderlyingTextWriter` | Output writer captured at initialization. |
| `ExecutionGroup` | Optional worker lifetime control. |
| `CursorLeft` / `CursorTop` / `GetCursorPosition()` | Static access to tracked cursor coordinates. |
| `SynchronizeCursorPosition()` | Updates the tracked cursor from the console after output that bypassed SimplePrompt (Windows). |
| `WindowWidth` / `WindowHeight` | Static access to cached window dimensions. |

## NativeAOT

SimplePrompt enables `IsAotCompatible` and the .NET trimming and AOT analyzers. Enable `<PublishAot>true</PublishAot>` in the consuming application's project, or pass the property when publishing:

```sh
dotnet publish QuickStart/QuickStart.csproj -c Release -r win-x64 -p:PublishAot=true
```

Publish on the target operating system, using a matching runtime identifier such as `win-x64`, `linux-x64`, or `osx-arm64`. Install the platform's [NativeAOT build prerequisites](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#prerequisites).

`AotSmokeTest` analyzes the entire SimplePrompt assembly, treats trimming and AOT compiler warnings as errors, and exercises input, hooks, Unicode editing, cancellation, and redirected output in the native executable:

```sh
dotnet publish AotSmokeTest/AotSmokeTest.csproj -c Release -r win-x64 -o artifacts/aot -warnaserror
./artifacts/aot/AotSmokeTest.exe
```

On Linux or macOS, publish for that platform and run `./artifacts/aot/AotSmokeTest`. Also verify terminal input, concurrent output, and redirected output through a pseudo-terminal:

```sh
python3 AotSmokeTest/terminal_test.py artifacts/aot/AotSmokeTest
```

CI defines NativeAOT jobs for Windows, Linux, and macOS. Unix input uses .NET's `System.Native` console functions; the pseudo-terminal checks exercise that integration and terminfo loading.

## Testing and Coverage

Run from the repository root:

```sh
dotnet build -c Release
dotnet test --project xUnitTest/xUnitTest.csproj -c Release
dotnet tool restore
dotnet coverage collect -s xUnitTest/coverage.config.xml -f cobertura -o artifacts/coverage.cobertura.xml "dotnet xUnitTest/bin/Release/net11.0/xUnitTest.dll"
```

The [coverage configuration](xUnitTest/coverage.config.xml) measures the SimplePrompt library. CI uploads the Cobertura report as the `code-coverage` artifact. Use the report's line and branch results to identify untested paths; the NativeAOT and pseudo-terminal checks above cover additional runtime integration.

Tests of the singleton share a serialized fixture because it replaces process-wide streams; other display tests drive independent consoles without the input worker. Regression tests cover wrapped prompts, exact row boundaries, wide-character insertion, surrogate pairs, multiline resets, output formatting, and input validation. Display tests feed the output to an xterm-compatible screen model, including deferred wrapping at the right margin, and compare the rendered rows and cursor with the tracked state after randomized editing and window resizing, with and without terminals that rewrap their rows. Allocation tests check warmed-up validation and submission paths. Windows coverage cannot exercise Unix stdin, signals, or pseudo-terminal I/O; use the platform-specific CI jobs for those paths.

On Linux or macOS, test the pseudo-terminal harness itself before running the native executable:

```sh
python3 -m unittest discover -s AotSmokeTest -p 'test_terminal_test.py'
```

## Performance

The input worker reuses one timer, including when an execution group is assigned. Input lines and rows are pooled. Row lookup and cursor restoration use binary search, short cursor sequences use stack buffers, and completed input is copied directly into its result string. Clearing an input line reuses its prompt rows; clearing multiline input removes lines from the end to avoid repeated list shifts.

Queued text is inserted directly from its source span, avoiding staging copies and repeated layout passes. Each update, such as a key press or output above the prompt, is collected in a reused buffer and written to the terminal at once, which avoids flicker. While editing, the text before the change is not drawn again.

Terminal capability initialization reads spans and avoids temporary arrays and concatenated modifier-name strings.

Yes/no validation uses spans without temporary strings. Numeric and supported object output use span formatting; `StringBuilder` output uses stack or pooled buffers. Custom formatters that exceed the buffer fall back to their string representation. A read still allocates its options snapshot, completion task, and result; cold pools and large input may allocate additional storage.

Run the allocation and throughput benchmarks with a null output sink:

```sh
dotnet run --project Benchmark/Benchmark.csproj -c Release -- --filter '*HotPathBenchmark*'
```

These benchmarks run in process and exclude terminal rendering and the input polling delay. They measure yes/no validation, single-line submission, `StringBuilder` output, and an already boxed number. Measure real terminal workloads separately before drawing end-to-end latency conclusions.

## Repository Projects

| Project | Purpose |
| --- | --- |
| `SimplePrompt` | Library and XML API documentation. |
| `QuickStart` | Interactive getting-started example. |
| `Playground` / `Test` | Manual input, prompt, and integration experiments. |
| `DelayTest` | Manual console timing experiments. |
| `xUnitTest` | Automated tests and library coverage configuration. |
| `AotSmokeTest` | NativeAOT, shutdown, and Unix terminal integration checks. |
| `Benchmark` | Cursor access, output, and input allocation benchmarks. |

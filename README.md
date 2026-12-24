# SimplePrompt

![NuGet](https://img.shields.io/nuget/v/SimplePrompt) ![Build and Test](https://github.com/archi-Doc/SimplePrompt/actions/workflows/test.yml/badge.svg)

SimplePrompt is a .NET 11 library for interactive console input. It reads lines with editing, custom prompts, and validation. Any thread can write to the console while a line is being typed: the output appears above the prompt, and the typed text stays intact.

```text
Background task completed.
Command> text being typed
```

- **Line editing**: custom prompts, length limits, masked input, and multiline input.
- **Output while reading**: from any thread, including `Console.WriteLine()`.
- **Hooks**: validate or transform submitted text, and intercept keys.
- **Control**: nested reads, queued input for automation and tests, cancellation, and shutdown.
- **Unicode**: display widths of CJK characters and emoji, and editing of surrogate pairs.
- **NativeAOT**: supported.

## Contents

- [Quick Start](#quick-start)
- [Features](#features)
  - [Read options](#read-options)
  - [Editing keys](#editing-keys)
  - [Output](#output)
  - [Validation](#validation)
  - [Key hooks](#key-hooks)
  - [Multiline input](#multiline-input)
  - [Nested reads](#nested-reads)
  - [Queued input and tests](#queued-input-and-tests)
  - [Cancellation and shutdown](#cancellation-and-shutdown)
  - [Screen and cursor](#screen-and-cursor)
  - [System.Console and IConsoleService](#systemconsole-and-iconsoleservice)
- [API Summary](#api-summary)
- [Notes](#notes)
- [Other Information](#other-information)

## Quick Start

Add the package to a .NET 11 console application:

```sh
dotnet add package SimplePrompt
```

```csharp
using Arc.Unit; // InputResult and InputResultKind
using SimplePrompt;

var simpleConsole = SimpleConsole.Instance; // The only instance. It also takes over Console.Out and Console.In.
var options = ReadLineOptions.SingleLine with
{
    Prompt = "Command> ",
    CancelOnEscape = true,
};

simpleConsole.WriteLine("Enter a command, or exit to quit.");
while (true)
{
    var result = await simpleConsole.ReadLineAsync(options);
    if (result.Kind == InputResultKind.Terminated)
    {// Input was shut down.
        break;
    }
    else if (result.Kind == InputResultKind.Canceled)
    {// Escape was pressed.
        simpleConsole.WriteLine("Canceled.");
        continue;
    }
    else if (result.Text == "exit")
    {
        break;
    }

    simpleConsole.WriteLine($"Command: {result.Text}", ConsoleColor.Green);
}
```

`ReadLineAsync()` returns an `InputResult`, which is defined in the dependency `Arc.Unit`:

| `Kind` | `Text` | Meaning |
| --- | --- | --- |
| `Success` | The input | Enter submitted the input. |
| `Canceled` | Empty | The token, Escape, or a key hook canceled the read. No exception is thrown. |
| `Terminated` | Empty | Input was shut down. Leave input loops, because every later read returns this immediately. |

`IsSuccess`, `IsCanceled`, and `IsTerminated` are shortcuts for testing `Kind`. SimplePrompt never returns `InputResultKind.No`, not even for a yes/no question.

### Common tasks

| Task | Use |
| --- | --- |
| Read one line | `ReadLineAsync(ReadLineOptions.SingleLine with { Prompt = "Name> " })` |
| Ask a yes/no question | `ReadLineOptions.YesNo`; see [Validation](#validation) |
| Read a password | `MaskingCharacter = '*'` |
| Validate or transform input | `SubmitHook = text => int.TryParse(text, out _) ? text : null` |
| Accept an empty line | `AllowEmptyInput = true` |
| Read several lines as one input | [Multiline input](#multiline-input) |
| Wait for a single key | [Key hooks](#key-hooks) |
| Cancel with Escape or after a timeout | `CancelOnEscape = true`, or a `CancellationToken` |
| Shut down input on Ctrl+C | `ExecutionGroup`; see [Cancellation and shutdown](#cancellation-and-shutdown) |
| Write while a read is pending | `WriteLine()` or `Console.WriteLine()` from any thread |
| Enter text from code, or test without a terminal | `EnqueueLine()` and `EnqueueKey()`; see [Queued input and tests](#queued-input-and-tests) |

Some `Console` members must not be used together with SimplePrompt; see [Notes](#notes).

The examples below assume `using Arc.Unit;`, `using SimplePrompt;`, and `var simpleConsole = SimpleConsole.Instance;`.

## Features

### Read options

`ReadLineOptions` is an immutable record. Derive your options from a preset with a `with` expression. Pass them to `ReadLineAsync()`, or assign them to `simpleConsole.DefaultReadLineOptions`, which is used by reads without options.

| Preset | Settings |
| --- | --- |
| `SingleLine` | One line of up to 1024 UTF-16 code units. Suits ordinary prompts. |
| `Multiline` | The same as `new ReadLineOptions()`. Allows multiline input with `"""`. |
| `YesNo` | One line of up to 3 characters, including white space, that accepts only y, yes, n, or no, ignoring case. |

All other settings of the presets have the default values:

| Property | Default | Meaning |
| --- | --- | --- |
| `Prompt` | `"> "` | Text before the input. May contain newlines, tabs, and escape sequences such as colors; the input follows the last line. |
| `ContinuationPrompt` | `"# "` | Text before the second and later lines of multiline input. |
| `InputColor` | `ConsoleColor.Yellow` | Color of the input. `ConsoleHelper.DefaultColor` uses the terminal's color. |
| `MaskingCharacter` | `'\0'` (off) | Character displayed instead of the input, such as `'*'`. The result contains the actual input. |
| `MaxInputLength` | `65536` | Limit in UTF-16 code units, counting each line break as one. Characters beyond it are ignored. |
| `AllowEmptyInput` | `false` | Whether Enter submits empty input. Otherwise, Enter is ignored while the input is empty. White space is not empty. |
| `CancelOnEscape` | `false` | Whether Escape cancels the read. |
| `MultilineDelimiter` | `"""` (three double quotes) | Starts and ends multiline input. `null` disables it. |
| `LineContinuationCharacter` | `'\0'` (off) | At the end of a line, continues the input on the next line. |
| `KeyInputHook` | `null` | Receives each key before it is processed. See [Key hooks](#key-hooks). |
| `SubmitHook` | `null` | Accepts, replaces, or rejects the submitted text. See [Validation](#validation). |

### Editing keys

| Key | Action |
| --- | --- |
| Enter | Submits the input, or starts the next line of multiline input. |
| Escape | Cancels the read if `CancelOnEscape` is set. |
| Left / Right, Home / End | Moves the cursor by one character, or to the start or end of the line. |
| Up / Down | Moves between the rows and lines of multiline input. |
| Backspace / Delete | Deletes the character before or at the cursor. In multiline input, also removes an empty line. |
| Ctrl+U | Clears the current line. |

Keys pressed while no read is pending are kept for the next read. Set `simpleConsole.BufferKeyInputWhileIdle = false` at startup to discard them. A pasted newline acts as Enter, so the remaining pasted lines go to the following reads.

### Output

`Write()` and `WriteLine()` accept strings, `ReadOnlySpan<char>`, `bool`, `char`, and numbers, with an optional text color. Output through `Console.Out` is handled in the same way.

```csharp
var read = simpleConsole.ReadLineAsync(ReadLineOptions.SingleLine with { Prompt = "Command> " });
simpleConsole.WriteLine("Background task completed.", ConsoleColor.Green); // Appears above the prompt.
Console.WriteLine("Output through Console works, too.");
var result = await read;
```

- **While a read is pending**, every call ends its line, even `Write()`. Build the complete line first, and write it with a single call.
- **While no read is pending**, `Write()` leaves the cursor after the text. A carriage return moves it back to the beginning of the line, so `Write($"{percent}%\r")` updates a progress display in place.
- `WriteLine()` adds a newline even if the text already ends with one.
- Text may contain color escape sequences. `simpleConsole.EnableColor = false` disables `InputColor` and the `color` arguments, but does not remove sequences from your text.

### Validation

`SubmitHook` receives the submitted text and returns the text to accept, or `null` to reject it. After a rejection, the prompt appears again with empty input, below the rejected line. A message written by the hook appears above that line.

```csharp
var options = ReadLineOptions.SingleLine with
{
    Prompt = "Port> ",
    SubmitHook = text =>
    {
        if (ushort.TryParse(text, out _))
        {
            return text; // Accept the text. Return another string to replace it.
        }

        simpleConsole.WriteLine("Enter a number from 0 to 65535.", ConsoleColor.Red);
        return null; // Reject the text and prompt again.
    },
};
var result = await simpleConsole.ReadLineAsync(options);
```

The hook is not called for empty input unless `AllowEmptyInput` is set. To offer a default value, combine both:

```csharp
var options = ReadLineOptions.SingleLine with
{
    Prompt = "Host (localhost)> ",
    AllowEmptyInput = true,
    SubmitHook = text => text.Length == 0 ? "localhost" : text,
};
var result = await simpleConsole.ReadLineAsync(options);
```

`YesNo` uses such a hook. Both answers return `Success` with the text as typed, so check the text instead of `IsNo`:

```csharp
var result = await simpleConsole.ReadLineAsync(ReadLineOptions.YesNo with { Prompt = "Continue? [y/n] " });
var yes = result.Text.Trim().StartsWith("y", StringComparison.OrdinalIgnoreCase);
```

### Key hooks

Each key is processed in this order:

1. `SimpleConsole.KeyInputHook`, the global hook. It also receives keys while no read is pending.
2. `CancelOnEscape`.
3. `ReadLineOptions.KeyInputHook`, the hook of the read. Enter arrives without modifiers.
4. Editing.

| Result | Meaning |
| --- | --- |
| `KeyInputHookResult.NotHandled` | Process the key as usual. To replace the key, assign another `ConsoleKeyInfo` to the `ref` parameter. |
| `KeyInputHookResult.Handled` | Discard the key. |
| `KeyInputHookResult.Cancel` | Hook of the read: cancel the read. Global hook: only discard the key. |

This example waits for a single key. Use it instead of `Console.ReadKey()`:

```csharp
ConsoleKeyInfo pressed = default;
var options = ReadLineOptions.SingleLine with
{
    Prompt = "Press any key to continue...",
    KeyInputHook = (ref ConsoleKeyInfo keyInfo) =>
    {
        pressed = keyInfo;
        return KeyInputHookResult.Cancel; // The read returns InputResultKind.Canceled.
    },
};
await simpleConsole.ReadLineAsync(options);
```

Check `KeyChar` for characters, and `Key` for other keys such as F1. On Unix, `Key` is not set for many symbols.

### Multiline input

With `MultilineDelimiter`, a first line that contains the delimiter an odd number of times starts multiline input. A later line that also contains it an odd number of times submits the input. The lines are joined with `\n`, and the delimiters are kept.

```text
> """
# first line
# second line"""
```

```csharp
var result = await simpleConsole.ReadLineAsync(ReadLineOptions.Multiline);
// For the input above, result.Text is "\"\"\"\nfirst line\nsecond line\"\"\"".
```

With `LineContinuationCharacter`, every line that ends with the character continues on the next line. The lines are joined without newlines, and the characters are removed. Here, entering `abc\` and `def` returns `abcdef`:

```csharp
var options = ReadLineOptions.SingleLine with { LineContinuationCharacter = '\\' };
var result = await simpleConsole.ReadLineAsync(options);
```

Use one of the two at a time. `SingleLine` already disables the delimiter.

### Nested reads

A read can start while another one is pending, for example to ask a question from a background task. The newest read receives the input. When it completes, the previous prompt and its text appear again.

```csharp
var command = simpleConsole.ReadLineAsync(ReadLineOptions.SingleLine with { Prompt = "Command> " });
var answer = await simpleConsole.ReadLineAsync(ReadLineOptions.YesNo with { Prompt = "Overwrite? [y/n] " });
var result = await command;
```

Every pending read needs an options object of its own. If a pending read already uses the object, `ReadLineAsync()` returns the task of that read instead of starting another one:

```csharp
var first = simpleConsole.ReadLineAsync();
var same = simpleConsole.ReadLineAsync(); // The task of the first read, because both use DefaultReadLineOptions.
var nested = simpleConsole.ReadLineAsync(simpleConsole.DefaultReadLineOptions with { }); // A copy starts a nested read.
```

### Queued input and tests

`EnqueueLine()` enters and submits text, and `EnqueueKey()` presses a key. Both can be called before or during a read, and do not need a terminal.

```csharp
simpleConsole.EnqueueLine("example");
var result = await simpleConsole.ReadLineAsync(ReadLineOptions.SingleLine); // "example"
```

```csharp
simpleConsole.EnqueueKey(new ConsoleKeyInfo('a', ConsoleKey.A, shift: false, alt: false, control: false));
simpleConsole.EnqueueKey(new ConsoleKeyInfo('\r', ConsoleKey.Enter, shift: false, alt: false, control: false));
```

- Texts are submitted in order. Each waits for a read whose input is empty, so it never mixes with typed text.
- Waiting texts are entered before waiting keys, regardless of the order of the calls.
- For multiline input, queue all lines as one text, such as `"\"\"\"\nfirst\nsecond\"\"\""`. Newlines in the text do not submit it.
- Texts skip the key hooks. `MaxInputLength`, `AllowEmptyInput`, and `SubmitHook` still apply.

To test a program without a terminal, queue its input, and capture its output:

```csharp
var output = new StringWriter();
Console.SetOut(output); // Before the first access to SimpleConsole.Instance.
```

- The output contains escape sequences and repeated prompts. Remove the sequences with the regular expression `\e\[[0-9;?]*[A-Za-z]`, and check whether the rest contains the expected messages.
- Several threads write the output, so read it after the program has finished, or use a thread-safe writer.
- `TryGetCurrentReadLineOptions()` tells which read is waiting for input, for example by its `Prompt`.
- Tests in the same process share the instance. Do not run them in parallel, and terminate the `ExecutionGroup` only at the end.

### Cancellation and shutdown

A `CancellationToken` cancels one read. The prompt stays on the screen, and later output starts on the next line.

```csharp
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var result = await simpleConsole.ReadLineAsync(ReadLineOptions.SingleLine, cts.Token);
if (result.IsCanceled)
{
    simpleConsole.WriteLine("No input within 30 seconds.");
}
```

With `CancelOnEscape`, check `cts.IsCancellationRequested` to distinguish a timeout from Escape.

`ExecutionGroup` shuts down all input. When the group is terminated, pending and later reads return `Terminated`. This is permanent, but output still works. By default, Ctrl+C ends the process; this example shuts down input instead:

```csharp
using Arc.Threading; // ExecutionRoot

var root = new ExecutionRoot();
simpleConsole.ExecutionGroup = root;
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // Do not end the process.
    root.RequestTermination();
};
```

A pending read does not keep the process alive after `Main` has returned.

### Screen and cursor

- `Clear(false)` erases the visible screen, and `Clear(true)` calls `Console.Clear()`. Both display the prompt and input of a pending read again.
- The static members `WindowWidth`, `WindowHeight`, `CursorLeft`, `CursorTop`, and `GetCursorPosition()` return tracked values without querying the terminal.
- After the window has been resized, the prompt and input are displayed again. If they are taller than the window, the last rows are shown.

Output of a child process, `Console.Error`, and `UnderlyingTextWriter` is not tracked. On Windows, a new read adjusts to the actual cursor position. To write after such output, call `SynchronizeCursorPosition()` first:

```csharp
// A child process that shares the console has exited.
if (simpleConsole.SynchronizeCursorPosition() && SimpleConsole.CursorLeft > 0)
{
    simpleConsole.WriteLine(); // Its output ended in the middle of a line.
}
```

On Unix, or if output is redirected, `SynchronizeCursorPosition()` returns `false` and changes nothing.

### System.Console and IConsoleService

The first access to `SimpleConsole.Instance` replaces `Console.Out` and `Console.In`, and sets the output encoding to UTF-8 if possible.

| Member | Behavior |
| --- | --- |
| `Console.Write()`, `Console.WriteLine()`, `Console.Out` | Handled like `Write()` and `WriteLine()`. |
| `Console.ReadLine()` | Reads one line of up to 1024 UTF-16 code units without a prompt. May return an empty string. Returns `null` after shutdown. Blocks the calling thread, as does `Console.In.ReadLineAsync()`. |
| `Console.Read()`, `Console.In.ReadToEnd()` | Report the end of input. |
| `Console.ReadKey()`, `Console.KeyAvailable` | Not replaced. They compete with SimplePrompt for keys, so use a [key hook](#key-hooks). |
| `Console.Error` | Not replaced and not tracked. See [Screen and cursor](#screen-and-cursor). |

`SimpleConsole` implements `Arc.Unit.IConsoleService`, so it can be injected. Its `ReadLineAsync()` uses `DefaultReadLineOptions`, and its `ReadKey()` and `KeyAvailable` call `Console` directly.

```csharp
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddSingleton<IConsoleService>(SimpleConsole.Instance);
```

## API Summary

All public types are in the namespace `SimplePrompt`. Every public member is listed here and has XML documentation; `SimplePrompt.xml` also describes internal members. The members of `SimpleConsole` can be called from any thread.

| Member of `SimpleConsole` | Purpose |
| --- | --- |
| `static Instance` | The only instance. There is no public constructor, and nothing needs to be disposed. |
| `Task<InputResult> ReadLineAsync(ReadLineOptions? options = null, CancellationToken cancellationToken = default)` | Reads input. `null` uses `DefaultReadLineOptions`. |
| `Write(value, ConsoleColor color)`, `WriteLine(value, ConsoleColor color)` | Writes a `string`, `ReadOnlySpan<char>`, `bool`, `char`, `int`, `uint`, `long`, `ulong`, `float`, `double`, or `decimal`. `color` is optional. For other types, use an interpolated string. |
| `ReadLineOptions DefaultReadLineOptions` | Options of reads without options. Initially `new ReadLineOptions()`, which allows multiline input. |
| `KeyInputHook? KeyInputHook` | Global key hook. |
| `EnqueueLine(string? text)`, `EnqueueKey(ConsoleKeyInfo keyInfo)` | Queues input. |
| `bool BufferKeyInputWhileIdle` | Keeps keys pressed while no read is pending (up to 32768). Default: `true`. |
| `bool EnableColor` | Applies `InputColor` and `color` arguments. Default: `true`. |
| `ExecutionGroup? ExecutionGroup` | Shuts down input when it is terminated (`Arc.Threading`). |
| `bool IsReadLineInProgress` | Whether a read is pending. |
| `bool TryGetCurrentReadLineOptions(out ReadLineOptions options)` | Gets a copy of the options of the read that receives input. Returns `false` if no read is pending. |
| `Clear(bool clearScreenBuffer)` | Clears the screen and keeps the prompt and input. |
| `bool SynchronizeCursorPosition()` | Reads the actual cursor position (Windows). |
| `TextWriter UnderlyingTextWriter` | The original `Console.Out`. Writes text unchanged. |
| `static int CursorLeft`, `CursorTop`, `WindowWidth`, `WindowHeight` | Tracked cursor position (from 0) and window size (at least 30 × 10). |
| `static (int Left, int Top) GetCursorPosition()` | Tracked cursor position. |

The other public types are the record `ReadLineOptions` (see [Read options](#read-options)), the delegates `KeyInputHookResult KeyInputHook(ref ConsoleKeyInfo keyInfo)` and `string? SubmitHook(string text)`, and the enum `KeyInputHookResult`.

## Notes

**Console**

- Access `SimpleConsole.Instance` at startup, before other code, such as a logger, stores `Console.Out`. Do not call `Console.SetOut()` or `Console.SetIn()` afterwards.
- Use `Prompt` for labels. After `Console.Write("Name: ")`, a read starts on the next line.
- Do not use `Console.ReadKey()` or `Console.KeyAvailable`, which compete with SimplePrompt for keys. Use a key hook.
- Do not use `Console.Clear()`, `Console.SetCursorPosition()`, or escape sequences that move the cursor, because the cursor is tracked. Use `simpleConsole.Clear()`.
- Use the `color` argument instead of `Console.ForegroundColor`, which would also color the prompt.
- **Redirected input** (a file or a pipe) is ignored, so reads wait until text is queued or the read is canceled. If your program also accepts redirected input, check `Console.IsInputRedirected`, and read `Console.In` before accessing `SimpleConsole`.
- **Redirected output** contains escape sequences, such as `\e[K` at the end of each line. Use `simpleConsole.UnderlyingTextWriter` for output that other programs read.

**Reads and hooks**

- Hooks run on the input worker. Return quickly, and never wait for a read, for example with `ReadLineAsync().Result`: it would not complete.
- A hook may start a read without waiting for it. A key hook that does so should return `Handled`, or the nested read receives the key, too.
- If a hook throws an exception, the task of the read fails with it. Cancellation and shutdown do not throw exceptions.
- On Unix, do not wait for input while holding `lock (Console.Out)`: the read would not complete.

**Limitations**

- History, completion, and overwrite mode are not implemented.
- Combining marks and variation selectors are displayed with the preceding character, but edited separately.
- The terminal must support ANSI/VT escape sequences, like Windows Terminal and Linux/macOS terminals. In the classic Windows console, SimplePrompt enables them.

## Other Information

### Dependencies

`Arc.Collections`, `Arc.Threading`, and `Arc.Unit` are installed with the package. SimplePrompt targets .NET 11 only.

### NativeAOT

SimplePrompt is compatible with trimming and NativeAOT. Publish on the target operating system with the [NativeAOT prerequisites](https://learn.microsoft.com/dotnet/core/deploying/native-aot/#prerequisites) installed:

```sh
dotnet publish -c Release -r win-x64 -p:PublishAot=true
```

### Performance

- Input is polled every 10 milliseconds. On Unix, Escape takes about 100 milliseconds longer, to distinguish it from other key sequences.
- Each update is written to the terminal at once, which avoids flicker. While editing, only the changed part is written.
- Buffers are pooled. A read allocates its options copy, task, and result; editing and writing text or numbers normally do not allocate.

### Renamed members

These members were renamed after version 0.27. See [SimplePrompt Rename](https://github.com/archi-Doc/SimplePrompt/blob/main/doc/SimplePrompt%20Rename.md) for details.

| Old | New |
| --- | --- |
| `ReadLine()` | `ReadLineAsync()` |
| `DefaultOptions` | `DefaultReadLineOptions` |
| `EnqueueInput()` | `EnqueueLine()` |
| `Clear(clearBuffer)` | `Clear(clearScreenBuffer)` |
| `TextInputHook` | `SubmitHook` |
| `MultilinePrompt` | `ContinuationPrompt` |

### Build and test

Use the .NET 11 SDK in the root of the [repository](https://github.com/archi-Doc/SimplePrompt):

```sh
dotnet build -c Release
dotnet test --project xUnitTest/xUnitTest.csproj -c Release
```

Measure the coverage of the library:

```sh
dotnet tool restore
dotnet coverage collect -s xUnitTest/coverage.config.xml -f cobertura -o artifacts/coverage.cobertura.xml "dotnet xUnitTest/bin/Release/net11.0/xUnitTest.dll"
```

Test the NativeAOT executable. On Linux and macOS, `terminal_test.py` also tests it in a pseudo-terminal:

```sh
dotnet publish AotSmokeTest/AotSmokeTest.csproj -c Release -r linux-x64 -o artifacts/aot -warnaserror
./artifacts/aot/AotSmokeTest
python3 AotSmokeTest/terminal_test.py artifacts/aot/AotSmokeTest
```

Run the benchmarks:

```sh
dotnet run --project Benchmark/Benchmark.csproj -c Release -- --filter '*HotPathBenchmark*'
```

### Repository

| Project | Contents |
| --- | --- |
| `SimplePrompt` | The library. |
| `QuickStart` | A small interactive example. |
| `Playground`, `Test`, `DelayTest` | Manual experiments. |
| `xUnitTest` | Unit tests, including a terminal emulator that checks the displayed rows and cursor. |
| `AotSmokeTest` | NativeAOT and terminal tests. CI runs them on Windows, Linux, and macOS. |
| `Benchmark` | Benchmarks. |

### License

SimplePrompt is released under the [MIT License](https://github.com/archi-Doc/SimplePrompt/blob/main/LICENSE). [LICENSE.Full.md](https://github.com/archi-Doc/SimplePrompt/blob/main/LICENSE.Full.md) includes the licenses of third-party code.

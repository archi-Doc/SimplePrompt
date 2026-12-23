// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Arc;
using Arc.Collections;
using Arc.Unit;

namespace SimplePrompt.Internal;

/// <summary>
/// Represents a single ReadLine operation: the prompt, the input lines and the task to be completed.
/// </summary>
internal sealed class ReadLineInstance
{
    public const int CharBufferSize = 1024;
    private const int PoolSize = 4;

    #region ObjectPool

    private static readonly ObjectPool<ReadLineInstance> Pool = new(() => new(), PoolSize);

    public static ReadLineInstance Rent(SimpleConsole simpleConsole, ReadLineOptions options, CancellationToken cancellationToken)
    {
        var obj = Pool.Rent();
        obj.Initialize(simpleConsole, options, cancellationToken);
        return obj;
    }

    public static void Return(ReadLineInstance obj)
    {
        obj.Uninitialize();
        Pool.Return(obj);
    }

    #endregion

    #region FieldAndProperty

    public ReadLineOptions Options => this.options;

    /// <summary>
    /// Gets the <see cref="ReadLineOptions"/> instance passed by the caller.<br/>
    /// <see cref="Options"/> is a copy, so this reference is kept in order to identify duplicate ReadLine calls.
    /// </summary>
    public ReadLineOptions? OptionsSource { get; private set; }

    public RawConsole RawConsole => this.simpleConsole.RawConsole;

    public TaskCompletionSource<InputResult> TaskCompletionSource { get; private set; }

    public CancellationToken CancellationToken { get; private set; }

    public char[] CharBuffer { get; private set; } = new char[CharBufferSize];

    public int CharPosition { get; set; }

    public List<SimpleTextLine> LineList { get; private set; } = new();

    public SimpleTextLocation CurrentLocation { get; private set; } = new();

    public ReadLineMode Mode { get; private set; }

    public int FirstInputIndex { get; private set; }

    private SimpleConsole simpleConsole;
    private ReadLineOptions options = ReadLineOptions.SingleLine;

    #endregion

    public ReadLineInstance()
    {
        this.simpleConsole = default!;
        this.TaskCompletionSource = default!;
    }

    public void Initialize(SimpleConsole simpleConsole, ReadLineOptions options, CancellationToken cancellationToken)
    {
        this.simpleConsole = simpleConsole;
        this.ReleaseLines();
        this.CharPosition = 0; // The instance is pooled, so the pending character buffer must be reset.
        this.TaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
        this.CancellationToken = cancellationToken;
        this.CurrentLocation.Initialize(simpleConsole, this);
        this.OptionsSource = options;
        this.options = options with { };
    }

    public void Uninitialize()
    {
        this.Clear();
        this.CharBuffer.AsSpan(0, this.CharPosition).Clear();
        this.CharPosition = 0;
        this.CancellationToken = default;
        this.TaskCompletionSource = default!;
        this.options = ReadLineOptions.SingleLine;
        this.simpleConsole = default!;
        this.OptionsSource = default;
        this.CurrentLocation.Uninitialize();
    }

    /// <summary>
    /// Determines whether the read has no input, including characters waiting to be inserted by default.
    /// </summary>
    /// <param name="includeBufferedCharacters">Whether to count the pending character buffer.</param>
    /// <returns>Whether the input is empty.</returns>
    public bool IsEmptyInput(bool includeBufferedCharacters = true)
    {
        if (includeBufferedCharacters && this.CharPosition > 0)
        {
            return false;
        }

        foreach (var x in this.LineList)
        {
            if (x.IsInput && x.InputLength > 0)
            {
                return false;
            }
        }

        // Empty input
        return true;
    }

    public string? ProcessInput(ConsoleKeyInfo keyInfo, ReadOnlySpan<char> charBuffer)
    {
        var line = this.LineList[this.CurrentLocation.LineIndex];
        if (line.ProcessInternal(keyInfo, charBuffer))
        {// Exit input mode and return the concatenated string.
            if (!string.IsNullOrEmpty(this.Options.MultilineDelimiter) &&
                (BaseHelper.CountOccurrences(line.InputSpan, this.Options.MultilineDelimiter) % 2) > 0)
            {// Multiple line (Delimiter)
                if (line.Index == this.FirstInputIndex)
                {// Start
                    this.Mode = ReadLineMode.Delimiter;
                }
                else
                {// End
                    this.Mode = default;
                }
            }

            var lineContinuation = false;
            if (this.Mode == ReadLineMode.Singleline)
            {// Single line mode -> Multiple line mode
                if (this.Options.LineContinuationCharacter != default)
                {
                    if (line.InputLength > 0 && line.InputSpan[^1] == this.Options.LineContinuationCharacter)
                    {// Multiple line (LineContinuation)
                        this.Mode = ReadLineMode.LineContinuation;
                    }
                }
            }
            else if (this.Mode == ReadLineMode.LineContinuation)
            {
                if (line.InputLength > 0 && line.InputSpan[^1] == this.Options.LineContinuationCharacter)
                {// Multiple line (LineContinuation)
                }
                else
                {
                    lineContinuation = true;
                    this.Mode = default;
                }
            }

            if (this.Mode.IsMultiline())
            {
                if (line.Index == (this.LineList.Count - 1))
                {// New InputBuffer
                    if (!this.IsLengthWithinLimit(1))
                    {// Exceeding max length
                        return null;
                    }

                    // Start the new line below every row of the last line, wherever the caret is.
                    this.CurrentLocation.CursorLast();
                    var previousLine = this.LineList[this.LineList.Count - 1];
                    line = SimpleTextLine.Rent(this.simpleConsole, this, this.LineList.Count, this.Options.ContinuationPrompt.AsSpan(), true);
                    this.LineList.Add(line);
                    line.Top = previousLine.Top + previousLine.Height;

                    this.simpleConsole.WriteNewLine();
                    line.Draw(0, true, CursorOperation.None);
                    this.CurrentLocation.Reset(line);

                    return null;
                }
                else
                {// Next line
                    this.CurrentLocation.ChangeLine(1);
                    return null;
                }
            }

            string result;
            if (lineContinuation)
            {// A\ B\ -> AB
                var length = 0;
                for (var i = this.FirstInputIndex; i < this.LineList.Count; i++)
                {
                    var input = this.LineList[i].InputSpan;
                    length += input.Length;
                    if (i != this.LineList.Count - 1 && !input.IsEmpty && input[^1] == this.Options.LineContinuationCharacter)
                    {
                        length--;
                    }
                }

                result = string.Create(length, this, static (span, instance) =>
                {
                    var lines = instance.LineList;
                    for (var i = instance.FirstInputIndex; i < lines.Count; i++)
                    {
                        var inputSpan = lines[i].InputSpan;
                        if (i != (lines.Count - 1) && inputSpan.Length > 0 && inputSpan[^1] == instance.Options.LineContinuationCharacter)
                        {
                            inputSpan = inputSpan.Slice(0, inputSpan.Length - 1);
                        }

                        inputSpan.CopyTo(span);
                        span = span.Slice(inputSpan.Length);
                    }
                });
            }
            else
            {// Preserve delimiters and join logical input lines with LF.
                if (this.LineList.Count == this.FirstInputIndex + 1)
                {
                    return this.LineList[this.FirstInputIndex].InputSpan.ToString();
                }

                var length = this.LineList[this.FirstInputIndex].InputLength;
                for (var i = this.FirstInputIndex + 1; i < this.LineList.Count; i++)
                {
                    length += 1 + this.LineList[i].InputLength;
                }

                result = string.Create(length, this, static (span, instance) =>
                {
                    var lines = instance.LineList;
                    var isFirst = true;
                    for (var i = instance.FirstInputIndex; i < lines.Count; i++)
                    {
                        if (!isFirst)
                        {
                            span[0] = '\n';
                            span = span.Slice(1);
                        }
                        else
                        {
                            isFirst = false;
                        }

                        var inputSpan = lines[i].InputSpan;
                        inputSpan.CopyTo(span);
                        span = span.Slice(inputSpan.Length);
                    }
                });
            }

            return result;
        }
        else
        {
            return null;
        }
    }

    /// <summary>
    /// Moves and draws the lines below a line whose height has changed. Rows above the window are displayed again if there is room.
    /// </summary>
    /// <param name="index">The index of the first line to be moved.</param>
    /// <param name="diff">The number of rows to move down, or up if negative.</param>
    /// <remarks>The caller moves the cursor to the caret.</remarks>
    public void MoveLines(int index, int diff)
    {
        var lastLine = this.LineList[this.LineList.Count - 1];
        if (diff > 0 && index < this.LineList.Count)
        {// The lines may move below the window.
            this.simpleConsole.ScrollToFit(lastLine.Top + lastLine.Height + diff);
        }

        for (var i = index; i < this.LineList.Count; i++)
        {
            this.LineList[i].Top += diff;
        }

        var previousBottom = lastLine.Top + lastLine.Height - diff;
        if (diff < 0 && this.LineList[0].Top < 0)
        {
            this.simpleConsole.SetCursorPosition(0, 0, CursorOperation.Hide);
            this.Redraw();
        }
        else
        {
            for (var i = index; i < this.LineList.Count; i++)
            {
                this.LineList[i].Draw(0, true, CursorOperation.Hide);
            }
        }

        for (var i = lastLine.Top + lastLine.Height; i < previousBottom; i++)
        {// Clear the rows freed below the last line.
            this.simpleConsole.ClearRow(i);
        }
    }

    public void TryDeleteLine(int index, bool backspace)
    {
        if (index <= this.FirstInputIndex ||
            index >= this.LineList.Count)
        {
            return;
        }

        var lineToDelete = this.LineList[index];
        var height = lineToDelete.Height;
        this.LineList.RemoveAt(index);
        SimpleTextLine.Return(lineToDelete);
        for (var i = index; i < this.LineList.Count; i++)
        {
            this.LineList[i].Index = i;
        }

        if (this.LineList.Count == this.FirstInputIndex + 1)
        {
            this.Mode = ReadLineMode.Singleline;
        }

        this.MoveLines(index, -height);

        if (backspace || index == this.LineList.Count)
        {// The end of the previous line
            this.CurrentLocation.Reset(this.LineList[index - 1], CursorOperation.Show, true);
        }
        else
        {
            this.CurrentLocation.Reset(this.LineList[index], CursorOperation.Show);
        }
    }

    /// <summary>
    /// Wraps every line at the current window width.
    /// </summary>
    public void ArrangeRows()
    {
        foreach (var x in this.LineList)
        {
            x.Rows[0].Arrange();
        }
    }

    /// <summary>
    /// Gets the input length in UTF-16 code units, counting each separator between input lines as one.
    /// </summary>
    /// <returns>The length.</returns>
    public int GetTotalInputLength()
    {
        var length = 0;
        var isFirst = true;
        for (var i = 0; i < this.LineList.Count; i++)
        {
            var line = this.LineList[i];
            if (!line.IsInput)
            {
                continue;
            }

            if (isFirst)
            {
                isFirst = false;
            }
            else
            {
                length += 1; // New line
            }

            length += line.InputLength;
        }

        return length;
    }

    public bool IsLengthWithinLimit(int dif)
        => (this.GetTotalInputLength() + dif) <= this.Options.MaxInputLength;

    /// <summary>
    /// Gets the remaining UTF-16 code units before <see cref="ReadLineOptions.MaxInputLength"/> is reached.
    /// </summary>
    /// <returns>The remaining length.</returns>
    public int GetRemainingLength()
        => this.Options.MaxInputLength - this.GetTotalInputLength();

    /// <summary>
    /// Moves the cursor to the start of the first line.
    /// </summary>
    /// <param name="cursorOperation">The cursor operation.</param>
    public void ResetCursor(CursorOperation cursorOperation)
    {
        if (this.LineList.Count > 0)
        {
            this.simpleConsole.SetCursorPosition(0, this.LineList[0].Top, cursorOperation);
        }
    }

    public void Reset()
    {
        this.Mode = default;
        for (var i = this.LineList.Count - 1; i > this.FirstInputIndex; i--)
        {
            var listToRemove = this.LineList[i];
            this.LineList.RemoveAt(i);
            SimpleTextLine.Return(listToRemove);
        }

        this.LineList[this.FirstInputIndex].Clear();
    }

    public void Clear()
    {
        this.Mode = default;
        this.FirstInputIndex = 0;

        this.ReleaseLines();
    }

    /// <summary>
    /// Draws the prompt and input from the cursor, which must be at the beginning of a row, and leaves the cursor at the end of the input.
    /// </summary>
    /// <param name="includeHiddenRows">
    /// Whether to write all rows of input taller than the window, so that the first ones scroll out of it.
    /// By default they are omitted, since they have been displayed before and would be repeated in the scrollback.
    /// </param>
    public void Redraw(bool includeHiddenRows = false)
    {
        if (this.LineList.Count == 0)
        {
            return;
        }

        var hiddenRows = 0;
        if (!includeHiddenRows)
        {
            foreach (var x in this.LineList)
            {
                hiddenRows += x.Height;
            }

            hiddenRows = Math.Max(0, hiddenRows - this.simpleConsole._windowHeight);
        }

        var top = this.simpleConsole._cursorTop - hiddenRows;
        var newLine = false;
        foreach (var x in this.LineList)
        {
            x.Top = top;
            top += x.Height;
            if (hiddenRows >= x.Height)
            {
                hiddenRows -= x.Height;
                continue;
            }

            if (newLine)
            {
                this.RawConsole.WriteInternal(ConsoleHelper.NewLineSpan);
            }

            var row = x.Rows[hiddenRows];
            hiddenRows = 0;
            newLine = true;
            x.WriteText(row.Start, row);
            this.RawConsole.WriteInternal(ConsoleHelper.EraseToEndOfLineSpan);
        }

        var lastRows = this.LineList[this.LineList.Count - 1].Rows;
        this.simpleConsole.TrackCursor(lastRows[lastRows.Count - 1].Width, top - 1);
    }

    internal void Prepare()
    {
        // For a multi-line prompt, multiple SimpleTextLine instances are created and the input follows the last one.
        var prompt = this.Options.Prompt.AsSpan();
        int index;
        while ((index = BaseHelper.IndexOfLfOrCrLf(prompt, out var newLineLength)) >= 0)
        {
            this.LineList.Add(SimpleTextLine.Rent(this.simpleConsole, this, this.LineList.Count, prompt.Slice(0, index), false));
            prompt = prompt.Slice(index + newLineLength);
        }

        this.FirstInputIndex = this.LineList.Count;
        this.LineList.Add(SimpleTextLine.Rent(this.simpleConsole, this, this.LineList.Count, prompt, true));

        this.RawConsole.WriteInternal(ConsoleHelper.HideCursorSpan);
        this.Redraw(true);
        this.CurrentLocation.Reset(CursorOperation.Show);
    }

    private void ReleaseLines()
    {
        foreach (var x in this.LineList)
        {
            SimpleTextLine.Return(x);
        }

        this.LineList.Clear();
    }
}

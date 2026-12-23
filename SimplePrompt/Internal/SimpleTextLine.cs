// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Arc;
using Arc.Collections;
using Arc.Unit;

#pragma warning disable SA1143
#pragma warning disable SA1202 // Elements should be ordered by access
#pragma warning disable SA1401 // Fields should be private

namespace SimplePrompt.Internal;

/// <summary>
/// Stores a logical prompt/input line and its wrapped display rows.
/// </summary>
internal sealed class SimpleTextLine
{
    private const int PoolSize = 32;
    private const int InitialBufferSize = 256;

    #region ObjectPool

    private static readonly ObjectPool<SimpleTextLine> Pool = new(() => new(), PoolSize);

    public static SimpleTextLine Rent(SimpleConsole simpleConsole, ReadLineInstance readLineInstance, int index, ReadOnlySpan<char> prompt, bool isInput)
    {
        var obj = Pool.Rent();
        obj.Initialize(simpleConsole, readLineInstance, index, prompt, isInput);
        return obj;
    }

    public static void Return(SimpleTextLine obj)
    {
        obj.Uninitialize();
        Pool.Return(obj);
    }

    #endregion

    #region FiendAndProperty

    private readonly List<SimpleTextRow> rows = new();
    private char[] charArray = new char[InitialBufferSize];
    private byte[] widthArray = new byte[InitialBufferSize];

    public SimpleConsole SimpleConsole { get; private set; }

    public ReadLineInstance ReadLineInstance { get; private set; }

    public int WindowWidth => this.SimpleConsole._windowWidth;

    public int Index { get; internal set; }

    public bool IsInput { get; private set; }

    public int Top { get; set; }

    public int InitialCursorPosition { get; private set; }

    public int InitialRowIndex { get; private set; }

    public int Height => this.rows.Count;

    public int PromptLength { get; private set; }

    public int InputLength { get; private set; }

    public int TotalLength => this.PromptLength + this.InputLength;

    internal List<SimpleTextRow> Rows => this.rows;

    internal char[] CharArray => this.charArray;

    internal byte[] WidthArray => this.widthArray;

    #endregion

    private SimpleTextLine()
    {
        this.SimpleConsole = default!;
        this.ReadLineInstance = default!;
    }

    /// <summary>
    /// Gets a value indicating whether the text fills its last row, so that the cursor is on the empty row which follows it.
    /// </summary>
    public bool EndsWithEmptyRow => this.rows.Count > 1 && this.rows[this.rows.Count - 1].Width == 0;

    internal ReadOnlySpan<char> InputSpan => this.charArray.AsSpan(this.PromptLength, this.InputLength);

    public bool ProcessInternal(ConsoleKeyInfo keyInfo, ReadOnlySpan<char> charBuffer)
    {
        if (charBuffer.Length > 0)
        {
            this.ProcessCharBuffer(charBuffer);
        }

        if (keyInfo.Key != ConsoleKey.None)
        {// Control
            var key = keyInfo.Key;
            if (key == ConsoleKey.Enter)
            {// Exit or Multiline """
                if (!this.ReadLineInstance.Options.AllowEmptyInput)
                {
                    if (this.ReadLineInstance.IsEmptyInput(includeBufferedCharacters: false))
                    {// Empty input
                        return false;
                    }
                }

                return true;
            }
            else if (key == ConsoleKey.Backspace)
            {
                this.ProcessDelete(true);
            }
            else if (key == ConsoleKey.Delete)
            {
                this.ProcessDelete(false);
            }
            else if (key == ConsoleKey.U && keyInfo.Modifiers == ConsoleModifiers.Control)
            {// Ctrl+U: Clear line
                this.ClearLine();
            }
            else if (key == ConsoleKey.Home)
            {
                this.ReadLineInstance.CurrentLocation.MoveFirst();
            }
            else if (key == ConsoleKey.End)
            {
                this.ReadLineInstance.CurrentLocation.MoveLast();
            }
            else if (key == ConsoleKey.LeftArrow)
            {
                this.ReadLineInstance.CurrentLocation.MoveLeft(true);
            }
            else if (key == ConsoleKey.RightArrow)
            {
                this.ReadLineInstance.CurrentLocation.MoveRight();
            }
            else if (key == ConsoleKey.UpArrow)
            {// History or move line
                if (this.ReadLineInstance.Mode.IsMultiline())
                {// Up
                    this.ReadLineInstance.CurrentLocation.MoveHorizontal(true);
                    // this.ReadLineInstance.CurrentLocation.ChangeLine(-1, true);
                }
                else
                {// History
                }

                return false;
            }
            else if (key == ConsoleKey.DownArrow)
            {// History or move line
                if (this.ReadLineInstance.Mode.IsMultiline())
                {// Down
                    this.ReadLineInstance.CurrentLocation.MoveHorizontal(false);
                }
                else
                {// History
                }

                return false;
            }
            else if (key == ConsoleKey.Insert)
            {// Toggle insert mode
                // Overtype mode is not implemented yet.
                // this.InputConsole.IsInsertMode = !this.InputConsole.IsInsertMode;
            }
        }

        return false;
    }

    public override string ToString()
        => this.rows.Count == 0 ? string.Empty : $"{this.rows.Count} lines: {this.rows[0].ToString()}";

    internal bool TryGetRowFromArrayPosition(int arrayPosition, [MaybeNullWhen(false)] out SimpleTextRow row)
    {
        row = this.Rows[this.Rows.Count - 1];
        if (arrayPosition >= row.Start &&
            arrayPosition <= row.End)
        {
            return true;
        }

        var low = 0;
        var high = this.Rows.Count - 2;
        while (low <= high)
        {
            var i = low + ((high - low) / 2);
            row = this.Rows[i];
            if (arrayPosition < row.Start)
            {
                high = i - 1;
            }
            else if (arrayPosition >= row.End)
            {
                low = i + 1;
            }
            else
            {
                return true;
            }
        }

        row = default;
        return false;
    }

    /// <summary>
    /// Determines whether the UTF-16 code unit is the second half of a surrogate pair.
    /// </summary>
    /// <param name="position">The UTF-16 position in the line.</param>
    /// <returns><see langword="true"/> if the preceding code unit is the first half.</returns>
    internal bool IsSecondHalf(int position)
        => position > 0 && char.IsLowSurrogate(this.charArray[position]) && char.IsHighSurrogate(this.charArray[position - 1]);

    /// <summary>
    /// Determines whether the character is displayed in the columns of the preceding character, and must stay on the same row.
    /// </summary>
    /// <param name="position">The UTF-16 position in the line.</param>
    /// <returns>
    /// <see langword="true"/> for the second half of a surrogate pair, combining marks, emoji variation selectors and invisible characters.
    /// </returns>
    internal bool IsCombining(int position)
    {
        if (this.IsSecondHalf(position) || this.charArray[position] == SimplePromptHelper.EmojiVariationSelector)
        {
            return true;
        }

        // The width of a surrogate pair is assigned to its second half.
        return this.widthArray[position] == 0 &&
            !(char.IsHighSurrogate(this.charArray[position]) && (position + 1) < this.TotalLength && this.widthArray[position + 1] > 0);
    }

    /// <summary>
    /// Draws the line from the specified position, and leaves the cursor at the end of the line.
    /// </summary>
    /// <param name="position">The UTF-16 position in the line. Rows above the window are skipped.</param>
    /// <param name="eraseToEndOfLine">Whether to erase the columns after the line, which may display old characters.</param>
    /// <param name="cursorOperation">The operation performed when the cursor moves to the position.</param>
    internal void Draw(int position, bool eraseToEndOfLine, CursorOperation cursorOperation)
    {
        var lastRow = this.rows[this.rows.Count - 1];
        if (lastRow.Top < 0 ||
            !this.TryGetRowFromArrayPosition(position, out var row))
        {
            return;
        }

        if (row.Top < 0)
        {
            row = this.rows[-this.Top];
            position = row.Start;
        }
        else if (position == row.Start && row.Index > 0)
        {
            var previousRow = this.rows[row.Index - 1];
            if (previousRow.Width < this.WindowWidth && previousRow.Top >= 0)
            {// The previous row ends before the margin because the next wide character does not fit.
             // It may have just become shorter, so clear the columns after it.
                row = previousRow;
            }
        }

        this.SimpleConsole.SetCursorPosition(row.ArrayPositionToCursorPosition(position), row.Top, cursorOperation);
        this.WriteText(position, row);
        if (eraseToEndOfLine)
        {
            this.SimpleConsole.RawConsole.WriteInternal(ConsoleHelper.EraseToEndOfLineSpan);
        }

        this.SimpleConsole.TrackCursor(lastRow.Width, lastRow.Top);
    }

    /// <summary>
    /// Writes the characters from the specified position to the end of the line at the terminal cursor,
    /// coloring the input and masking it if specified.
    /// </summary>
    /// <param name="position">The UTF-16 position in the line.</param>
    /// <param name="row">The row which contains the position.</param>
    internal void WriteText(int position, SimpleTextRow row)
    {
        var rawConsole = this.SimpleConsole.RawConsole;
        var masked = this.ReadLineInstance.Options.MaskingCharacter != default;
        var colorSpan = this.SimpleConsole.GetColorEscapeCode(this.ReadLineInstance.Options.InputColor);
        var colored = false;
        while (true)
        {
            var end = row.End;
            if (position < this.PromptLength)
            {// Prompt
                var promptEnd = Math.Min(end, this.PromptLength);
                rawConsole.WriteInternal(this.charArray.AsSpan(position, promptEnd - position));
                position = promptEnd;
            }

            if (position < end)
            {// Input
                if (!colored && colorSpan.Length > 0)
                {
                    rawConsole.WriteInternal(colorSpan);
                    colored = true;
                }

                this.WriteInput(position, end);
                position = end;
            }

            if (row.Index == this.rows.Count - 1)
            {
                break;
            }

            var padding = this.WindowWidth - row.Width;
            row = this.rows[row.Index + 1];
            if (padding == 0)
            {
                continue;
            }

            // The next character does not fit, and the columns before the margin may display old characters.
            if (this.IsWide(row.Start) && !(masked && row.Start >= this.PromptLength))
            {// The terminal moves the wide character to the next row by itself, and does so again when the window is resized.
                rawConsole.WriteInternal(ConsoleHelper.EraseToEndOfLineSpan);
            }
            else
            {// The terminal would split masking characters, or a symbol and its variation selector.
                rawConsole.WriteRepeated(' ', padding);
            }
        }

        if (this.EndsWithEmptyRow)
        {// Complete the deferred wrap, so that the terminal cursor is on the empty row.
            rawConsole.WriteInternal(SimplePromptHelper.ForceNewLineCursor);
        }

        if (colored)
        {
            rawConsole.WriteInternal(ConsoleHelper.ResetAttributesSpan);
        }
    }

    internal void Clear()
    {
        this.InputLength = 0;
        this.ResetRows();
    }

    internal void UpdateInitialLocation()
    {
        if (this.TryGetRowFromArrayPosition(this.PromptLength, out var row))
        {
            this.InitialRowIndex = row.Index;
            this.InitialCursorPosition = row.ArrayPositionToCursorPosition(this.PromptLength);
        }
    }

    private void ResetRows()
    {
        var row = this.rows.Count == 0 ? SimpleTextRow.Rent(this) : this.rows[0];
        row.Arrange();
    }

    private void WriteInput(int start, int end)
    {
        var rawConsole = this.SimpleConsole.RawConsole;
        var maskingCharacter = this.ReadLineInstance.Options.MaskingCharacter;
        if (maskingCharacter != default)
        {
            rawConsole.WriteRepeated(maskingCharacter, (int)BaseHelper.Sum(this.widthArray.AsSpan(start, end - start)));
            return;
        }

        var text = this.charArray.AsSpan(start, end - start);
        int index;
        while ((index = text.IndexOfAny(SimplePromptHelper.ControlCharacters)) >= 0)
        {// Skip control characters such as newlines in queued text, which would move the cursor.
            rawConsole.WriteInternal(text.Slice(0, index));
            text = text.Slice(index + 1);
        }

        rawConsole.WriteInternal(text);
    }

    private void ProcessDelete(bool backspace)
    {
        if (this.InputLength == 0)
        {// Delete empty buffer
            if (backspace || this.Index < this.ReadLineInstance.LineList.Count - 1)
            {
                this.ReadLineInstance.TryDeleteLine(this.Index, backspace);
                return;
            }
        }

        var location = this.ReadLineInstance.CurrentLocation;
        if (backspace)
        {
            if (!location.MoveLeft(false))
            {
                return;
            }
        }

        var position = location.ArrayPosition;
        if (position >= this.TotalLength)
        {
            return;
        }

        // A surrogate pair (high surrogate followed by a low surrogate) must be removed as a single character.
        var next = position + 1;
        if (next < this.TotalLength && this.IsSecondHalf(next))
        {
            next++;
        }

        var drawPosition = this.GetDrawPosition(position);
        this.charArray.AsSpan(next, this.TotalLength - next).CopyTo(this.charArray.AsSpan(position));
        this.widthArray.AsSpan(next, this.TotalLength - next).CopyTo(this.widthArray.AsSpan(position));
        this.InputLength -= next - position;
        this.UpdateSelectorWidths(position);
        this.Update(location.RowIndex, drawPosition, position, true);
    }

    private void ClearLine()
    {// Drop the content and erase the rest of the row where the input starts.
        var drawPosition = this.GetDrawPosition(this.PromptLength);
        this.InputLength = 0;
        this.Update(0, drawPosition, this.PromptLength, true);
    }

    private void ProcessCharBuffer(ReadOnlySpan<char> charBuffer)
    {
        var remaining = this.ReadLineInstance.GetRemainingLength();
        if (charBuffer.Length > remaining)
        {// Accept only the characters which fit within MaxInputLength.
            if (remaining > 0 && char.IsHighSurrogate(charBuffer[remaining - 1]))
            {// Do not split a surrogate pair.
                remaining--;
            }

            if (remaining <= 0)
            {
                return;
            }

            charBuffer = charBuffer.Slice(0, remaining);
        }

        var location = this.ReadLineInstance.CurrentLocation;
        var position = location.ArrayPosition;
        var next = position + charBuffer.Length;
        var drawPosition = this.GetDrawPosition(position);
        var following = this.TotalLength - position;
        this.EnsureBuffer(this.TotalLength + charBuffer.Length);
        this.charArray.AsSpan(position, following).CopyTo(this.charArray.AsSpan(next));
        this.widthArray.AsSpan(position, following).CopyTo(this.widthArray.AsSpan(next));
        this.SetText(position, charBuffer);
        this.InputLength += charBuffer.Length;
        this.UpdateSelectorWidths(next);
        this.Update(location.RowIndex, drawPosition, next, drawPosition < position);
    }

    /// <summary>
    /// Wraps the line again after its input has changed, draws the change, and moves the cursor to the caret.
    /// </summary>
    /// <param name="rowIndex">The index of the row where the input has changed.</param>
    /// <param name="position">The UTF-16 position where the display has changed.</param>
    /// <param name="caretPosition">The UTF-16 position of the caret.</param>
    /// <param name="erase">Whether the line may have become shorter.</param>
    private void Update(int rowIndex, int position, int caretPosition, bool erase)
    {
        var previousHeight = this.Height;
        this.rows[Math.Max(0, rowIndex - 1)].Arrange(); // The first character of a row may now fit in the previous row.
        var heightDiff = this.Height - previousHeight;

        // Reflow can move the caret to another row without changing the total height.
        var location = this.ReadLineInstance.CurrentLocation;
        location.SetPosition(caretPosition);

        position = this.GetDrawPosition(position);

        // Hide the cursor unless it stays at the end of the text.
        var hideCursor = heightDiff != 0 || caretPosition < this.TotalLength;
        if (heightDiff != 0)
        {
            erase = true;
            this.ReadLineInstance.MoveLines(this.Index + 1, heightDiff);
        }

        this.Draw(position, erase, hideCursor ? CursorOperation.Hide : CursorOperation.None);
        location.Restore(hideCursor ? CursorOperation.Show : CursorOperation.None);
    }

    /// <summary>
    /// Finds the position from which the line must be drawn to change the character at the specified position.
    /// </summary>
    /// <param name="position">The UTF-16 position in the line.</param>
    /// <returns>The position of the character which displays the combining characters at the position, or the position itself.</returns>
    private int GetDrawPosition(int position)
    {
        while (position > 0 && position < this.TotalLength && this.IsCombining(position))
        {
            position--;
        }

        return position;
    }

    private bool IsWide(int position)
        => this.widthArray[position] == 2 ||
        (char.IsHighSurrogate(this.charArray[position]) && (position + 1) < this.TotalLength && this.widthArray[position + 1] == 2);

    /// <summary>
    /// Stores characters and their widths. The width of a surrogate pair is assigned to its second half.
    /// </summary>
    /// <param name="position">The UTF-16 position in the line.</param>
    /// <param name="text">The characters.</param>
    /// <returns>The total width.</returns>
    private int SetText(int position, ReadOnlySpan<char> text)
    {
        text.CopyTo(this.charArray.AsSpan(position));
        var widths = this.widthArray.AsSpan(position, text.Length);
        var displayedWidth = this.GetDisplayedWidth(position);
        var totalWidth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            int codePoint = text[i];
            if (char.IsHighSurrogate(text[i]) && (i + 1) < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                widths[i] = 0;
                codePoint = char.ConvertToUtf32(text[i], text[i + 1]);
                i++;
            }

            var width = SimplePromptHelper.GetCharWidth(codePoint, ref displayedWidth);
            widths[i] = width;
            totalWidth += width;
        }

        return totalWidth;
    }

    /// <summary>
    /// Gets the width of the character before the specified position, including the characters combined with it.
    /// </summary>
    /// <param name="position">The UTF-16 position in the line.</param>
    /// <returns>The width.</returns>
    private int GetDisplayedWidth(int position)
    {
        var width = 0;
        while (position > 0)
        {
            width += this.widthArray[--position];
            if (!this.IsCombining(position))
            {
                break;
            }
        }

        return width;
    }

    private void UpdateSelectorWidths(int position)
    {// The width of an emoji variation selector depends on the preceding character, which has changed.
        for (; position < this.TotalLength && this.IsCombining(position); position++)
        {
            if (this.charArray[position] == SimplePromptHelper.EmojiVariationSelector)
            {
                var displayedWidth = this.GetDisplayedWidth(position);
                this.widthArray[position] = SimplePromptHelper.GetCharWidth(SimplePromptHelper.EmojiVariationSelector, ref displayedWidth);
            }
        }
    }

    private void EnsureBuffer(int capacity)
    {
        if (this.charArray.Length < capacity)
        {
            var newSize = CollectionHelper.CalculatePowerOfTwoCapacity(capacity);
            Array.Resize(ref this.charArray, newSize);
            Array.Resize(ref this.widthArray, newSize);
        }
    }

    private void SetPrompt(ReadOnlySpan<char> prompt)
    {
        // this.Uninitialize();

        var column = 0;
        while (true)
        {
            var index = prompt.IndexOfAny(SimplePromptHelper.ControlCharacters);
            if (index < 0)
            {
                index = prompt.Length;
            }

            column += this.AppendPrompt(prompt.Slice(0, index));
            if (index == prompt.Length)
            {
                break;
            }

            prompt = prompt.Slice(index);
            var length = 1;
            if (prompt[0] == '\e')
            {// Escape sequences, such as colors, occupy no column.
                length = SimplePromptHelper.GetEscapeSequenceEnd(prompt, 0) + 1;
                this.AppendPrompt(prompt.Slice(0, length), true);
            }
            else if (prompt[0] == '\t')
            {// A tab moves the cursor without erasing, and its width depends on the column.
                column += this.AppendPrompt("        ".AsSpan(column % SimplePromptHelper.TabWidth));
            }
            else if (prompt[0] == '\a')
            {
                this.AppendPrompt(prompt.Slice(0, length), true);
            }

            // The other control characters are omitted because they would move the cursor.
            prompt = prompt.Slice(length);
        }

        this.ResetRows();
    }

    private int AppendPrompt(ReadOnlySpan<char> text, bool invisible = false)
    {
        var position = this.PromptLength;
        this.EnsureBuffer(position + text.Length);
        this.PromptLength += text.Length;
        if (invisible)
        {
            text.CopyTo(this.charArray.AsSpan(position));
            this.widthArray.AsSpan(position, text.Length).Clear();
            return 0;
        }

        return this.SetText(position, text);
    }

    private void Initialize(SimpleConsole simpleConsole, ReadLineInstance readLineInstance, int index, ReadOnlySpan<char> prompt, bool isInput)
    {
        this.PromptLength = 0;
        this.InputLength = 0;
        this.SimpleConsole = simpleConsole;
        this.ReadLineInstance = readLineInstance;
        this.Index = index;
        this.IsInput = isInput;
        this.SetPrompt(prompt);
    }

    private void Uninitialize()
    {
        this.SimpleConsole = default!;
        this.ReadLineInstance = default!;

        this.ReleaseRows();
    }

    private void ReleaseRows()
    {// SimpleTextRow.Return() removes the row from this.rows, so iterate backwards.
        for (var i = this.rows.Count - 1; i >= 0; i--)
        {
            SimpleTextRow.Return(this.rows[i]);
        }
    }
}

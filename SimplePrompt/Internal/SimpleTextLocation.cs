// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;

namespace SimplePrompt.Internal;

/// <summary>
/// Tracks the caret position of a ReadLine operation (line, row, position in the buffer and column) and moves the cursor accordingly.
/// </summary>
internal sealed class SimpleTextLocation
{
    private SimpleConsole simpleConsole = default!;
    private ReadLineInstance readLineInstance = default!;

    public int LineIndex { get; set; }

    public int RowIndex { get; set; }

    public int ArrayPosition { get; set; }

    public int CursorPosition { get; set; }

    public bool TryGetLine([MaybeNullWhen(false)] out SimpleTextLine line)
    {
        if ((uint)this.LineIndex >= (uint)this.readLineInstance.LineList.Count)
        {
            line = default;
            return false;
        }

        line = this.readLineInstance.LineList[this.LineIndex];
        return true;
    }

    public bool TryGetLineAndRow([MaybeNullWhen(false)] out SimpleTextLine line, [MaybeNullWhen(false)] out SimpleTextRow row)
    {
        if ((uint)this.LineIndex >= (uint)this.readLineInstance.LineList.Count)
        {
            line = default;
            row = default;
            return false;
        }

        line = this.readLineInstance.LineList[this.LineIndex];
        if ((uint)this.RowIndex >= (uint)line.Rows.Count)
        {
            line = default;
            row = default;
            return false;
        }

        row = line.Rows[this.RowIndex];
        return true;
    }

    public void Reset(CursorOperation cursorOperation = CursorOperation.None)
    {
        foreach (var x in this.readLineInstance.LineList)
        {
            if (this.Reset(x, cursorOperation))
            {
                return;
            }
        }

        this.ResetZero();
    }

    /// <summary>
    /// Moves the caret and the cursor to the start or the end of the input in the specified line.
    /// </summary>
    /// <param name="line">The line.</param>
    /// <param name="cursorOperation">The cursor operation.</param>
    /// <param name="lastPosition">Whether to move to the end.</param>
    /// <returns><see langword="false"/> if the line does not accept input.</returns>
    public bool Reset(SimpleTextLine line, CursorOperation cursorOperation = CursorOperation.None, bool lastPosition = false)
    {
        if (!line.IsInput)
        {
            return false;
        }

        this.LineIndex = line.Index;
        this.SetPosition(line, lastPosition ? line.TotalLength : line.PromptLength);
        this.LocationToCursor(line, cursorOperation);
        return true;
    }

    /// <summary>
    /// Moves the caret within the current line. The cursor does not move.
    /// </summary>
    /// <param name="arrayPosition">The UTF-16 position in the line.</param>
    public void SetPosition(int arrayPosition)
    {
        if (this.TryGetLine(out var line))
        {
            this.SetPosition(line, arrayPosition);
        }
    }

    public void MoveFirst()
    {
        if (this.TryGetLine(out var line))
        {
            this.Reset(line);
        }
    }

    public void MoveLast()
    {
        if (this.TryGetLine(out var line))
        {
            this.Reset(line, lastPosition: true);
        }
    }

    public bool MoveLeft(bool moveCursor)
    {
        if (!this.TryGetLine(out var line) ||
            this.ArrayPosition <= line.PromptLength)
        {
            return false;
        }

        var position = this.ArrayPosition - 1;
        if (line.IsSecondHalf(position))
        {
            position--;
        }

        this.SetPosition(line, position);
        if (moveCursor)
        {
            this.LocationToCursor(line, CursorOperation.None);
        }

        return true;
    }

    public void MoveRight()
    {
        if (!this.TryGetLine(out var line) ||
            this.ArrayPosition >= line.TotalLength)
        {
            return;
        }

        var position = this.ArrayPosition + 1;
        if (position < line.TotalLength && line.IsSecondHalf(position))
        {
            position++;
        }

        this.SetPosition(line, position);
        this.LocationToCursor(line, CursorOperation.None);
    }

    public void MoveHorizontal(bool up)
    {
        if (!this.TryGetLineAndRow(out var line, out var row))
        {
            return;
        }

        if (up)
        {// Up
            if (this.RowIndex > line.InitialRowIndex)
            {// Previous row
                this.RowIndex--;
            }
            else
            {// Previous line
                if (this.LineIndex > 0 &&
                    this.readLineInstance.LineList[this.LineIndex - 1].IsInput)
                {
                    this.LineIndex--;
                    line = this.readLineInstance.LineList[this.LineIndex];
                    this.RowIndex = line.Rows.Count - 1;
                }
            }
        }
        else
        {// Down
            if (this.RowIndex < line.Rows.Count - 1)
            {// Next row
                this.RowIndex++;
            }
            else
            {// Next line
                if (this.LineIndex < this.readLineInstance.LineList.Count - 1)
                {
                    this.LineIndex++;
                    line = this.readLineInstance.LineList[this.LineIndex];
                    this.RowIndex = line.InitialRowIndex;
                }
            }
        }

        row = line.Rows[this.RowIndex];
        this.SetPosition(line, row.GetNearestInputPosition(this.CursorPosition));
        this.LocationToCursor(line, CursorOperation.None);
    }

    public void MoveToEnd()
    {
        this.LineIndex = this.readLineInstance.LineList.Count - 1;
        this.MoveLast();
    }

    public void ChangeLine(int diff)
    {
        var lineList = this.readLineInstance.LineList;
        var nextLine = Math.Min(Math.Max(this.LineIndex + diff, 0), lineList.Count - 1);
        if (nextLine >= 0 && nextLine != this.LineIndex)
        {
            this.Reset(lineList[nextLine]);
        }
    }

    public void Initialize(SimpleConsole simpleConsole, ReadLineInstance readLineInstance)
    {
        this.simpleConsole = simpleConsole;
        this.readLineInstance = readLineInstance;
    }

    public void Uninitialize()
    {
        this.simpleConsole = default!;
        this.readLineInstance = default!;
    }

    /// <summary>
    /// Moves the cursor to the caret, whose row and column are updated because the line may have been wrapped again.
    /// </summary>
    /// <param name="cursorOperation">The cursor operation.</param>
    internal void Restore(CursorOperation cursorOperation)
    {
        if (this.TryGetLine(out var line) &&
            this.SetPosition(line, this.ArrayPosition))
        {
            this.LocationToCursor(line, cursorOperation);
        }
        else
        {
            this.Reset(cursorOperation);
        }
    }

    /// <summary>
    /// Moves the cursor to the end of the last line. The caret does not move.
    /// </summary>
    internal void CursorLast()
    {
        if (this.readLineInstance.LineList.Count > 0)
        {
            var line = this.readLineInstance.LineList[this.readLineInstance.LineList.Count - 1];
            var row = line.Rows[line.Rows.Count - 1];
            this.simpleConsole.SetCursorPosition(row.Width, row.Top, CursorOperation.None);
        }
    }

    private bool SetPosition(SimpleTextLine line, int arrayPosition)
    {
        if (!line.TryGetRowFromArrayPosition(arrayPosition, out var row))
        {
            return false;
        }

        this.ArrayPosition = arrayPosition;
        this.RowIndex = row.Index;
        this.CursorPosition = row.ArrayPositionToCursorPosition(arrayPosition);
        return true;
    }

    private void LocationToCursor(SimpleTextLine line, CursorOperation cursorOperation)
    {// The column can be at the right margin (before a combining mark) and the row can be above the window.
        var left = this.CursorPosition;
        // left = left < 0 ? 0 : left;
        this.simpleConsole.SetCursorPosition(left, line.Top + this.RowIndex, cursorOperation);
    }

    private void ResetZero()
    {
        this.LineIndex = 0;
        this.RowIndex = 0;
        this.ArrayPosition = 0;
        this.CursorPosition = 0;
    }
}

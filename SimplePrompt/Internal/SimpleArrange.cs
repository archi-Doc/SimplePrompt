// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using SimplePrompt.Internal;

namespace SimplePrompt;

/// <summary>
/// Rearranges the input lines of the active ReadLine operation when the console window is resized.
/// </summary>
internal sealed class SimpleArrange
{
    #region FieldAndProperty

    private readonly SimpleConsole simpleConsole;

    #endregion

    public SimpleArrange(SimpleConsole simpleConsole)
    {
        this.simpleConsole = simpleConsole;
    }

    /// <summary>
    /// Wraps the lines at the current window width, and draws them again if they or the cursor may have moved.
    /// </summary>
    /// <param name="readLineInstance">The active ReadLine operation.</param>
    /// <param name="newCursor">The position of the terminal cursor within the resized window.</param>
    /// <param name="widthChanged">Whether the window width has changed, in which case the terminal may have moved the text.</param>
    public void Arrange(ReadLineInstance readLineInstance, (int Left, int Top) newCursor, bool widthChanged)
    {
        var lineList = readLineInstance.LineList;
        var location = readLineInstance.CurrentLocation;
        if (!location.TryGetLine(out var line))
        {// Invalid line index
            location.Reset();
            return;
        }

        // The caret, in rows from the first line, before and after wrapping the lines.
        var previousRow = location.RowIndex + GetHeight(lineList, line.Index);
        var previousColumn = location.CursorPosition;
        var redraw = widthChanged;
        var emptyRows = 0;
        foreach (var x in lineList)
        {
            redraw |= x.Rows[0].Arrange();
            if (x.Index < line.Index && x.EndsWithEmptyRow)
            {// The text fills its last row, and the terminal does not keep the empty row which follows it.
                emptyRows++;
            }
        }

        location.SetPosition(location.ArrayPosition);
        var row = location.RowIndex + GetHeight(lineList, line.Index) - emptyRows;

        // Most terminals wrap the displayed text again, and the cursor moves with it.
        // Others keep the rows as they are, and only limit the cursor to the window.
        var maxColumn = this.simpleConsole._windowWidth - 1;
        if (!widthChanged)
        {
            row = previousRow;
        }
        else if (newCursor.Left == maxColumn && location.CursorPosition == 0 && location.RowIndex > 0)
        {// The text before the caret fills its last row, and the terminal keeps the cursor there.
            row--;
        }
        else if (newCursor.Left != Math.Min(location.CursorPosition, maxColumn) &&
            newCursor.Left == Math.Min(previousColumn, maxColumn))
        {
            row = previousRow;
        }

        if (this.simpleConsole._cursorTop != newCursor.Top/* ||
                this.simpleConsole.CursorLeft != newCursor.Left*/)
        {
            redraw = true;
        }

        var top = newCursor.Top - row;
        if (lineList[0].Top != top ||
            top + GetHeight(lineList, lineList.Count) > this.simpleConsole._windowHeight)
        {
            lineList[0].Top = top;
            redraw = true;
        }

        (this.simpleConsole._cursorLeft, this.simpleConsole._cursorTop) = newCursor;
        if (redraw)
        {
            readLineInstance.ResetCursor(CursorOperation.Hide);
            readLineInstance.Redraw();
            this.simpleConsole.RawConsole.WriteInternal(SimplePromptHelper.EraseToEndOfScreen); // Rows of the previous layout may remain below.
        }

        location.Restore(CursorOperation.Show);
    }

    private static int GetHeight(List<SimpleTextLine> lineList, int count)
    {
        var height = 0;
        for (var i = 0; i < count; i++)
        {
            height += lineList[i].Height;
        }

        return height;
    }
}

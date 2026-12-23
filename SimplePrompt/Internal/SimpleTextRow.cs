// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Arc;
using Arc.Collections;

#pragma warning disable SA1143 // Conditional expressions must be formatted consistently

namespace SimplePrompt.Internal;

/// <summary>
/// Represents a single displayed row of a <see cref="SimpleTextLine"/> (the part which fits in the window width).
/// </summary>
internal sealed partial class SimpleTextRow
{
    #region ObjectPool

    private const int PoolSize = 32;
    private static readonly ObjectPool<SimpleTextRow> Pool = new(() => new(), PoolSize);

    public static SimpleTextRow Rent(SimpleTextLine simpleTextLine)
    {
        var obj = Pool.Rent();
        obj.Initialize(simpleTextLine);
        return obj;
    }

    public static void Return(SimpleTextRow obj)
    {
        obj.Uninitialize();
        Pool.Return(obj);
    }

    #endregion

    #region FiendAndProperty

    public SimpleTextLine Line { get; private set; }

    public int Index { get; private set; }

    public int Top => this.Line.Top + this.Index;

    public int Start { get; private set; }

    public int End => this.Start + this.Length;

    public int InputStart { get; private set; }

    public int Length { get; private set; }

    public int Width { get; private set; }

    #endregion

    private SimpleTextRow()
    {
        this.Line = default!;
    }

    /// <summary>
    /// Finds the input position displayed at the specified column, or the nearest one in this row.
    /// </summary>
    /// <param name="cursorPosition">The zero-based column.</param>
    /// <returns>The UTF-16 position in the line.</returns>
    public int GetNearestInputPosition(int cursorPosition)
    {
        var widths = this.Line.WidthArray;
        var first = Math.Max(this.Start, this.InputStart);
        var cursor = 0;
        var i = this.Start;
        while (i < this.End &&
            (i < first || cursor < cursorPosition || (i > first && this.Line.IsCombining(i))))
        {
            cursor += widths[i++];
        }

        if (i == this.End && this.Index < this.Line.Rows.Count - 1)
        {// The end of a wrapped row is the start of the next row, so stay before the last character.
            while (i > first && this.Line.IsCombining(--i))
            {
            }
        }

        return i;
    }

    public override string ToString()
    {
        return this.Line.CharArray.AsSpan(this.Start, this.Length).ToString();
    }

    /// <summary>
    /// Wraps the line from this row to its end at the window width.
    /// </summary>
    /// <returns><see langword="true"/> if any row has changed.</returns>
    /// <remarks>The last row is always narrower than the window: a full row is followed by an empty row, where the cursor is.</remarks>
    internal bool Arrange()
    {
        // Reflow from this row in one pass. Subsequent offsets must also change when
        // a row remains exactly full; surrogate pairs must stay on the same row.
        var line = this.Line;
        var rows = line.Rows;
        var widths = line.WidthArray.AsSpan(0, line.TotalLength);
        var windowWidth = line.WindowWidth;
        var inputStart = line.IsInput ? line.PromptLength : int.MaxValue;
        var oldCount = rows.Count;
        var changed = false;
        var position = this.Start;
        var rowIndex = this.Index;
        int width;
        do
        {
            var start = position;
            width = 0;
            while (position < widths.Length)
            {
                var characterWidth = widths[position];
                if (width + characterWidth > windowWidth)
                {
                    while (position > start && line.IsCombining(position))
                    {// Wrap before the character, not inside it.
                        width -= widths[--position];
                    }

                    break;
                }

                width += characterWidth;
                position++;
            }

            var row = rowIndex < rows.Count ? rows[rowIndex] : Rent(line);
            changed |= row.Start != start || row.Length != position - start || row.Width != width;
            row.Start = start;
            row.InputStart = position >= inputStart ? Math.Max(start, inputStart) : -1;
            row.Length = position - start;
            row.Width = width;
            rowIndex++;
        }
        while (position < widths.Length || width == windowWidth);

        for (var i = rows.Count - 1; i >= rowIndex; i--)
        {
            Return(rows[i]);
        }

        line.UpdateInitialLocation();
        return changed || oldCount != rows.Count;
    }

    internal int ArrayPositionToCursorPosition(int arrayPosition)
    {
        return (int)BaseHelper.Sum(this.Line.WidthArray.AsSpan(this.Start, arrayPosition - this.Start));

        /*var charArray = this.Line.CharArray;
        var widthArray = this.Line.WidthArray;
        var cursorPosition = 0;
        while (arrayPosition > 0)
        {
            if (char.IsLowSurrogate(charArray[arrayPosition - 1]) &&
            arrayPosition > 1 &&
            char.IsHighSurrogate(charArray[arrayPosition - 2]))
            {
                arrayPosition -= 2;
                cursorPosition += widthArray[arrayPosition - 1] + widthArray[arrayPosition - 2];
            }
            else
            {
                arrayPosition--;
                cursorPosition += widthArray[arrayPosition - 1];
            }
        }*/
    }

    private void Initialize(SimpleTextLine simpleTextLine)
    {
        this.Line = simpleTextLine;
        this.Index = simpleTextLine.Rows.Count;
        this.Start = 0;
        simpleTextLine.Rows.Add(this);
    }

    private void Uninitialize()
    {// Rows are always returned from the last one.
        this.Line.Rows.RemoveAt(this.Index);
        this.Line = default!;
    }
}

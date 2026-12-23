// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Globalization;
using System.Text;
using SimplePrompt;
using SimplePrompt.Internal;

namespace xUnitTest;

/// <summary>
/// A minimal xterm-compatible screen used to check what the console output actually displays.<br/>
/// It interprets the sequences emitted by SimplePrompt and models the deferred wrap at the right margin
/// (a character written in the last column leaves the cursor there until the next character, and erasing in that state
/// also erases the last column), so that the tracked cursor can be compared with the terminal cursor.
/// </summary>
internal sealed class VirtualTerminal
{
    private const string WideContinuation = "";

    private readonly List<Row> scrollback = new();
    private readonly List<Row> rows = new();
    private (int Left, int Top, bool PendingWrap) saved;

    public VirtualTerminal(int width, int height, (int Left, int Top) cursor)
    {
        this.Width = width;
        this.Height = height;
        for (var i = 0; i < height; i++)
        {
            this.rows.Add(new(width));
        }

        (this.Left, this.Top) = cursor;
    }

    public int Width { get; private set; }

    public int Height { get; private set; }

    public int Left { get; private set; }

    public int Top { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the cursor is in the last column waiting for the next character to wrap.
    /// </summary>
    public bool PendingWrap { get; private set; }

    public bool CursorVisible { get; private set; } = true;

    public (int Left, int Top) Cursor => (this.Left, this.Top);

    /// <summary>
    /// Gets the displayed text of the specified row without trailing blanks.
    /// </summary>
    /// <param name="top">The zero-based row.</param>
    /// <returns>The text.</returns>
    public string GetRow(int top)
        => this.rows[top].ToString();

    /// <summary>
    /// Gets the displayed text of the rows which have scrolled out of the window, without trailing blanks.
    /// </summary>
    /// <returns>The rows from top to bottom.</returns>
    public string[] GetScrollback()
        => this.scrollback.Select(static x => x.ToString()).ToArray();

    /// <summary>
    /// Resizes the window as terminals do.
    /// </summary>
    /// <param name="width">The new width.</param>
    /// <param name="height">The new height.</param>
    /// <param name="reflow">
    /// <see langword="true"/> to wrap the text again and return rows from the scrollback, such as tmux and Windows Terminal;<br/>
    /// <see langword="false"/> to cut off the rows and add blank ones at the bottom, such as xterm.
    /// </param>
    public void Resize(int width, int height, bool reflow)
    {
        this.PendingWrap = false;
        if (reflow)
        {
            var all = new List<Row>(this.scrollback);
            all.AddRange(this.rows);
            var cursorRow = this.scrollback.Count + this.Top;
            while (all.Count > cursorRow + 1 && all[^1].ToString().Length == 0)
            {
                all.RemoveAt(all.Count - 1);
            }

            if (width != this.Width)
            {
                all = this.Reflow(all, width, ref cursorRow);
            }

            var first = Math.Min(cursorRow, Math.Max(0, all.Count - height));
            this.scrollback.Clear();
            this.scrollback.AddRange(all.Take(first));
            this.rows.Clear();
            this.rows.AddRange(all.Skip(first).Take(height));
            this.Top = cursorRow - first;
        }
        else
        {
            for (; this.Top >= height; this.Top--)
            {
                this.scrollback.Add(this.rows[0]);
                this.rows.RemoveAt(0);
            }

            this.rows.RemoveRange(Math.Min(height, this.rows.Count), Math.Max(0, this.rows.Count - height));
            foreach (var x in this.rows)
            {
                x.SetWidth(width);
            }

            this.Left = Math.Min(this.Left, width - 1);
        }

        while (this.rows.Count < height)
        {
            this.rows.Add(new(width));
        }

        this.Width = width;
        this.Height = height;
    }

    /// <summary>
    /// Describes the screen for the messages of failed tests. Characters other than ASCII are escaped.
    /// </summary>
    /// <returns>The description.</returns>
    public string Dump()
    {
        var builder = new StringBuilder();
        builder.AppendLine(CultureInfo.InvariantCulture, $"{this.Width}x{this.Height}, cursor {this.Cursor}");
        foreach (var x in this.scrollback)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"   ^|{Escape(x.ToString())}");
        }

        for (var i = 0; i < this.rows.Count; i++)
        {
            builder.AppendLine(CultureInfo.InvariantCulture, $"{i,4}|{Escape(this.GetRow(i))}{(this.rows[i].Wrapped ? "\\" : string.Empty)}");
        }

        return builder.ToString();
    }

    /// <summary>
    /// Checks that every visible row of the active read displays what its lines contain, and that nothing is displayed below them.
    /// </summary>
    /// <param name="console">The console whose output has been fed to this terminal.</param>
    /// <param name="message">The message describing the state.</param>
    public void AssertActiveRead(SimpleConsole console, string message)
    {
        Assert.True(console.TryGetActiveInstance(out var instance), message);
        Assert.True(this.CursorVisible, $"{message}: the cursor is hidden.");
        Assert.True(instance.CurrentLocation.TryGetLineAndRow(out _, out var caretRow), message);
        Assert.True(this.Cursor == (Math.Min(instance.CurrentLocation.CursorPosition, this.Width - 1), Math.Max(caretRow.Top, 0)), $"{message}: the cursor {this.Cursor} is not at the caret.");

        var bottom = 0;
        foreach (var row in instance.LineList.SelectMany(static x => x.Rows))
        {
            Assert.True(row.Top == bottom || bottom == 0, $"{message}: row {row.Top} does not follow row {bottom - 1}.");
            bottom = row.Top + 1;
            if (row.Top >= 0)
            {
                var expected = GetDisplayedText(row, instance.Options.MaskingCharacter);
                Assert.True(expected == this.GetRow(row.Top), $"{message}: row {row.Top} displays \"{Escape(this.GetRow(row.Top))}\" instead of \"{Escape(expected)}\".");
            }
        }

        Assert.True(bottom > 0 && bottom <= this.Height, $"{message}: the last row {bottom - 1} is outside the window.");
        for (; bottom < this.Height; bottom++)
        {
            Assert.True(this.GetRow(bottom).Length == 0, $"{message}: row {bottom} below the input displays \"{Escape(this.GetRow(bottom))}\".");
        }
    }

    public void Feed(ReadOnlySpan<char> output)
    {
        for (var i = 0; i < output.Length; i++)
        {
            var c = output[i];
            if (c == '\e')
            {
                i = this.ProcessEscape(output, i);
            }
            else if (c == '\r')
            {
                this.Left = 0;
                this.PendingWrap = false;
            }
            else if (c == '\n')
            {// The terminal translates LF into CR LF (ONLCR); Windows output already contains CR LF.
                this.Left = 0;
                this.PendingWrap = false;
                this.LineFeed();
            }
            else if (c == '\b')
            {// In the deferred wrap state, the cursor is still in the last column.
                this.Left = Math.Max(0, this.Left - 1);
                this.PendingWrap = false;
            }
            else if (c == '\t')
            {
                if (!this.PendingWrap)
                {
                    this.Left = Math.Min(((this.Left / 8) + 1) * 8, this.Width - 1);
                }
            }
            else if (char.IsHighSurrogate(c) && (i + 1) < output.Length && char.IsLowSurrogate(output[i + 1]))
            {
                this.Print(output.Slice(i, 2).ToString(), SimplePromptHelper.GetCharWidth(char.ConvertToUtf32(c, output[i + 1])));
                i++;
            }
            else
            {
                this.Print(c.ToString(), SimplePromptHelper.GetCharWidth(c));
            }
        }
    }

    private static string Escape(string text)
        => string.Concat(text.Select(static x => x < 0x7F ? x.ToString() : $"\\u{(int)x:X4}"));

    private static string GetDisplayedText(SimpleTextRow row, char maskingCharacter)
    {
        var builder = new StringBuilder();
        var line = row.Line;
        for (var i = row.Start; i < row.End; i++)
        {
            var c = line.CharArray[i];
            if (i >= line.PromptLength && maskingCharacter != default)
            {
                builder.Append(maskingCharacter, line.WidthArray[i]);
            }
            else if (i < line.PromptLength && c == '\e')
            {
                i = SimplePromptHelper.GetEscapeSequenceEnd(line.CharArray.AsSpan(0, line.PromptLength), i);
            }
            else if (!char.IsControl(c))
            {
                builder.Append(c);
            }
        }

        return builder.ToString().TrimEnd();
    }

    private static int GetParameter(ReadOnlySpan<char> parameters, int index, int defaultValue)
    {
        foreach (var range in parameters.Split(';'))
        {
            if (index-- == 0)
            {
                return int.TryParse(parameters[range], out var value) && value > 0 ? value : defaultValue;
            }
        }

        return defaultValue;
    }

    private void Print(string glyph, int width)
    {
        if (width == 0)
        {
            if (!char.IsControl(glyph[0]))
            {
                this.Combine(glyph);
            }

            return;
        }

        if (this.PendingWrap || (this.Left + width) > this.Width)
        {
            this.rows[this.Top].Wrapped = true;
            this.Left = 0;
            this.PendingWrap = false;
            this.LineFeed();
        }

        var row = this.rows[this.Top];
        row.Erase(this.Left, this.Left + width);
        row.Cells[this.Left] = glyph;
        if (width == 2)
        {
            row.Cells[this.Left + 1] = WideContinuation;
        }

        this.Advance(width);
    }

    private void Advance(int width)
    {
        this.Left += width;
        if (this.Left >= this.Width)
        {
            this.Left = this.Width - 1;
            this.PendingWrap = true;
        }
    }

    /// <summary>
    /// Displays a combining character in the preceding cell. The emoji variation selector widens it.
    /// </summary>
    /// <param name="glyph">The combining character.</param>
    private void Combine(string glyph)
    {
        var cells = this.rows[this.Top].Cells;
        var left = this.PendingWrap ? this.Left : this.Left - 1;
        var isWide = left > 0 && cells[left] == WideContinuation;
        left = isWide ? left - 1 : left;
        if (left < 0)
        {
            return;
        }

        cells[left] = (cells[left] ?? " ") + glyph;
        if (glyph == "\uFE0F" && !isWide && !this.PendingWrap)
        {
            this.rows[this.Top].Erase(this.Left, this.Left + 1);
            cells[this.Left] = WideContinuation;
            this.Advance(1);
        }
    }

    private void LineFeed()
    {
        if (this.Top < this.Height - 1)
        {
            this.Top++;
            return;
        }

        // Scroll up.
        this.scrollback.Add(this.rows[0]);
        this.rows.RemoveAt(0);
        this.rows.Add(new(this.Width));
    }

    /// <summary>
    /// Joins wrapped rows and wraps them at the new width. The cursor stays on its character.
    /// </summary>
    /// <param name="all">The rows including the scrollback.</param>
    /// <param name="width">The new width.</param>
    /// <param name="cursorRow">The row of the cursor.</param>
    /// <returns>The new rows.</returns>
    private List<Row> Reflow(List<Row> all, int width, ref int cursorRow)
    {
        var result = new List<Row>();
        var cursor = (Left: 0, Row: 0);
        for (var i = 0; i < all.Count; i++)
        {
            var cells = new List<string?>();
            var cursorOffset = -1;
            for (; ; i++)
            {
                if (i == cursorRow)
                {
                    cursorOffset = cells.Count + this.Left;
                }

                var row = all[i];
                cells.AddRange(row.Cells);
                if (!row.Wrapped || i == all.Count - 1)
                {
                    break;
                }

                if (row.Cells[^1] is null)
                {// The next character is wide and did not fit.
                    cells.RemoveAt(cells.Count - 1);
                }
            }

            while (cells.Count > 0 && cells[^1] is null)
            {
                cells.RemoveAt(cells.Count - 1);
            }

            var start = 0;
            do
            {
                var end = Math.Min(start + width, cells.Count);
                if (end < cells.Count && cells[end] == WideContinuation)
                {
                    end--;
                }

                if (cursorOffset >= start)
                {
                    cursor = (Math.Min(cursorOffset - start, width - 1), result.Count);
                }

                var newRow = new Row(width) { Wrapped = end < cells.Count };
                cells.CopyTo(start, newRow.Cells, 0, end - start);
                result.Add(newRow);
                start = end;
            }
            while (start < cells.Count);
        }

        (this.Left, cursorRow) = cursor;
        return result;
    }

    private int ProcessEscape(ReadOnlySpan<char> output, int index)
    {
        if (index + 1 >= output.Length)
        {
            return index;
        }

        var next = output[index + 1];
        if (next == '[')
        {// CSI: parameter bytes, intermediate bytes and a final byte.
            var end = index + 2;
            while (end < output.Length && output[end] is >= '0' and <= '?')
            {
                end++;
            }

            var parameters = output.Slice(index + 2, end - index - 2);
            while (end < output.Length && output[end] is >= ' ' and <= '/')
            {
                end++;
            }

            if (end >= output.Length)
            {
                throw new InvalidOperationException("Incomplete control sequence.");
            }

            this.ExecuteControlSequence(parameters, output[end]);
            return end;
        }
        else if (next == ']')
        {// OSC, terminated by BEL or ST.
            for (var i = index + 2; i < output.Length; i++)
            {
                if (output[i] == '\a')
                {
                    return i;
                }
                else if (output[i] == '\e' && (i + 1) < output.Length && output[i + 1] == '\\')
                {
                    return i + 1;
                }
            }

            throw new InvalidOperationException("Incomplete operating system command.");
        }
        else if (next == '7')
        {
            this.saved = (this.Left, this.Top, this.PendingWrap);
        }
        else if (next == '8')
        {
            (this.Left, this.Top, this.PendingWrap) = this.saved;
        }
        else
        {// Intermediate bytes followed by a final byte, such as a character set designation.
            var end = index + 1;
            while (end < output.Length && output[end] is >= ' ' and <= '/')
            {
                end++;
            }

            return end < output.Length ? end : throw new InvalidOperationException("Incomplete escape sequence.");
        }

        return index + 1;
    }

    private void ExecuteControlSequence(ReadOnlySpan<char> parameters, char final)
    {
        if (parameters.Length > 0 && parameters[0] == '?')
        {
            if (parameters.SequenceEqual("?25"))
            {
                this.CursorVisible = final == 'h';
            }

            return;
        }

        var first = GetParameter(parameters, 0, 0);
        switch (final)
        {
            case 'H':
                this.Top = Math.Clamp(Math.Max(first, 1) - 1, 0, this.Height - 1);
                this.Left = Math.Clamp(Math.Max(GetParameter(parameters, 1, 1), 1) - 1, 0, this.Width - 1);
                this.PendingWrap = false;
                break;

            case 'K': // Erasing also resets the deferred wrap, and in that state erases the last column.
                this.rows[this.Top].Erase(first == 0 ? this.Left : 0, first == 1 ? this.Left + 1 : this.Width);
                this.PendingWrap = false;
                break;

            case 'J':
                if (first is not (0 or 2))
                {
                    throw new NotSupportedException($"Unsupported erase mode {first}.");
                }

                for (var i = first == 0 ? this.Top : 0; i < this.Height; i++)
                {
                    this.rows[i].Erase(first == 0 && i == this.Top ? this.Left : 0, this.Width);
                }

                this.PendingWrap = false;
                break;

            case 'D':
                this.Left = Math.Max(0, this.Left - Math.Max(first, 1));
                this.PendingWrap = false;
                break;

            case 's':
                this.saved = (this.Left, this.Top, this.PendingWrap);
                break;

            case 'u':
                (this.Left, this.Top, this.PendingWrap) = this.saved;
                break;

            case 'm':
                break;

            default:
                throw new NotSupportedException($"Unsupported control sequence '{final}'.");
        }
    }

    private sealed class Row(int width)
    {
        public string?[] Cells { get; private set; } = new string?[width];

        /// <summary>
        /// Gets or sets a value indicating whether the text continues on the next row.
        /// </summary>
        public bool Wrapped { get; set; }

        /// <summary>
        /// Erases the cells. Erasing half of a wide character erases it entirely.
        /// </summary>
        /// <param name="start">The first column.</param>
        /// <param name="end">The column after the last one.</param>
        public void Erase(int start, int end)
        {
            start = this.Cells[start] == WideContinuation ? start - 1 : start;
            end = end < this.Cells.Length && this.Cells[end] == WideContinuation ? end + 1 : end;
            Array.Clear(this.Cells, start, end - start);
            if (end == this.Cells.Length)
            {
                this.Wrapped = false;
            }
        }

        public void SetWidth(int width)
        {
            var cells = this.Cells;
            Array.Resize(ref cells, width);
            this.Cells = cells;
        }

        public override string ToString()
            => string.Concat(this.Cells.Select(static x => x ?? " ")).TrimEnd();
    }
}

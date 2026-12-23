// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Buffers;
using System.Globalization;
using System.Runtime.CompilerServices;
using Arc.Unit;

namespace SimplePrompt.Internal;

/// <summary>
/// Calculates terminal character widths and writes escape sequences into buffers.
/// </summary>
internal static class SimplePromptHelper
{
    /// <summary>
    /// U+FE0F, which displays the preceding character as an emoji.
    /// </summary>
    public const char EmojiVariationSelector = '\uFE0F';

    /// <summary>
    /// The distance between tab stops.
    /// </summary>
    public const int TabWidth = 8;

    public static readonly ConsoleKeyInfo EnterKeyInfo = new(default, ConsoleKey.Enter, false, false, false);

    /// <summary>
    /// The control characters (C0, DEL and C1), which are not displayed but can move the terminal cursor.
    /// </summary>
    public static readonly SearchValues<char> ControlCharacters = CreateControlCharacters();

    /// <summary>
    /// The printable ASCII characters, which occupy one column each.
    /// </summary>
    public static readonly SearchValues<char> PrintableAsciiCharacters = SearchValues.Create(
        " !\"#$%&'()*+,-./0123456789:;<=>?@ABCDEFGHIJKLMNOPQRSTUVWXYZ[\\]^_`abcdefghijklmnopqrstuvwxyz{|}~");

    /// <summary>
    /// The maximum formatted length of two signed 32-bit coordinates, a separator, and a terminator.
    /// </summary>
    private const int MaxSetCursorPositionLength = 24;

    /// <summary>
    /// Gets the sequence which completes the deferred wrap at the right margin, and leaves the cursor on the next row, which is erased.
    /// </summary>
    public static ReadOnlySpan<char> ForceNewLineCursor => " \e[1D\e[K";

    /// <summary>
    /// Gets the sequence which erases the screen from the cursor to its end.
    /// </summary>
    public static ReadOnlySpan<char> EraseToEndOfScreen => "\e[J";

    /// <summary>
    /// Gets the first and last code points of the characters which occupy two columns, in ascending order:
    /// East Asian wide and full width characters and the symbols displayed as emoji by default (UAX #11 and UTS #51).
    /// Unassigned code points between them are included to merge ranges.
    /// </summary>
    private static ReadOnlySpan<int> WideRanges =>
    [
        0x1100, 0x115F, // Hangul initial consonants
        0x231A, 0x231B, 0x2329, 0x232A, 0x23E9, 0x23EC, 0x23F0, 0x23F0, 0x23F3, 0x23F3, 0x25FD, 0x25FE, 0x2614, 0x2615, // Emoji
        0x2648, 0x2653, 0x267F, 0x267F, 0x2693, 0x2693, 0x26A1, 0x26A1, 0x26AA, 0x26AB, 0x26BD, 0x26BE, 0x26C4, 0x26C5,
        0x26CE, 0x26CE, 0x26D4, 0x26D4, 0x26EA, 0x26EA, 0x26F2, 0x26F3, 0x26F5, 0x26F5, 0x26FA, 0x26FA, 0x26FD, 0x26FD,
        0x2705, 0x2705, 0x270A, 0x270B, 0x2728, 0x2728, 0x274C, 0x274C, 0x274E, 0x274E, 0x2753, 0x2755, 0x2757, 0x2757,
        0x2795, 0x2797, 0x27B0, 0x27B0, 0x27BF, 0x27BF, 0x2B1B, 0x2B1C, 0x2B50, 0x2B50, 0x2B55, 0x2B55,
        0x2E80, 0x303E, 0x3041, 0x3247, 0x3250, 0xA4C6, // CJK, kana, Bopomofo, Hangul compatibility jamo, Yi
        0xA960, 0xA97C, 0xAC00, 0xD7A3, // Hangul
        0xF900, 0xFAFF, 0xFE10, 0xFE19, 0xFE30, 0xFE6B, 0xFF01, 0xFF60, 0xFFE0, 0xFFE6, // CJK compatibility and full width forms
        0x16FE0, 0x18DFF, 0x1AFF0, 0x1B2FF, // Tangut, Khitan, Kana supplement, Nushu
        0x1F004, 0x1F004, 0x1F0CF, 0x1F0CF, 0x1F18E, 0x1F18E, 0x1F191, 0x1F19A, 0x1F1E6, 0x1F202, 0x1F210, 0x1F23B, // Emoji
        0x1F240, 0x1F248, 0x1F250, 0x1F251, 0x1F260, 0x1F265, 0x1F300, 0x1F320, 0x1F32D, 0x1F335, 0x1F337, 0x1F37C,
        0x1F37E, 0x1F393, 0x1F3A0, 0x1F3CA, 0x1F3CF, 0x1F3D3, 0x1F3E0, 0x1F3F0, 0x1F3F4, 0x1F3F4, 0x1F3F8, 0x1F43E,
        0x1F440, 0x1F440, 0x1F442, 0x1F4FC, 0x1F4FF, 0x1F53D, 0x1F54B, 0x1F54E, 0x1F550, 0x1F567, 0x1F57A, 0x1F57A,
        0x1F595, 0x1F596, 0x1F5A4, 0x1F5A4, 0x1F5FB, 0x1F64F, 0x1F680, 0x1F6C5, 0x1F6CC, 0x1F6CC, 0x1F6D0, 0x1F6D2,
        0x1F6D5, 0x1F6DF, 0x1F6EB, 0x1F6EC, 0x1F6F4, 0x1F6FF, 0x1F7E0, 0x1F7FF, 0x1F90C, 0x1F93A, 0x1F93C, 0x1F945,
        0x1F947, 0x1F9FF, 0x1FA70, 0x1FAFF,
        0x20000, 0x3FFFD, // CJK extensions
    ];

    public static bool IsMultiline(this ReadLineMode mode)
        => mode != ReadLineMode.Singleline;

    /// <summary>
    /// Gets the index of the last character of the escape sequence that starts at <paramref name="index"/>.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <param name="index">The index of the escape character.</param>
    /// <returns>The index of the last character of the sequence. An incomplete sequence extends to the end of the text.</returns>
    /// <remarks>
    /// Recognizes control sequences (CSI), control strings such as OSC terminated by BEL or ST,
    /// and other escape sequences such as <c>ESC 7</c> (ECMA-48).
    /// </remarks>
    public static int GetEscapeSequenceEnd(ReadOnlySpan<char> text, int index)
    {
        if (++index < text.Length)
        {
            var c = text[index];
            if (c == '[')
            {// Parameter and intermediate bytes followed by a final byte.
                while (++index < text.Length)
                {
                    if (text[index] is >= '@' and <= '~')
                    {
                        return index;
                    }
                }
            }
            else if (c is ']' or 'P' or 'X' or '^' or '_')
            {// OSC, DCS, SOS, PM or APC string.
                while (++index < text.Length)
                {
                    if (text[index] == '\a')
                    {
                        return index;
                    }
                    else if (text[index] == '\e')
                    {// ST (ESC \), or a new sequence which terminates the string.
                        return (index + 1) < text.Length && text[index + 1] == '\\' ? index + 1 : index - 1;
                    }
                }
            }
            else
            {// Intermediate bytes followed by a final byte.
                while (index < text.Length && text[index] is >= ' ' and <= '/')
                {
                    index++;
                }

                if (index < text.Length)
                {
                    return index;
                }
            }
        }

        return text.Length - 1;
    }

    /// <summary>
    /// Determines whether the text displays anything, as opposed to escape sequences and control characters only.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns><see langword="true"/> if the text contains a character to be displayed.</returns>
    public static bool HasVisibleCharacters(ReadOnlySpan<char> text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\e')
            {
                i = GetEscapeSequenceEnd(text, i);
            }
            else if (!char.IsControl(text[i]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Estimates the terminal column width of a Unicode code point, without grapheme-cluster shaping.
    /// </summary>
    /// <param name="codePoint">The Unicode code point.</param>
    /// <returns>
    /// Zero for control characters, combining marks and invisible format characters, two for wide characters, or one otherwise.
    /// </returns>
    public static byte GetCharWidth(int codePoint)
    {
        // Fast path: ASCII (the vast majority of the input/output).
        if (codePoint < 0x7F)
        {
            return codePoint < 0x20 ? (byte)0 : (byte)1;
        }

        // Control characters
        if (codePoint < 0xA0)
        {
            return 0;
        }

        // Latin-1 supplement to spacing modifier letters: always single width and never a combining mark
        // (combining diacritical marks start at U+0300).
        if (codePoint < 0x0300)
        {
            return 1;
        }

        // Fast path: Kanji, Hiragana, Katakana and Hangul syllables
        if (codePoint is (>= 0x4E00 and <= 0x9FFF) or (>= 0x3041 and <= 0x3096) or (>= 0x309B and <= 0x30FF) or (>= 0xAC00 and <= 0xD7A3))
        {
            return 2;
        }

        switch (CharUnicodeInfo.GetUnicodeCategory(codePoint))
        {
            case UnicodeCategory.NonSpacingMark:
            case UnicodeCategory.EnclosingMark:
                return 0;

            case UnicodeCategory.Format:
                // Zero-width spaces and joiners, directional controls and tags are invisible,
                // whereas the marks prepended to numbers in Arabic, Syriac and Kaithi are displayed.
                return codePoint is (>= 0x0600 and <= 0x0605) or 0x06DD or 0x070F or 0x0890 or 0x0891 or 0x08E2 or 0x110BD or 0x110CD ? (byte)1 : (byte)0;
        }

        // Hangul vowels and final consonants, which are combined with the initial consonant
        if (codePoint is (>= 0x1160 and <= 0x11FF) or (>= 0xD7B0 and <= 0xD7FF))
        {
            return 0;
        }

        return IsWide(codePoint) ? (byte)2 : (byte)1;
    }

    /// <summary>
    /// Estimates the terminal column width of a Unicode code point which follows another character.
    /// </summary>
    /// <param name="codePoint">The Unicode code point.</param>
    /// <param name="displayedWidth">
    /// The width of the preceding character, including the characters combined with it. It is updated for the next code point.
    /// </param>
    /// <returns>The columns added by the code point. <see cref="EmojiVariationSelector"/> widens a single-width symbol by one column.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte GetCharWidth(int codePoint, ref int displayedWidth)
    {
        if (codePoint == EmojiVariationSelector && displayedWidth == 1)
        {
            displayedWidth = 2;
            return 1;
        }

        var width = GetCharWidth(codePoint);
        if (width > 0)
        {
            displayedWidth = width;
        }

        return width;
    }

    /// <summary>
    /// Writes the "move cursor to (left, top)" escape sequence (CSI row;column H) and advances <paramref name="destination"/>.
    /// </summary>
    /// <param name="destination">The destination buffer. It is sliced by the number of written characters.</param>
    /// <param name="left">The zero-based column.</param>
    /// <param name="top">The zero-based row.</param>
    /// <returns><see langword="true"/> if the sequence was written; otherwise, <see langword="false"/>.</returns>
    public static bool TryCopySetCursor(ref Span<char> destination, int left, int top)
    {
        // ConsoleHelper.CursorPositionPrefixSpan + "{top + 1};{left + 1}H"
        if (destination.Length < (ConsoleHelper.CursorPositionPrefixSpan.Length + MaxSetCursorPositionLength))
        {
            return false;
        }

        var buffer = destination;
        ConsoleHelper.CursorPositionPrefixSpan.CopyTo(buffer);
        buffer = buffer.Slice(ConsoleHelper.CursorPositionPrefixSpan.Length);

        (top + 1).TryFormat(buffer, out var written, default, CultureInfo.InvariantCulture);
        buffer = buffer.Slice(written);
        buffer[0] = ';';
        buffer = buffer.Slice(1);

        (left + 1).TryFormat(buffer, out written, default, CultureInfo.InvariantCulture);
        buffer = buffer.Slice(written);
        buffer[0] = 'H';
        destination = buffer.Slice(1);
        return true;
    }

    private static bool IsWide(int codePoint)
    {
        var ranges = WideRanges;
        var low = 0;
        var high = (ranges.Length / 2) - 1;
        while (low <= high)
        {
            var i = low + ((high - low) / 2);
            if (codePoint < ranges[i * 2])
            {
                high = i - 1;
            }
            else if (codePoint > ranges[(i * 2) + 1])
            {
                low = i + 1;
            }
            else
            {
                return true;
            }
        }

        return false;
    }

    private static SearchValues<char> CreateControlCharacters()
    {
        Span<char> characters = stackalloc char[0x20 + 0x21];
        for (var i = 0; i < 0x20; i++)
        {// C0
            characters[i] = (char)i;
        }

        for (var i = 0; i < 0x21; i++)
        {// DEL and C1
            characters[0x20 + i] = (char)(0x7F + i);
        }

        return SearchValues.Create(characters);
    }
}

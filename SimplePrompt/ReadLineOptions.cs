// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

#pragma warning disable SA1204 // Static elements should appear before instance elements

namespace SimplePrompt;

/// <summary>
/// Specifies the prompt, editing, and validation options of a read.
/// </summary>
/// <remarks>
/// <para>
/// Instances are immutable. Derive your options from a preset with a <c>with</c> expression: <see cref="SingleLine"/> suits ordinary prompts,
/// whereas <c>new ReadLineOptions()</c> allows multiline input and is equal to <see cref="Multiline"/>.
/// </para>
/// <para>
/// When Enter is pressed, <see cref="AllowEmptyInput"/> is checked first, then the multiline options, and finally <see cref="SubmitHook"/>.
/// </para>
/// <para>
/// An object can be reused for consecutive reads. While its read is pending, passing the same object to
/// <see cref="SimpleConsole.ReadLineAsync(ReadLineOptions?, CancellationToken)"/> returns the task of that read instead of starting another.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var options = ReadLineOptions.SingleLine with
/// {
///     Prompt = "Port> ",
///     CancelOnEscape = true,
///     SubmitHook = text => ushort.TryParse(text, out _) ? text : null, // Prompt again unless the text is a port number.
/// };
/// </code>
/// </example>
public record class ReadLineOptions
{
    /// <summary>
    /// Options for a single line of up to 1024 UTF-16 code units. Enter always submits the input, unless it is empty.
    /// </summary>
    public static readonly ReadLineOptions SingleLine = new()
    {
        MaxInputLength = 1024,
        MultilineDelimiter = null,
        LineContinuationCharacter = default,
        AllowEmptyInput = false,
    };

    /// <summary>
    /// The default options. Enter submits a single line, unless it contains <c>"""</c>, which starts multiline input.
    /// See <see cref="MultilineDelimiter"/>.
    /// </summary>
    public static readonly ReadLineOptions Multiline = new()
    {
    };

    /// <summary>
    /// Options for a single line of up to 3 characters that accept only y, yes, n, or no, ignoring case and surrounding white space.
    /// Other input is rejected, and the prompt appears again.
    /// </summary>
    /// <remarks>
    /// Both answers return <see cref="Arc.Unit.InputResultKind.Success"/> with the text as typed; <see cref="Arc.Unit.InputResultKind.No"/> is never
    /// returned. Check the text, for example with <c>result.Text.Trim().StartsWith("y", StringComparison.OrdinalIgnoreCase)</c>.
    /// White space counts toward the limit: <c>" y"</c> is accepted, but <c>" yes"</c> is not. Set <see cref="Prompt"/> to the question.
    /// </remarks>
    public static readonly ReadLineOptions YesNo = new()
    {
        MaxInputLength = 3,
        MultilineDelimiter = default,
        CancelOnEscape = false,
        SubmitHook = static text =>
        {
            var st = text.AsSpan().Trim();
            if (st.Equals("y", StringComparison.OrdinalIgnoreCase) ||
                st.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                st.Equals("n", StringComparison.OrdinalIgnoreCase) ||
                st.Equals("no", StringComparison.OrdinalIgnoreCase))
            {
                return text;
            }

            return null;
        },
    };

    /// <summary>
    /// Gets the color of the input. Defaults to <see cref="ConsoleColor.Yellow"/>.
    /// </summary>
    /// <remarks>
    /// Use <see cref="Arc.Unit.ConsoleHelper.DefaultColor"/> for the default color of the terminal.
    /// To color the prompt, include escape sequences in <see cref="Prompt"/>.
    /// </remarks>
    public ConsoleColor InputColor { get; init; } = ConsoleColor.Yellow;

    /// <summary>
    /// Gets the maximum length of the input in UTF-16 code units. Defaults to 65536.
    /// </summary>
    /// <remarks>
    /// Characters beyond the limit are ignored, without splitting a surrogate pair. Each line break of multiline input counts as one code unit.
    /// Text returned by <see cref="SubmitHook"/> is not limited. Zero or a negative value accepts no characters.
    /// </remarks>
    public int MaxInputLength { get; init; } = 1024 * 64;

    /// <summary>
    /// Gets the text displayed before the input. Defaults to <c>"> "</c>.
    /// </summary>
    /// <remarks>
    /// May contain newlines, tabs, and escape sequences such as colors. The input follows the last line.
    /// The prompt always starts at the beginning of a line, so include labels here instead of writing them before the read.
    /// </remarks>
    public string Prompt { get; init; } = "> ";

    /// <summary>
    /// Gets the text displayed before the second and later lines of multiline input. Defaults to <c>"# "</c>.
    /// </summary>
    /// <remarks>May contain tabs and escape sequences such as colors. Newlines are ignored.</remarks>
    public string ContinuationPrompt { get; init; } = "# ";

    /// <summary>
    /// Gets the delimiter that starts and ends multiline input. Defaults to three double quotes (<c>"""</c>).
    /// <see langword="null"/> or an empty string disables it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Multiline input starts when Enter is pressed on a first line that contains the delimiter an odd number of times.
    /// It is submitted when Enter is pressed on a later line that also contains the delimiter an odd number of times.
    /// </para>
    /// <para>
    /// The lines are joined with <c>\n</c>, and the delimiters are kept: entering <c>"""</c>, <c>first</c>, and <c>second"""</c>
    /// returns <c>"""\nfirst\nsecond"""</c>.
    /// </para>
    /// </remarks>
    public string? MultilineDelimiter { get; init; } = "\"\"\"";

    /// <summary>
    /// Gets the character that continues the input on the next line when it ends a line, such as <c>'\\'</c>.
    /// Defaults to <c>'\0'</c>, which disables it.
    /// </summary>
    /// <remarks>
    /// The first line that does not end with the character submits the input. The lines are joined without newlines, and the continuation
    /// characters are removed: entering <c>abc\</c> and <c>def</c> returns <c>abcdef</c>.
    /// Disable <see cref="MultilineDelimiter"/> when using this option, as in <see cref="SingleLine"/>.
    /// </remarks>
    public char LineContinuationCharacter { get; init; }

    /// <summary>
    /// Gets a value indicating whether Escape cancels the read, which then returns <see cref="Arc.Unit.InputResultKind.Canceled"/>.
    /// Defaults to <see langword="false"/>.
    /// </summary>
    /// <remarks>If <see langword="true"/>, Escape is not passed to <see cref="KeyInputHook"/>.</remarks>
    public bool CancelOnEscape { get; init; }

    /// <summary>
    /// Gets a value indicating whether Enter submits empty input. Defaults to <see langword="false"/>: Enter is ignored while the input is empty.
    /// </summary>
    /// <remarks>White space counts as input. Blank lines within multiline input are always allowed.</remarks>
    public bool AllowEmptyInput { get; init; }

    /// <summary>
    /// Gets the character displayed instead of the input, such as <c>'*'</c> for passwords. Defaults to <c>'\0'</c>, which displays the input.
    /// </summary>
    /// <remarks>
    /// Use a printable character that occupies one column. It appears twice for each character that occupies two columns.
    /// The result contains the actual input.
    /// </remarks>
    public char MaskingCharacter { get; init; }

    /// <summary>
    /// Gets the hook that receives each key of this read before it is processed. Defaults to <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Runs after <see cref="SimpleConsole.KeyInputHook"/> and the <see cref="CancelOnEscape"/> check. Enter is passed without modifiers.
    /// Text from <see cref="SimpleConsole.EnqueueLine"/> does not pass through the hook.
    /// </para>
    /// <para>
    /// If the hook starts a nested read, return <see cref="KeyInputHookResult.Handled"/>. Otherwise, the nested read receives the key, too.
    /// </para>
    /// </remarks>
    public KeyInputHook? KeyInputHook { get; init; }

    /// <summary>
    /// Gets the hook that validates or transforms the submitted text. Defaults to <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// Return the text to accept it, another text to replace it, or <see langword="null"/> to reject it and prompt again with empty input.
    /// </remarks>
    public SubmitHook? SubmitHook { get; init; }
}

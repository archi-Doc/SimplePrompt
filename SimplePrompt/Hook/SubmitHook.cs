// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace SimplePrompt;

/// <summary>
/// Validates or transforms the input when it is submitted.
/// </summary>
/// <param name="text">The complete input. Lines of multiline input are already joined.</param>
/// <returns>The text that the read returns, or <see langword="null"/> to reject the input and prompt again with empty input.</returns>
/// <remarks>
/// <para>
/// To explain a rejection, write a message in the hook; it appears above the rejected input.
/// The returned text may be empty, and is not limited by <see cref="ReadLineOptions.MaxInputLength"/>.
/// </para>
/// <para>
/// The hook runs on the input worker, so return quickly, and do not wait for another read, which would never complete.
/// If the hook throws an exception, the task of the read fails with it.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var options = ReadLineOptions.SingleLine with
/// {
///     Prompt = "Age> ",
///     SubmitHook = text =>
///     {
///         if (int.TryParse(text, out var age) &amp;&amp; age >= 0)
///         {
///             return text;
///         }
///
///         SimpleConsole.Instance.WriteLine("Enter a number.", ConsoleColor.Red);
///         return null;
///     },
/// };
/// </code>
/// </example>
public delegate string? SubmitHook(string text);

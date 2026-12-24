// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace SimplePrompt;

/// <summary>
/// Specifies what to do with a key after a <see cref="KeyInputHook"/> has run.
/// </summary>
public enum KeyInputHookResult
{
    /// <summary>
    /// Processes the key as usual, including changes made through the <see langword="ref"/> parameter of the hook.
    /// </summary>
    NotHandled = 0,

    /// <summary>
    /// Discards the key. The read continues.
    /// </summary>
    Handled = 1,

    /// <summary>
    /// Discards the key and cancels the read, which then returns <see cref="Arc.Unit.InputResultKind.Canceled"/>.
    /// </summary>
    /// <remarks>In <see cref="SimpleConsole.KeyInputHook"/>, this only discards the key, like <see cref="Handled"/>.</remarks>
    Cancel = 2,
}

/// <summary>
/// Inspects, replaces, or discards a key before it is processed.
/// </summary>
/// <param name="keyInfo">
/// The key. To replace it, assign another <see cref="ConsoleKeyInfo"/> and return <see cref="KeyInputHookResult.NotHandled"/>.
/// </param>
/// <returns>What to do with the key.</returns>
/// <remarks>
/// <para>
/// Check <see cref="ConsoleKeyInfo.KeyChar"/> for characters, and <see cref="ConsoleKeyInfo.Key"/> for other keys such as F1 or Enter.
/// On Unix, <see cref="ConsoleKeyInfo.Key"/> is not set for many symbols.
/// </para>
/// <para>
/// The hook runs on the input worker, so return quickly. It may write output or start a read, but must not wait for a read,
/// which would never complete. If the hook throws an exception, the task of the read fails with it.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// var options = ReadLineOptions.SingleLine with
/// {
///     KeyInputHook = (ref ConsoleKeyInfo keyInfo) =>
///         keyInfo.Key == ConsoleKey.F1 ? KeyInputHookResult.Cancel : KeyInputHookResult.NotHandled,
/// };
/// </code>
/// </example>
public delegate KeyInputHookResult KeyInputHook(ref ConsoleKeyInfo keyInfo);

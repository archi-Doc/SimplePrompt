// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace SimplePrompt;

// Shortcuts to the cursor and window state of SimpleConsole.Instance.
// These values are tracked by SimpleConsole and are returned without querying the terminal.
public partial class SimpleConsole
{
    /// <summary>
    /// Gets the tracked cursor column. The leftmost column is 0.
    /// </summary>
    /// <remarks>
    /// The position follows the output of this class and is not queried from the terminal. See <see cref="SynchronizeCursorPosition"/>.
    /// </remarks>
    public static int CursorLeft => SimpleConsole.Instance._cursorLeft;

    /// <summary>
    /// Gets the tracked cursor row within the window. The top row is 0.
    /// </summary>
    /// <remarks>
    /// The position follows the output of this class and is not queried from the terminal. See <see cref="SynchronizeCursorPosition"/>.
    /// </remarks>
    public static int CursorTop => SimpleConsole.Instance._cursorTop;

    /// <summary>
    /// Gets the window width in columns, but at least 30.
    /// </summary>
    /// <remarks>The input worker updates the value about every 100 milliseconds.</remarks>
    public static int WindowWidth => SimpleConsole.Instance._windowWidth;

    /// <summary>
    /// Gets the window height in rows, but at least 10.
    /// </summary>
    /// <remarks>The input worker updates the value about every 100 milliseconds.</remarks>
    public static int WindowHeight => SimpleConsole.Instance._windowHeight;

    /// <summary>
    /// Gets the tracked cursor position, the same as <see cref="CursorLeft"/> and <see cref="CursorTop"/>.
    /// </summary>
    /// <returns>The column and the row within the window, both starting at 0.</returns>
    public static (int Left, int Top) GetCursorPosition()
        => (SimpleConsole.Instance._cursorLeft, SimpleConsole.Instance._cursorTop);
}

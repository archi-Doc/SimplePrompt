// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using SimplePrompt.Internal;

namespace xUnitTest;

/// <summary>
/// Tests the terminal input decoding (the escape sequences a terminal sends over stdin).
/// </summary>
/// <param name="fixture">The shared console fixture.</param>
[Collection(SimpleConsoleTests.Name)]
public class RawConsoleTest(SimpleConsoleFixture fixture)
{
    [Fact]
    public void PlainCharacters()
    {
        var keys = this.Decode("abc");
        Assert.Equal(3, keys.Count);
        Assert.Equal('a', keys[0].KeyChar);
        Assert.Equal(ConsoleKey.A, keys[0].Key);
        Assert.Equal('b', keys[1].KeyChar);
        Assert.Equal('c', keys[2].KeyChar);
        Assert.Equal(default, keys[0].Modifiers);
    }

    [Fact]
    public void UpperCaseAndDigits()
    {
        var keys = this.Decode("A5");
        Assert.Equal(ConsoleKey.A, keys[0].Key);
        Assert.Equal(ConsoleModifiers.Shift, keys[0].Modifiers);
        Assert.Equal(ConsoleKey.D5, keys[1].Key);
        Assert.Equal('5', keys[1].KeyChar);
    }

    [Theory]
    [InlineData("\r", ConsoleKey.Enter)]
    [InlineData("\t", ConsoleKey.Tab)]
    [InlineData(" ", ConsoleKey.Spacebar)]
    [InlineData("\u007F", ConsoleKey.Backspace)]
    [InlineData("\e", ConsoleKey.Escape)]
    [InlineData(",", ConsoleKey.OemComma)]
    [InlineData(".", ConsoleKey.OemPeriod)]
    [InlineData("+", ConsoleKey.Add)]
    [InlineData("-", ConsoleKey.Subtract)]
    [InlineData("*", ConsoleKey.Multiply)]
    [InlineData("/", ConsoleKey.Divide)]
    public void SingleCharacterKeys(string input, ConsoleKey expected)
    {
        var keys = this.Decode(input);
        Assert.Single(keys);
        Assert.Equal(expected, keys[0].Key);
    }

    [Fact]
    public void ControlCharacters()
    {
        var keys = this.Decode("\u0001"); // Ctrl+A
        Assert.Single(keys);
        Assert.Equal(ConsoleKey.A, keys[0].Key);
        Assert.Equal(ConsoleModifiers.Control, keys[0].Modifiers);

        keys = this.Decode("\u0015"); // Ctrl+U
        Assert.Equal(ConsoleKey.U, keys[0].Key);
        Assert.Equal(ConsoleModifiers.Control, keys[0].Modifiers);

        keys = this.Decode("\b"); // Ctrl+H
        Assert.Equal(ConsoleKey.Backspace, keys[0].Key);
        Assert.Equal(ConsoleModifiers.Control, keys[0].Modifiers);
    }

    [Fact]
    public void AltAndCharacter()
    {
        // Escape followed by a single character is Alt + that character.
        var keys = this.Decode("\ea");
        Assert.Single(keys);
        Assert.Equal(ConsoleKey.A, keys[0].Key);
        Assert.Equal('a', keys[0].KeyChar);
        Assert.Equal(ConsoleModifiers.Alt, keys[0].Modifiers);
    }

    [Fact]
    public void AltKeyFollowedByOtherKeys()
    {
        var keys = this.Decode("\eabc");
        Assert.Equal(3, keys.Count);
        Assert.Equal(ConsoleModifiers.Alt, keys[0].Modifiers);
        Assert.Equal('a', keys[0].KeyChar);
        Assert.Equal('b', keys[1].KeyChar);
        Assert.Equal('c', keys[2].KeyChar);
    }

    [Theory]
    [InlineData("\e[A", ConsoleKey.UpArrow)]
    [InlineData("\e[B", ConsoleKey.DownArrow)]
    [InlineData("\e[C", ConsoleKey.RightArrow)]
    [InlineData("\e[D", ConsoleKey.LeftArrow)]
    [InlineData("\e[H", ConsoleKey.Home)]
    [InlineData("\eOA", ConsoleKey.UpArrow)]
    [InlineData("\eOB", ConsoleKey.DownArrow)]
    [InlineData("\eOC", ConsoleKey.RightArrow)]
    [InlineData("\eOD", ConsoleKey.LeftArrow)]
    [InlineData("\eOH", ConsoleKey.Home)]
    [InlineData("\eOF", ConsoleKey.End)]
    [InlineData("\eOP", ConsoleKey.F1)]
    [InlineData("\eOQ", ConsoleKey.F2)]
    public void ThreeCharacterSequences(string input, ConsoleKey expected)
    {
        var keys = this.Decode(input);
        Assert.Single(keys);
        Assert.Equal(expected, keys[0].Key);
    }

    [Theory]
    [InlineData("\e[1~", ConsoleKey.Home)]
    [InlineData("\e[2~", ConsoleKey.Insert)]
    [InlineData("\e[3~", ConsoleKey.Delete)]
    [InlineData("\e[4~", ConsoleKey.End)]
    [InlineData("\e[5~", ConsoleKey.PageUp)]
    [InlineData("\e[6~", ConsoleKey.PageDown)]
    [InlineData("\e[11~", ConsoleKey.F1)]
    [InlineData("\e[15~", ConsoleKey.F5)]
    [InlineData("\e[24~", ConsoleKey.F12)]
    public void VtSequences(string input, ConsoleKey expected)
    {
        var keys = this.Decode(input);
        Assert.Single(keys);
        Assert.Equal(expected, keys[0].Key);
    }

    [Theory]
    [InlineData("\e[1;2A", ConsoleModifiers.Shift)]
    [InlineData("\e[1;3A", ConsoleModifiers.Alt)]
    [InlineData("\e[1;4A", ConsoleModifiers.Shift | ConsoleModifiers.Alt)]
    [InlineData("\e[1;5A", ConsoleModifiers.Control)]
    [InlineData("\e[1;6A", ConsoleModifiers.Shift | ConsoleModifiers.Control)]
    [InlineData("\e[1;7A", ConsoleModifiers.Alt | ConsoleModifiers.Control)]
    [InlineData("\e[1;8A", ConsoleModifiers.Shift | ConsoleModifiers.Alt | ConsoleModifiers.Control)]
    public void ModifiedSequences(string input, ConsoleModifiers expected)
    {
        var keys = this.Decode(input);
        Assert.Single(keys);
        Assert.Equal(ConsoleKey.UpArrow, keys[0].Key);
        Assert.Equal(expected, keys[0].Modifiers);
    }

    [Fact]
    public void ModifiedVtSequence()
    {
        var keys = this.Decode("\e[3;5~"); // Ctrl+Delete
        Assert.Single(keys);
        Assert.Equal(ConsoleKey.Delete, keys[0].Key);
        Assert.Equal(ConsoleModifiers.Control, keys[0].Modifiers);
    }

    [Fact]
    public void SequenceFollowedByText()
    {
        var keys = this.Decode("\e[Aab");
        Assert.Equal(3, keys.Count);
        Assert.Equal(ConsoleKey.UpArrow, keys[0].Key);
        Assert.Equal('a', keys[1].KeyChar);
        Assert.Equal('b', keys[2].KeyChar);
    }

    [Fact]
    public void MultipleSequences()
    {
        var keys = this.Decode("\e[A\e[B\e[3~");
        Assert.Equal(3, keys.Count);
        Assert.Equal(ConsoleKey.UpArrow, keys[0].Key);
        Assert.Equal(ConsoleKey.DownArrow, keys[1].Key);
        Assert.Equal(ConsoleKey.Delete, keys[2].Key);
    }

    [Fact]
    public void NonAsciiCharacters()
    {
        var keys = this.Decode("あ漢");
        Assert.Equal(2, keys.Count);
        Assert.Equal('あ', keys[0].KeyChar);
        Assert.Equal('漢', keys[1].KeyChar);
    }

    [Fact]
    public void SurrogatePair()
    {
        var keys = this.Decode("\U0001F600");
        Assert.Equal(2, keys.Count); // The pair is delivered as two key inputs.
        Assert.True(char.IsHighSurrogate(keys[0].KeyChar));
        Assert.True(char.IsLowSurrogate(keys[1].KeyChar));
    }

    [Fact]
    public void UnknownSequenceIsNotDiscarded()
    {
        // An unknown sequence falls back to single character parsing instead of being dropped.
        var keys = this.Decode("\e[\0");
        Assert.NotEmpty(keys);
        Assert.Equal(ConsoleKey.Escape, keys[0].Key);
    }

    [Fact]
    public void EmptyInput()
        => Assert.Empty(this.Decode(string.Empty));

    [Theory]
    [InlineData("\e[1\u0661~")]
    [InlineData("\e[1\uFF11~")]
    [InlineData("\e[1\u0661;5~")]
    public void NonAsciiSequenceNumberIsPreserved(string input)
    {
        var keys = this.Decode(input);
        Assert.Equal(input, new string(keys.Select(key => key.KeyChar).ToArray()));
    }

    [Theory]
    [InlineData("\e[[A", ConsoleKey.F1)]
    [InlineData("\e[[E", ConsoleKey.F5)]
    [InlineData("\e[25~", ConsoleKey.F13)]
    [InlineData("\e[26~", ConsoleKey.F14)]
    [InlineData("\e[28~", ConsoleKey.F15)]
    [InlineData("\e[29~", ConsoleKey.F16)]
    [InlineData("\e[31~", ConsoleKey.F17)]
    [InlineData("\e[32~", ConsoleKey.F18)]
    [InlineData("\e[33~", ConsoleKey.F19)]
    [InlineData("\e[34~", ConsoleKey.F20)]
    public void ExtendedFunctionKeysLeaveFollowingTextIntact(string input, ConsoleKey expected)
    {
        var keys = this.Decode(input + "x");
        Assert.Equal(2, keys.Count);
        Assert.Equal(expected, keys[0].Key);
        Assert.Equal('x', keys[1].KeyChar);
    }

    [Theory]
    [InlineData("\eOM", ConsoleKey.Enter, '\r')]
    [InlineData("\eOj", ConsoleKey.Multiply, '*')]
    [InlineData("\eOk", ConsoleKey.Add, '+')]
    [InlineData("\eOm", ConsoleKey.Subtract, '-')]
    [InlineData("\eOo", ConsoleKey.Divide, '/')]
    public void ApplicationKeypadPreservesCharacter(string input, ConsoleKey key, char character)
    {
        var decoded = Assert.Single(this.Decode(input));
        Assert.Equal(key, decoded.Key);
        Assert.Equal(character, decoded.KeyChar);
    }

    [Theory]
    [InlineData("\e\e[A", ConsoleModifiers.Alt)]
    [InlineData("\e\e[1;5A", ConsoleModifiers.Alt | ConsoleModifiers.Control)]
    [InlineData("\e[1$", ConsoleModifiers.Shift)]
    [InlineData("\e[1^", ConsoleModifiers.Control)]
    [InlineData("\e[1@", ConsoleModifiers.Shift | ConsoleModifiers.Control)]
    public void AltAndRxvtModifiers(string input, ConsoleModifiers modifiers)
    {
        var key = Assert.Single(this.Decode(input));
        Assert.Equal(input.StartsWith("\e\e", StringComparison.Ordinal) ? ConsoleKey.UpArrow : ConsoleKey.Home, key.Key);
        Assert.Equal(modifiers, key.Modifiers);
    }

    [Theory]
    [InlineData("\e[")]
    [InlineData("\e[99~")]
    [InlineData("\e[1;9A")]
    [InlineData("\e[1;5?")]
    [InlineData("\e[1;5G")]
    [InlineData("\e[9;5~")]
    [InlineData("\e[1;")]
    [InlineData("\e[0~")]
    [InlineData("\eO?")]
    public void MalformedSequencesPreserveCharactersAndRecover(string input)
    {
        var keys = this.Decode(input + "\e[A");
        Assert.Equal(ConsoleKey.UpArrow, keys[^1].Key);
        Assert.Equal(input, new string(keys.Take(keys.Count - 1).Select(key => key.KeyChar).ToArray()));
    }

    [Theory]
    [InlineData("=", '=', default(ConsoleKey), ConsoleModifiers.None)]
    [InlineData("\0", '\0', ConsoleKey.D2, ConsoleModifiers.Control)]
    [InlineData("\u001C", '\0', ConsoleKey.D4, ConsoleModifiers.Control)]
    [InlineData("\u001F", '\0', ConsoleKey.D7, ConsoleModifiers.Control)]
    [InlineData("\e\u0001", '\0', ConsoleKey.A, ConsoleModifiers.Control | ConsoleModifiers.Alt)]
    [InlineData("\e日", '日', default(ConsoleKey), ConsoleModifiers.None)]
    public void OtherCharacters(string input, char character, ConsoleKey key, ConsoleModifiers modifiers)
        => Assert.Equal(new ConsoleKeyInfo(character, key, modifiers.HasFlag(ConsoleModifiers.Shift), modifiers.HasFlag(ConsoleModifiers.Alt), modifiers.HasFlag(ConsoleModifiers.Control)), Assert.Single(this.Decode(input)));

    [Fact]
    public void EscapeKeyFollowedByAltAndCharacter()
    {
        var keys = this.Decode("\e\eab");
        Assert.Equal([ConsoleKey.Escape, ConsoleKey.A, ConsoleKey.B], keys.Select(static x => x.Key));
        Assert.Equal([ConsoleModifiers.None, ConsoleModifiers.Alt, ConsoleModifiers.None], keys.Select(static x => x.Modifiers));
    }

    [Fact]
    public void NumberedFunctionKeys()
    {
        (int Number, ConsoleKey Key)[] keys =
        [
            (7, ConsoleKey.Home), (8, ConsoleKey.End), (12, ConsoleKey.F2), (13, ConsoleKey.F3), (14, ConsoleKey.F4), (17, ConsoleKey.F6),
            (18, ConsoleKey.F7), (19, ConsoleKey.F8), (20, ConsoleKey.F9), (21, ConsoleKey.F10), (23, ConsoleKey.F11),
        ];
        foreach (var (number, key) in keys)
        {
            Assert.Equal(key, Assert.Single(this.Decode($"\e[{number}~")).Key);
        }
    }

    [Theory]
    [InlineData("", "\eO", "ABCDHFwPQRSTUVWXYZ", "UpArrow,DownArrow,RightArrow,LeftArrow,Home,End,End,F1,F2,F3,F4,F5,F6,F7,F8,F9,F10,F11", ConsoleModifiers.None)]
    [InlineData("", "\eO", "xrvtqnpsy", "UpArrow,DownArrow,RightArrow,LeftArrow,End,Delete,Insert,PageDown,PageUp", ConsoleModifiers.None)]
    [InlineData("", "\eO", "abcd", "UpArrow,DownArrow,RightArrow,LeftArrow", ConsoleModifiers.Shift)]
    [InlineData("", "\eO", "Eu[", "NoName,NoName,F12", ConsoleModifiers.None)]
    [InlineData("rxvt", "\eO", "w", "Home", ConsoleModifiers.None)]
    [InlineData("rxvt", "\e[", "abcd", "UpArrow,DownArrow,RightArrow,LeftArrow", ConsoleModifiers.Shift)]
    [InlineData("rxvt", "\e[", "ABCDHF", "UpArrow,DownArrow,RightArrow,LeftArrow,Home,End", ConsoleModifiers.None)]
    [InlineData("", "\e[", "ABCDFGHI", "UpArrow,DownArrow,RightArrow,LeftArrow,End,PageDown,Home,PageUp", ConsoleModifiers.None)] // SCO
    [InlineData("", "\e[", "MNOPQRSTUVWX", "F1,F2,F3,F4,F5,F6,F7,F8,F9,F10,F11,F12", ConsoleModifiers.None)]
    [InlineData("", "\e[", "YZabcdefghij", "F1,F2,F3,F4,F5,F6,F7,F8,F9,F10,F11,F12", ConsoleModifiers.Shift)]
    [InlineData("", "\e[", "klmnopqrstuv", "F1,F2,F3,F4,F5,F6,F7,F8,F9,F10,F11,F12", ConsoleModifiers.Control)]
    [InlineData("", "\e[", "wxyz@[<\\]^_`{", "F1,F2,F3,F4,F5,F6,F7,F7,F8,F9,F10,F11,F12", ConsoleModifiers.Control | ConsoleModifiers.Shift)]
    public void KeysOfTerminalFamilies(string term, string prefix, string characters, string keys, ConsoleModifiers modifiers)
    {
        using var environment = new TerminalEnvironment(term, []);
        var expected = keys.Split(',').Select(Enum.Parse<ConsoleKey>).ToArray();
        Assert.Equal(expected.Length, characters.Length);
        for (var i = 0; i < characters.Length; i++)
        {
            var key = Assert.Single(this.Decode(prefix + characters[i]));
            Assert.True((expected[i], modifiers) == (key.Key, key.Modifiers), $"'{characters[i]}': {key.Modifiers}+{key.Key}");
        }
    }

    [Theory]
    [InlineData("\e[Z")] // Shift+F2 without the database
    [InlineData("\e[[A")] // F1
    [InlineData("\e[11~")] // F1
    public void TerminalDatabaseTakesPrecedence(string sequence)
    {
        using var environment = new TerminalEnvironment("test", [(TermInfo.WellKnownStrings.KeyDelete, sequence)]);
        var keys = this.Decode(sequence + "x");
        Assert.Equal((ConsoleKey.Delete, ConsoleModifiers.None), (keys[0].Key, keys[0].Modifiers));
        Assert.Equal('x', Assert.Single(keys.Skip(1)).KeyChar);
    }

    [Fact]
    public void TerminalDatabaseIsFoundInTheHomeDirectory()
    {
        using var environment = new TerminalEnvironment("test", [(TermInfo.WellKnownStrings.KeyUp, "\e[M")]);
        Assert.Equal("\e[M", TermInfo.DatabaseFactory.ReadActiveDatabase()?.GetString(TermInfo.WellKnownStrings.KeyUp));

        environment.MoveToHome();
        Assert.Equal("\e[M", TermInfo.DatabaseFactory.ReadActiveDatabase()?.GetString(TermInfo.WellKnownStrings.KeyUp));

        Environment.SetEnvironmentVariable("TERM", "simpleprompt-missing");
        Assert.Null(TermInfo.DatabaseFactory.ReadActiveDatabase());
        Environment.SetEnvironmentVariable("TERM", null);
        Assert.Null(TermInfo.DatabaseFactory.ReadActiveDatabase());
    }

    private List<ConsoleKeyInfo> Decode(string input)
    {
        // A dedicated instance is used so that the worker thread never competes for the buffer.
        var rawConsole = new RawConsole(fixture.Console);
        return rawConsole.DecodeKeys(input);
    }

    /// <summary>
    /// Provides a terminal database to the consoles created by the tests, which run sequentially, and restores the environment.
    /// </summary>
    private sealed class TerminalEnvironment : IDisposable
    {
        private static readonly string[] Names = ["TERM", "TERMINFO", "HOME"];

        private readonly string?[] values = Names.Select(Environment.GetEnvironmentVariable).ToArray();
        private readonly string directory = Path.Combine(Path.GetTempPath(), "SimplePrompt-" + Guid.NewGuid().ToString("N"));

        public TerminalEnvironment(string term, (TermInfo.WellKnownStrings Key, string Value)[] strings)
        {
            Environment.SetEnvironmentVariable("TERM", term);
            if (term.Length > 0)
            {
                var subdirectory = Path.Combine(this.directory, term[..1]);
                Directory.CreateDirectory(subdirectory);
                File.WriteAllBytes(Path.Combine(subdirectory, term), TermInfoTest.BuildTerminfo(strings));
                Environment.SetEnvironmentVariable("TERMINFO", this.directory);
            }
        }

        public void MoveToHome()
        {
            var home = Path.Combine(this.directory, "home");
            Directory.CreateDirectory(Path.Combine(home, ".terminfo"));
            Directory.Move(Path.Combine(this.directory, "t"), Path.Combine(home, ".terminfo", "t"));
            Environment.SetEnvironmentVariable("TERMINFO", null);
            Environment.SetEnvironmentVariable("HOME", home);
        }

        public void Dispose()
        {
            for (var i = 0; i < Names.Length; i++)
            {
                Environment.SetEnvironmentVariable(Names[i], this.values[i]);
            }

            if (Directory.Exists(this.directory))
            {
                Directory.Delete(this.directory, true);
            }
        }
    }
}

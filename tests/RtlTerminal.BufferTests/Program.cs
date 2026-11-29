using RtlTerminal;

var tests = new (string Name, Action Run)[]
{
    ("alternate screen is isolated and restored", AlternateScreenIsIsolated),
    ("styled trailing spaces remain visible", StyledTrailingSpacesRemainVisible),
    ("modern SGR attributes reset independently", SgrAttributesResetIndependently),
    ("colon truecolor is parsed", ColonTrueColorIsParsed),
    ("terminal capability queries receive replies", CapabilityQueriesReceiveReplies),
    ("OpenTUI capability handshake does not leak", OpenTuiHandshakeDoesNotLeak),
    ("modern TUI modes are tracked", ModernTuiModesAreTracked),
    ("emoji grapheme clusters keep terminal width", EmojiClustersKeepWidth),
    ("Persian text remains detectable for Smart RTL", PersianTextRemainsSmartRtl),
    ("Persian question mark counts as strong RTL", PersianQuestionMarkIsStrongRtl),
    ("carriage return is immediate across reads", CarriageReturnIsImmediate),
    ("style changes preserve pending autowrap", StylePreservesWrap),
    ("status redraw clears old characters across reads", StatusRedraw),
    ("wide characters can be erased and overwritten", WideErase),
    ("snapshot rows are reused without hiding edits", SnapshotReuse),
    ("lone surrogates never crash the parser", LoneSurrogateSurvives),
    ("shrinking the grid keeps the cursor row on screen", ShrinkKeepsCursorVisible),
    ("soft-wrapped rows are marked as continuations", SoftWrapIsTracked),
    ("exiting alternate screen releases stuck mouse modes", ExitingAltScreenReleasesStuckMouse),
    ("main-screen mouse tracking survives without alternate screen", MainScreenMouseTrackingIsPreserved)
};

var failures = new List<string>();

foreach (var test in tests)
{
    try
    {
        test.Run();
        Console.WriteLine($"PASS  {test.Name}");
    }
    catch (Exception exception)
    {
        failures.Add($"FAIL  {test.Name}: {exception.Message}");
    }
}

foreach (var failure in failures)
    Console.Error.WriteLine(failure);

return failures.Count == 0 ? 0 : 1;

static void AlternateScreenIsIsolated()
{
    var buffer = new TerminalBuffer(24, 6);
    buffer.Process("shell history\r\nsecond line");

    var alternate = buffer.Process("\x1b[?1049hOpenCode");
    Assert(alternate.Modes.AlternateScreen, "alternate mode was not enabled");
    Assert(alternate.ScrollbackCount == 0, "main scrollback leaked into the TUI");
    Assert(alternate.Lines.Count == 6, "alternate screen did not retain its fixed grid");
    Assert(Text(alternate).Contains("OpenCode"), "alternate content is missing");
    Assert(!Text(alternate).Contains("shell history"), "main screen leaked into alternate content");

    var restored = buffer.Process("\x1b[?1049l");
    Assert(!restored.Modes.AlternateScreen, "alternate mode was not disabled");
    Assert(Text(restored).Contains("shell history"), "main screen was not restored");
}

static void StyledTrailingSpacesRemainVisible()
{
    var buffer = new TerminalBuffer(20, 5);
    var snapshot = buffer.Process("\x1b[48;2;33;35;55m    \x1b[0m");
    var line = snapshot.Lines[0];
    Assert(line.CellLength >= 4, "background cells were trimmed");
    Assert(line.Runs.Any(run =>
        run.Text.Length >= 4 &&
        run.Style.Background == new TerminalColor(33, 35, 55)),
        "background style on blank cells was lost");
}

static void SgrAttributesResetIndependently()
{
    var buffer = new TerminalBuffer(20, 5);
    var snapshot = buffer.Process(
        "\x1b[4;7;9mA\x1b[24;27;29mB");
    var runs = snapshot.Lines[0].Runs;
    var first = runs.Single(run => run.Text == "A").Style;
    var second = runs.Single(run => run.Text.StartsWith('B')).Style;
    Assert(first.Underline && first.Inverse && first.Strikethrough,
        "enabled SGR attributes were not retained");
    Assert(!second.Underline && !second.Inverse && !second.Strikethrough,
        "SGR reset codes leaked into following text");
}

static void ColonTrueColorIsParsed()
{
    var buffer = new TerminalBuffer(20, 5);
    var snapshot = buffer.Process("\x1b[38:2::91:145:255mX");
    var style = snapshot.Lines[0].Runs[0].Style;
    Assert(style.Foreground == new TerminalColor(91, 145, 255),
        "colon-form RGB foreground was parsed incorrectly");
}

static void CapabilityQueriesReceiveReplies()
{
    var buffer = new TerminalBuffer(20, 5);
    var snapshot = buffer.Process("\x1b[6n\x1b[c\x1b]11;?\x07");
    Assert(snapshot.Responses.Any(response => response.EndsWith("R")),
        "cursor-position report is missing");
    Assert(snapshot.Responses.Any(response => response.EndsWith("c")),
        "device-attributes report is missing");
    Assert(snapshot.Responses.Any(response => response.StartsWith("\x1b]11;rgb:")),
        "terminal-background report is missing");
}

static void OpenTuiHandshakeDoesNotLeak()
{
    var buffer = new TerminalBuffer(30, 6);
    var snapshot = buffer.Process(
        "\x1b]10;?\x1b\\" +
        "\x1b]11;?\x1b\\" +
        "\x1b[>0q" +
        "\x1bP+q4d73\x1b\\" +
        "\x1b[?1016$p\x1b[?2027$p\x1b[?2031$p" +
        "\x1b[?1004$p\x1b[?2004$p\x1b[?2026$p" +
        "\x1b[?u" +
        "\x1b]99;i=opentui-notifications:p=?;\x1b\\" +
        "\x1b]1337;Capabilities\x1b\\" +
        "\x1b_Gi=31337,s=1,v=1,a=q,t=d,f=24;AAAA\x1b\\" +
        "\x1b[>4;1mX");
    var visibleText = Text(snapshot);
    var xStyle = snapshot.Lines[0].Runs
        .Single(run => run.Text.Contains('X')).Style;

    Assert(!visibleText.Contains("4d73") &&
        !visibleText.Contains("Gi=31337") &&
        !visibleText.Contains("Capabilities"),
        "a terminal control string leaked into visible output");
    Assert(!xStyle.Bold && !xStyle.Underline,
        "modifyOtherKeys was misread as a graphic rendition");
    Assert(snapshot.Responses.Any(response => response.Contains("RtlTerminal")),
        "XTVERSION response is missing");
    Assert(snapshot.Responses.Any(response => response.Contains("0+r4d73")),
        "XTGETTCAP response is missing");
    Assert(snapshot.Responses.Count(response => response.EndsWith("$y")) == 6,
        "not every OpenTUI mode query received a response");
}

static void ModernTuiModesAreTracked()
{
    var buffer = new TerminalBuffer(20, 5);
    var active = buffer.Process(
        "\x1b[?1h\x1b[?2004h\x1b[?1002h\x1b[?1006h\x1b[?2026h");
    Assert(active.Modes.ApplicationCursorKeys, "application cursor mode is missing");
    Assert(active.Modes.BracketedPaste, "bracketed paste mode is missing");
    Assert(active.Modes.MouseTrackingMode == 1002 && active.Modes.SgrMouse,
        "SGR mouse mode is missing");
    Assert(active.Modes.SynchronizedOutput, "synchronized output mode is missing");

    var inactive = buffer.Process(
        "\x1b[?1l\x1b[?2004l\x1b[?1002l\x1b[?1006l\x1b[?2026l");
    Assert(!inactive.Modes.ApplicationCursorKeys &&
        !inactive.Modes.BracketedPaste &&
        inactive.Modes.MouseTrackingMode == 0 &&
        !inactive.Modes.SgrMouse &&
        !inactive.Modes.SynchronizedOutput,
        "TUI modes did not reset cleanly");
}

static void EmojiClustersKeepWidth()
{
    var buffer = new TerminalBuffer(20, 5);
    var snapshot = buffer.Process("👨‍💻🇮🇷X");
    var line = snapshot.Lines[0];
    Assert(line.CellLength == 6,
        $"emoji clusters plus cursor occupied {line.CellLength} cells instead of 6");
    Assert(string.Concat(line.Runs.Select(run => run.Text)) == "👨‍💻🇮🇷X ",
        "emoji cluster text was split or lost");
}

static void PersianTextRemainsSmartRtl()
{
    var buffer = new TerminalBuffer(40, 5);
    var snapshot = buffer.Process("status: سلام دنیا 123");
    var line = snapshot.Lines[0];
    Assert(SmartRtl.IsRightToLeft(line), "Persian content was not detected");
    Assert(SmartRtl.ShouldRightAlign(
            line,
            smartRtlEnabled: true,
            preserveTerminalGrid: false),
        "normal terminal output no longer uses full Smart RTL alignment");
    Assert(!SmartRtl.ShouldRightAlign(
            line,
            smartRtlEnabled: true,
            preserveTerminalGrid: true),
        "full-screen TUI grid would be moved by Smart RTL");
    var text = string.Concat(line.Runs.Select(run => run.Text));
    var spans = SmartRtl.GetDirectionalSpans(text, true);
    Assert(spans.Any(span => span.IsRightToLeft) &&
        spans.Any(span => !span.IsRightToLeft),
        "mixed Persian/Latin direction spans were not preserved");
}

static void PersianQuestionMarkIsStrongRtl()
{
    // U+061F is OtherPunctuation, not a letter, but it has bidi class AL:
    // a line holding only "؟" must count as RTL, or the mark renders
    // mirrored as the Latin "?".
    var buffer = new TerminalBuffer(40, 5);
    var snapshot = buffer.Process("> ؟؟؟");
    var line = snapshot.Lines[0];
    Assert(SmartRtl.IsRightToLeft(line), "a line of only Persian question marks was not detected as RTL");
    var text = string.Concat(line.Runs.Select(run => run.Text));
    var spans = SmartRtl.GetDirectionalSpans(text, false);
    Assert(spans.Any(span => span.IsRightToLeft && span.Length >= 3),
        "Persian question marks were not given a right-to-left span");
}

static void CarriageReturnIsImmediate()
{
    var buffer = new TerminalBuffer(30, 6);
    var snapshot = buffer.Process("Working\r");
    Assert(snapshot.CursorColumn == 0, "CR left the snapshot cursor at the old column");
    Assert(Text(buffer.Process("\x1b[KDone")).TrimEnd() == "Done", "CR + erase left old text");
}

static void StylePreservesWrap()
{
    var buffer = new TerminalBuffer(10, 6);
    var snapshot = buffer.Process("1234567890\x1b[31mW");
    Assert(string.Concat(snapshot.Lines[0].Runs.Select(run => run.Text)) == "1234567890",
        "SGR cancelled pending wrap and overwrote the last column");
    Assert(snapshot.CursorRow == 1 && snapshot.CursorColumn == 1, "cursor did not wrap");
}

static void StatusRedraw()
{
    const string stream = "Working (0s - esc to interrupt)\r\nold footer" +
        "\x1b[1A\r\x1b[2KWorking 3\x1b[1B\r\x1b[2Knew footer";
    var expected = new TerminalBuffer(40, 6).Process(stream);
    for (var split = 0; split <= stream.Length; split++)
    {
        var buffer = new TerminalBuffer(40, 6);
        buffer.Process(stream[..split]);
        var actual = buffer.Process(stream[split..]);
        Assert(Text(actual) == Text(expected), $"read boundary {split} changed redraw");
    }
    Assert(Text(expected).TrimEnd() == "Working 3\nnew footer", "old status or footer survived redraw");
    var shortUpdate = new TerminalBuffer(30, 6);
    shortUpdate.Process("WWorking\r\x1b[P");
    Assert(Text(shortUpdate.CaptureSnapshot()).TrimEnd() == "Working", "DCH left duplicate W");
}

static void WideErase()
{
    var buffer = new TerminalBuffer(30, 6);
    buffer.Process("👨‍💻Working\r\x1b[2X");
    Assert(Text(buffer.CaptureSnapshot()).TrimEnd() == "  Working", "wide glyph was not erased");
    Assert(Text(buffer.Process("\rOK\x1b[K")).TrimEnd() == "OK", "wide redraw left stale text");
}

static void SnapshotReuse()
{
    var buffer = new TerminalBuffer(40, 8);
    var first = buffer.Process("\x1b[?1049hسلام English\r\nunchanged\x1b[1;1H");
    var second = buffer.Process("\x1b[0m");
    Assert(first.Lines.Zip(second.Lines).All(pair => ReferenceEquals(pair.First, pair.Second)), "unchanged rows were allocated again");
    var edited = buffer.Process("\x1b[1;1H\x1b[31mX");
    Assert(!ReferenceEquals(second.Lines[0], edited.Lines[0]), "cell edit did not invalidate snapshot");
    Assert(ReferenceEquals(second.Lines[1], edited.Lines[1]), "unrelated row was rebuilt");
    var erased = buffer.Process("\x1b[1;1H\x1b[2K");
    Assert(!Text(erased).Contains("سلام"), "erased text survived cache");
    buffer.Resize(60, 10);
    var resized = buffer.Process("\x1b[1;1Hnew");
    Assert(Text(resized).StartsWith("new"), "resize reused stale cells");
    var restored = buffer.Process("\x1b[?1049l");
    Assert(!Text(restored).Contains("unchanged"), "alternate screen cache leaked into main screen");
}

static void LoneSurrogateSurvives()
{
    var buffer = new TerminalBuffer(20, 5);

    // A half pair must never throw: the exception used to escape the read loop
    // and leave the whole tab frozen with no output and no echo.
    buffer.Process("\ud83d");            // high surrogate is held back ...
    buffer.Process("\x1b[1m");           // ... and swallowed by an escape ...
    var lone = buffer.Process("\ude00"); // ... leaving a lone low surrogate.
    Assert(lone.Lines.Count > 0, "lone low surrogate produced no output");
    Assert(Text(lone).Contains('\ufffd'), "lone surrogate was not replaced with U+FFFD");

    var broken = new TerminalBuffer(20, 5);
    var brokenSnapshot = broken.Process("\ud83d\x1b[1mX");
    Assert(Text(brokenSnapshot).Contains('\ufffd'), "broken pair was not replaced");
    Assert(Text(brokenSnapshot).Contains('X'), "text after the broken pair was lost");

    // A complete pair still renders as one glyph.
    var emoji = new TerminalBuffer(20, 5).Process("\ud83d\ude00");
    Assert(Text(emoji).Contains("\ud83d\ude00"), "valid emoji pair was damaged");
}

static void ShrinkKeepsCursorVisible()
{
    var buffer = new TerminalBuffer(40, 12);
    for (var line = 1; line <= 12; line++)
        buffer.Process($"line{line:00}\r\n");
    buffer.Process("PROMPT> ");

    var shrunk = buffer.Resize(40, 6);

    Assert(shrunk.CursorRow == shrunk.Lines.Count - 1,
        $"cursor row {shrunk.CursorRow} is not on the last screen row of {shrunk.Lines.Count - 1}");
    Assert(Text(shrunk).Contains("PROMPT>"), "the prompt was cut off by the resize");
    Assert(Text(shrunk).Contains("line12"), "the bottom of the screen was not kept");
    Assert(shrunk.ScrollbackCount > 0, "rows dropped by the shrink were not kept as history");
}

static void SoftWrapIsTracked()
{
    var buffer = new TerminalBuffer(10, 5);
    var wrapped = buffer.Process("0123456789AB");

    Assert(wrapped.Lines.Count > 1, "wrap did not create a second row");
    Assert(!wrapped.Lines[0].WrappedFromPrevious, "first row must not be a continuation");
    Assert(wrapped.Lines[1].WrappedFromPrevious, "continuation row was not flagged");

    // The flag has to move with the row when the screen scrolls.
    var scrolled = buffer.Process("\r\n\r\n\r\n\r\n");
    Assert(scrolled.ScrollbackCount > 0, "no history was produced");
    Assert(!scrolled.Lines[0].WrappedFromPrevious, "history row lost its wrap state");
    Assert(scrolled.Lines[1].WrappedFromPrevious, "continuation row lost its wrap state after scrolling");
}

static string Text(TerminalSnapshot snapshot) => string.Join(
    "\n",
    snapshot.Lines.Select(line => string.Concat(line.Runs.Select(run => run.Text))));

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static void ExitingAltScreenReleasesStuckMouse()
{
    var buffer = new TerminalBuffer(20, 5);
    buffer.Process("PS> ");

    // opencode/OpenTUI startup: alternate screen + every mouse mode + SGR.
    buffer.Process("\x1b[?1049h\x1b[?1000h\x1b[?1002h\x1b[?1003h\x1b[?1006h");

    // Its real teardown restores modifyOtherKeys, paste, cursor and the main
    // screen but never sends ?1000l/?1002l/?1003l/?1006l.
    var restored = buffer.Process("\x1b[>4;0m\x1b[?2004l\x1b[?25h\x1b[?1049l");
    Assert(!restored.Modes.AlternateScreen, "alternate screen was not left");
    Assert(restored.Modes.MouseTrackingMode == 0,
        "mouse tracking leaked into the shell after the TUI exited");
    Assert(!restored.Modes.SgrMouse,
        "SGR mouse encoding leaked into the shell after the TUI exited");

    // The same defense applies to the 47/1047 forms of the mode.
    buffer.Process("\x1b[?1047h\x1b[?1002h\x1b[?1006h");
    var via47 = buffer.Process("\x1b[?47l");
    Assert(!via47.Modes.AlternateScreen && via47.Modes.MouseTrackingMode == 0,
        "leaving via DECSET 47 did not release mouse tracking");
}

static void MainScreenMouseTrackingIsPreserved()
{
    var buffer = new TerminalBuffer(20, 5);
    var tracked = buffer.Process("\x1b[?1000h\x1b[?1006h");
    Assert(tracked.Modes.MouseTrackingMode == 1000 && tracked.Modes.SgrMouse,
        "main-screen mouse tracking was not recorded");

    // Only the alternate-screen exit resets the mouse; a program that tracks
    // the mouse in the main screen (tmux style) must keep its modes.
    var still = buffer.Process("plain output\r\nmore output");
    Assert(still.Modes.MouseTrackingMode == 1000 && still.Modes.SgrMouse,
        "main-screen mouse tracking must not be reset by ordinary output");
}

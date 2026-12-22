using PhoneDeck.Core;
using Xunit;

namespace PhoneDeck.Core.Tests;

public sealed class PasteTests
{
    private const int LeftControl = 0xA2, LeftAlt = 0xA4, V = 0x56, A = 0x41;

    private static string Describe(PastePlan plan) =>
        string.Join(' ', plan.Taps.Select(t => $"{(int)t.Modifiers:X}:{t.Usage:X2}"));

    // The plan

    [Fact]
    public void Letters_digits_and_symbols_become_key_presses() =>
        Assert.Equal("2:0B 0:0C 0:1E 2:1E", Describe(PasteText.Plan("Hi1!")));

    [Fact]
    public void Caps_lock_on_the_phone_swaps_shift_for_letters_only() =>
        Assert.Equal("0:0B 2:0C 0:1E 2:1E", Describe(PasteText.Plan("Hi1!", capsLockOn: true)));

    [Theory]
    [InlineData("a\r\nb")]
    [InlineData("a\nb\r\n")]
    [InlineData("a\rb\n\n")]
    public void Line_breaks_are_shift_enter_and_the_last_one_is_dropped(string text) =>
        Assert.Equal("0:04 2:28 0:05", Describe(PasteText.Plan(text)));

    [Fact]
    public void Typographic_characters_become_plain_ones()
    {
        var plan = PasteText.Plan("\u201Cit\u2019s\u201D \u2013\u00A0ok\u2026\u200B");
        Assert.Equal(0, plan.Skipped);
        Assert.Equal(Describe(PasteText.Plan("\"it's\" - ok...")), Describe(plan));
    }

    [Fact]
    public void A_tab_is_spaces_so_it_cannot_leave_the_field() =>
        Assert.Equal("0:2C 0:2C 0:2C 0:2C", Describe(PasteText.Plan("\t")));

    [Fact]
    public void Characters_without_a_key_are_left_out_and_counted_once_each()
    {
        var plan = PasteText.Plan("a\u00E9\U0001F600\u0001b");
        Assert.Equal("0:04 0:05", Describe(plan));
        Assert.Equal(3, plan.Skipped);
    }

    // Typing

    private sealed class Sent
    {
        public readonly List<string> Reports = [];
        public void Add(KeyModifiers modifiers, byte[] usages) => Reports.Add(usages.Length == 0 ? "up" : $"{usages[0]:X2}");
    }

    [Fact]
    public async Task Every_key_is_released_before_the_next_so_doubled_letters_arrive()
    {
        var sent = new Sent();
        var typer = new KeyTyper(sent.Add, (_, _) => Task.CompletedTask);
        Assert.True(await typer.TypeAsync(typer.Begin(), PasteText.Plan("aab").Taps, 1, 1));
        Assert.Equal(["04", "up", "04", "up", "05", "up"], sent.Reports);
    }

    [Fact]
    public async Task Stopping_with_a_key_down_releases_it_and_types_nothing_more()
    {
        var sent = new Sent();
        var typer = new KeyTyper(sent.Add, (_, token) => Task.Delay(Timeout.Infinite, token));
        var typing = typer.TypeAsync(typer.Begin(), PasteText.Plan("ab").Taps, 1, 1);
        typer.Cancel();
        Assert.False(await typing);
        Assert.Equal(["04", "up"], sent.Reports);
        typer.Cancel();
        Assert.Equal(2, sent.Reports.Count);
    }

    [Fact]
    public async Task Stopping_before_the_clipboard_is_read_types_nothing()
    {
        var sent = new Sent();
        var typer = new KeyTyper(sent.Add, (_, _) => Task.CompletedTask);
        var run = typer.Begin();
        typer.Cancel();
        Assert.False(await typer.TypeAsync(run, PasteText.Plan("ab").Taps, 1, 1));
        Assert.Empty(sent.Reports);
    }

    [Theory]
    [InlineData(null, "Nothing to paste")]
    [InlineData("a\u00E9", "Pasted without 1 character ")]
    public async Task Paste_says_what_it_could_not_do(string? clipboard, string expected)
    {
        var notes = new List<string>();
        var log = new List<string>();
        var typer = new KeyTyper(new Sent().Add, (_, _) => Task.CompletedTask);
        await CaptureSession.PasteAsync(new(PasteText.Shortcut, () => Task.FromResult(clipboard), notes.Add),
            typer, typer.Begin(), () => false, 15, log.Add);
        Assert.StartsWith(expected, Assert.Single(notes));
    }

    [Fact]
    public async Task Paste_refuses_a_very_long_text_and_never_logs_text()
    {
        var sent = new Sent();
        var notes = new List<string>();
        var log = new List<string>();
        var typer = new KeyTyper(sent.Add, (_, _) => Task.CompletedTask);
        Task Paste(string text) => CaptureSession.PasteAsync(
            new(PasteText.Shortcut, () => Task.FromResult<string?>(text), notes.Add), typer, typer.Begin(), () => false, 15, log.Add);

        await Paste(new string('a', PasteText.MaxLength + 1));
        Assert.Empty(sent.Reports);
        Assert.StartsWith("Too long", Assert.Single(notes));

        await Paste("secretword");
        Assert.DoesNotContain(log, line => line.Contains("secretword"));
    }

    // The shortcut in the keyboard hook

    private static (InputCapture Capture, List<string> Events) Hook()
    {
        var capture = new InputCapture();
        capture.SetPasteHotkey(PasteText.Shortcut);
        capture.SetReturnKeys(ctrlAltTap: true, copilotKey: true);
        var events = new List<string>();
        capture.PasteRequested += () => events.Add("paste");
        capture.StopRequested += () => events.Add("stop");
        capture.KeyboardReport += (modifiers, usages) => events.Add($"{(int)modifiers:X}/{string.Join(',', usages)}");
        return (capture, events);
    }

    [Fact]
    public void Paste_waits_until_the_shortcut_is_let_go_and_keeps_its_key_from_the_phone()
    {
        var (capture, events) = Hook();
        using var _ = capture;
        capture.HandleKeyboardEvent(LeftControl, true);
        capture.HandleKeyboardEvent(LeftAlt, true);
        Assert.True(capture.HandleKeyboardEvent(V, true));
        capture.HandleKeyboardEvent(LeftControl, false);
        Assert.True(capture.HandleKeyboardEvent(V, true)); // still repeating with only Alt held
        capture.HandleKeyboardEvent(LeftAlt, false);
        Assert.DoesNotContain("paste", events);
        capture.HandleKeyboardEvent(V, false);

        Assert.Equal("0/", events[^2]);
        Assert.Equal("paste", events[^1]);
        Assert.DoesNotContain("stop", events);
        Assert.DoesNotContain(events, e => e.EndsWith("/25")); // V
    }

    [Fact]
    public void Another_key_calls_the_paste_off()
    {
        var (capture, events) = Hook();
        using var _ = capture;
        foreach (var key in new[] { LeftControl, LeftAlt, V, A }) capture.HandleKeyboardEvent(key, true);
        foreach (var key in new[] { LeftControl, LeftAlt, V, A }) capture.HandleKeyboardEvent(key, false);
        Assert.DoesNotContain("paste", events);
    }

    [Fact]
    public void On_this_pc_the_shortcut_belongs_to_windows()
    {
        var (capture, events) = Hook();
        using var _ = capture;
        capture.SetPassThrough(true);
        foreach (var key in new[] { LeftControl, LeftAlt, V }) Assert.False(capture.HandleKeyboardEvent(key, true));
        foreach (var key in new[] { LeftControl, LeftAlt, V }) Assert.False(capture.HandleKeyboardEvent(key, false));
        Assert.Empty(events);
    }

    // The mouse's back button

    [Theory]
    [InlineData(1, true, true, false, 1)]
    [InlineData(1, false, true, false, 0)] // the release
    [InlineData(2, true, true, false, 0)]  // the forward button
    [InlineData(1, true, false, false, 0)] // switched off
    [InlineData(1, true, true, true, 0)]   // on this PC
    public void Only_a_press_of_the_back_button_goes_back(int button, bool isDown, bool enabled, bool local, int expected)
    {
        using var capture = new InputCapture();
        capture.SetSideButtonIsBack(enabled);
        capture.SetPassThrough(local);
        var backs = 0;
        capture.BackRequested += () => backs++;
        capture.HandleSideButton(button, isDown);
        Assert.Equal(expected, backs);
    }

    [Fact]
    public void Keys_and_buttons_announce_themselves_before_their_report()
    {
        using var capture = new InputCapture();
        var events = new List<string>();
        capture.Pressed += () => events.Add("pressed");
        capture.KeyboardReport += (_, _) => events.Add("key");
        capture.MouseReport += (_, _, _, _) => events.Add("mouse");
        capture.HandleKeyboardEvent(A, true);
        capture.HandleKeyboardEvent(A, false);
        capture.HandleMouseButtonEvent(MouseButtons.Left, true);
        capture.HandleMouseButtonEvent(MouseButtons.Left, false);
        Assert.Equal(["pressed", "key", "key", "pressed", "mouse", "mouse"], events);
    }

    [Fact]
    public void Details_lists_the_two_only_when_they_are_on()
    {
        var on = ShortcutList.Build("Ctrl+Alt+Q", true, true, true, true, true, false, paste: true, sideButtonBack: true);
        Assert.Contains(on, s => s.Keys == "Ctrl+Alt+V");
        Assert.Contains(on, s => s.Keys == "Mouse back button");
        Assert.DoesNotContain(ShortcutList.Build("Ctrl+Alt+Q", true, true, true, true, true), s => s.Keys is "Ctrl+Alt+V" or "Mouse back button");
    }
}

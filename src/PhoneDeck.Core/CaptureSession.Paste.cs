namespace PhoneDeck.Core;

/// <summary>Typing this PC's clipboard on the phone.</summary>
/// <param name="ReadText">This PC's clipboard text, or null when it holds none.</param>
/// <param name="Note">Shows the user a short note.</param>
public sealed record PasteOptions(Hotkey Hotkey, Func<Task<string?>> ReadText, Action<string> Note);

public static partial class CaptureSession
{
    /// <summary>A paste that takes longer than this says so when it starts.</summary>
    private const int LongPasteMs = 2000;

    /// <summary>Types the clipboard. The log gets counts only, never the text.</summary>
    internal static async Task PasteAsync(PasteOptions paste, KeyTyper typer, KeyTyper.Run run,
        Func<bool> capsLockOn, int stepMs, Action<string> log)
    {
        try
        {
            var text = await paste.ReadText();
            if (string.IsNullOrEmpty(text))
            {
                paste.Note("Nothing to paste: this PC's clipboard has no text");
                return;
            }
            if (text.Length > PasteText.MaxLength)
            {
                paste.Note($"Too long to paste: {text.Length:N0} characters, and the limit is {PasteText.MaxLength:N0}");
                return;
            }

            var plan = PasteText.Plan(text, capsLockOn());
            if (plan.Taps.Count * 2 * stepMs > LongPasteMs)
                paste.Note($"Typing {plan.Taps.Count:N0} characters on the phone  ·  any key or click stops it");
            var finished = await typer.TypeAsync(run, plan.Taps, stepMs, stepMs);
            log($"  [paste] {(finished ? "typed" : "stopped while typing")} {plan.Taps.Count} characters, {plan.Skipped} without a key");
            if (finished && plan.Skipped > 0)
                paste.Note($"Pasted without {plan.Skipped:N0} character{(plan.Skipped == 1 ? "" : "s")} a keyboard can't type");
        }
        catch (Exception ex)
        {
            log($"  [paste] failed: {ex.Message}");
            paste.Note("Couldn't read this PC's clipboard; try again");
        }
    }
}

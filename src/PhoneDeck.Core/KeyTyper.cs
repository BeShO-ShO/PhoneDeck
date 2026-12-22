namespace PhoneDeck.Core;

/// <summary>
/// Presses keys one after another at a steady pace, one run at a time. A run can be stopped at
/// any moment from another thread and never leaves its key held.
/// </summary>
public sealed class KeyTyper(Action<KeyModifiers, byte[]> send, Func<int, CancellationToken, Task>? delay = null)
{
    public sealed class Run
    {
        internal readonly CancellationTokenSource Stop = new();
    }

    private readonly Func<int, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private readonly object _lock = new();
    private Run? _current;
    private bool _down;

    /// <summary>
    /// Stops any run and starts a new one. Taken before the keys are known (the clipboard still
    /// has to be read), so that a <see cref="Cancel"/> in between counts as well.
    /// </summary>
    public Run Begin()
    {
        Cancel();
        var run = new Run();
        lock (_lock) _current = run;
        return run;
    }

    /// <returns>False when the run was stopped before the last key.</returns>
    public async Task<bool> TypeAsync(Run run, IReadOnlyList<KeyTap> taps, int holdMs, int gapMs)
    {
        try
        {
            foreach (var tap in taps)
            {
                if (!Send(run, tap)) return false;
                await _delay(holdMs, run.Stop.Token).ConfigureAwait(false);
                if (!Send(run, null)) return false;
                await _delay(gapMs, run.Stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { return false; }

        lock (_lock)
        {
            if (_current != run) return false;
            _current = null;
            return true;
        }
    }

    /// <summary>Stops the run, letting go of its key first if one is down.</summary>
    public void Cancel()
    {
        Run? run;
        lock (_lock)
        {
            run = _current;
            _current = null;
            if (_down) send(KeyModifiers.None, []);
            _down = false;
        }
        run?.Stop.Cancel();
    }

    // Under the lock, so nothing of a stopped run can follow the keys that stopped it.
    private bool Send(Run run, KeyTap? tap)
    {
        lock (_lock)
        {
            if (_current != run) return false;
            if (tap is { } key) send(key.Modifiers, [key.Usage]);
            else send(KeyModifiers.None, []);
            _down = tap is not null;
            return true;
        }
    }
}

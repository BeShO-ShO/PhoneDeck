using PhoneDeck.Core;
using PhoneDeck.Linux.Input;

namespace PhoneDeck.Linux;

/// <summary>The phone's side of a report: which HID input it belongs to.</summary>
public enum ReportKind { Keyboard, Mouse, Touch, Pen }

/// <summary>
/// Sends reports to the phone, at most one burst per interval: sending faster than the link drains
/// makes the pointer trail behind the hand. Pointer, finger and pen motion is coalesced while it
/// waits; key, button, finger and pen-tip changes are never dropped or reordered.
/// </summary>
public sealed class ReportPump : IReportSink, IAsyncDisposable
{
    private const int HeldFingerResendMs = 50; // the phone lifts a finger it hasn't heard of for 100 ms

    private readonly CaptureSession.ReportQueue _queue = new();
    private readonly LinkedList<TouchPoint[]> _touch = [];
    private readonly LinkedList<(PenFlags Flags, int X, int Y, int Pressure)> _pen = [];
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Action<ReportKind, byte[]> _send;
    private readonly Func<bool> _ready;
    private readonly Timer _resend;
    private readonly Task _loop;
    private TouchPoint[] _fingers = [];
    private long _sent;

    public int IntervalMs { get; set; } = 15;
    public long Sent => Interlocked.Read(ref _sent);
    public bool PhoneReady => _ready();

    public ReportPump(Action<ReportKind, byte[]> send, Func<bool> ready)
    {
        _send = send;
        _ready = ready;
        _queue.SetEvenPacing(true);
        _resend = new Timer(_ => ResendFingers());
        _loop = Task.Run(RunAsync);
    }

    public void Keyboard(KeyModifiers modifiers, byte[] usages)
    {
        _queue.EnqueueKeyboard(modifiers, usages);
        Wake();
    }

    public void Mouse(MouseButtons buttons, int dx, int dy, int wheel)
    {
        _queue.EnqueueMouse(buttons, dx, dy, wheel);
        Wake();
    }

    /// <summary>Press and release of each key, in order.</summary>
    public void Tap(IEnumerable<KeyTap> taps)
    {
        foreach (var tap in taps)
        {
            // The modifier goes first and last, as fingers do it; some shortcuts need that.
            if (tap.Modifiers != KeyModifiers.None) _queue.EnqueueKeyboard(tap.Modifiers, []);
            _queue.EnqueueKeyboard(tap.Modifiers, [tap.Usage]);
            if (tap.Modifiers != KeyModifiers.None) _queue.EnqueueKeyboard(tap.Modifiers, []);
            _queue.EnqueueKeyboard(KeyModifiers.None, []);
        }
        Wake();
    }

    /// <summary>One frame: every finger down, plus any lifting now.</summary>
    public void Touch(TouchPoint[] frame)
    {
        if (frame.Length == 0) return;
        lock (_gate)
        {
            // A waiting frame that only moved the same fingers is out of date.
            if (_touch.Last is { } last && SameFingersDown(last.Value, frame)) last.Value = frame;
            else _touch.AddLast(frame);
            _fingers = frame.Where(finger => finger.Down).ToArray();
            _resend.Change(_fingers.Length > 0 ? HeldFingerResendMs : Timeout.Infinite, Timeout.Infinite);
        }
        Wake();
    }

    public void Pen(PenFlags flags, int x, int y, int pressure)
    {
        lock (_gate)
        {
            if (_pen.Last is { } last && last.Value.Flags == flags) last.Value = (flags, x, y, pressure);
            else _pen.AddLast((flags, x, y, pressure));
        }
        Wake();
    }

    internal static bool SameFingersDown(TouchPoint[] a, TouchPoint[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
            if (!a[i].Down || !b[i].Down || a[i].ContactId != b[i].ContactId) return false;
        return true;
    }

    private void ResendFingers()
    {
        lock (_gate)
        {
            if (_fingers.Length == 0) return;
            if (_touch.Count == 0) _touch.AddLast(_fingers);
            _resend.Change(HeldFingerResendMs, Timeout.Infinite);
        }
        Wake();
    }

    /// <summary>Drops everything waiting: the phone it was meant for has gone.</summary>
    public void Clear()
    {
        _queue.SetEvenPacing(false); // hands over motion that isn't due yet, so it is dropped too
        while (_queue.TryDequeue(out _) || _queue.TryTakeMouseReport(out _)) { }
        _queue.SetEvenPacing(true);
        lock (_gate)
        {
            _touch.Clear();
            _pen.Clear();
            _fingers = [];
            _resend.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private void Wake()
    {
        try { _signal.Release(); }
        catch (Exception ex) when (ex is SemaphoreFullException or ObjectDisposedException) { }
    }

    private List<(ReportKind, byte[])>? Next()
    {
        if (_queue.TryDequeue(out var ordered)) return [Convert(ordered)];
        lock (_gate)
        {
            // All fingers of a frame go out together: the phone waits for the whole frame.
            if (_touch.First is { } frame)
            {
                _touch.RemoveFirst();
                return HidReports.TouchFrame(frame.Value).ConvertAll(report => (ReportKind.Touch, report));
            }
            if (_pen.First is { } pen)
            {
                _pen.RemoveFirst();
                return [(ReportKind.Pen, HidReports.Pen(pen.Value.Flags, pen.Value.X, pen.Value.Y, pen.Value.Pressure))];
            }
        }
        return _queue.TryTakeMouseReport(out var mouse) ? [Convert(mouse)] : null;
    }

    private static (ReportKind, byte[]) Convert(CaptureSession.InputReport report) =>
        report.Kind == CaptureSession.Queued.MouseReport
            ? (ReportKind.Mouse, HidReports.Mouse(report.Buttons, report.Dx, report.Dy, report.Wheel))
            : (ReportKind.Keyboard, HidReports.Keyboard(report.Modifiers, report.Usages ?? []));

    private void SendAll(List<(ReportKind Kind, byte[] Report)> burst)
    {
        foreach (var (kind, report) in burst)
        {
            // Never the end of the pump: with it would go every later key release.
            try
            {
                _send(kind, report);
                Interlocked.Increment(ref _sent);
            }
            catch (Exception ex) { Console.Error.WriteLine($"[pump] could not send a {kind} report: {ex.Message}"); }
        }
    }

    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                await _signal.WaitAsync(_stop.Token);
                while (true)
                {
                    if (Next() is { } burst)
                    {
                        SendAll(burst);
                        await Task.Delay(IntervalMs, _stop.Token);
                    }
                    // Evenly paced motion can be queued but not due yet.
                    else if (_queue.HasMouseReport) await Task.Delay(2, _stop.Token);
                    else break;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Stops pacing and sends what is left, so every release reaches the phone.</summary>
    public async ValueTask DisposeAsync()
    {
        await _resend.DisposeAsync();
        _stop.Cancel();
        await _loop;
        while (Next() is { } burst)
            SendAll(burst);
        if (_fingers.Length > 0)
            SendAll(HidReports.TouchFrame(_fingers.Select(finger => finger with { Down = false }).ToArray())
                .ConvertAll(report => (ReportKind.Touch, report)));
    }
}

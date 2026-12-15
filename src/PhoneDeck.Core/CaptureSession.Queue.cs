using System.Collections.Concurrent;
using System.Diagnostics;

namespace PhoneDeck.Core;

/// <summary>The parts of a capture session that need no Windows API: the report queue and the
/// guarded shutdown step. The Linux service uses them too.</summary>
public static partial class CaptureSession
{
    internal enum Queued { Report, MouseReport, SwitchHost, GoLocal }

    internal readonly record struct InputReport(Queued Kind,
        KeyModifiers Modifiers = KeyModifiers.None, byte[]? Usages = null,
        MouseButtons Buttons = MouseButtons.None, int Dx = 0, int Dy = 0, int Wheel = 0);

    /// <summary>
    /// Two ways to batch pointer motion between reports. Coalescing (the original) sums whatever
    /// arrived. Even pacing passes motion through <see cref="PointerResampler"/> so every report
    /// carries an equal share of a steady movement, and never merges a button change: the motion
    /// before a click is flushed first, so the click lands where the pointer was.
    /// </summary>
    internal sealed class ReportQueue(Func<double>? clockMs = null)
    {
        private static readonly double TicksPerMs = Stopwatch.Frequency / 1000.0;
        private readonly Func<double> _clockMs = clockMs ?? (() => Stopwatch.GetTimestamp() / TicksPerMs);
        private readonly ConcurrentQueue<InputReport> _ordered = new();
        private readonly object _mouseLock = new();
        private InputReport? _pendingMouse;

        private readonly PointerResampler _resampler = new();
        private bool _even;
        private MouseButtons _buttons;
        private int _evenWheel;

        public bool HasMouseReport
        {
            get
            {
                lock (_mouseLock)
                    return _pendingMouse.HasValue || _resampler.HasPending || _evenWheel != 0;
            }
        }

        /// <summary>Switches batching; motion already queued is handed over, never dropped.</summary>
        public void SetEvenPacing(bool on)
        {
            lock (_mouseLock)
            {
                if (on == _even) return;
                if (on)
                {
                    if (_pendingMouse is { } mouse) _ordered.Enqueue(mouse);
                    _pendingMouse = null;
                }
                else
                {
                    FlushEven();
                }
                _even = on;
            }
        }

        public void EnqueueKeyboard(KeyModifiers modifiers, byte[] usages) =>
            _ordered.Enqueue(new(Queued.Report, modifiers, usages));

        public void EnqueueMouse(MouseButtons buttons, int dx, int dy, int wheel)
        {
            lock (_mouseLock)
            {
                if (!_even)
                {
                    var pending = _pendingMouse.GetValueOrDefault();
                    _pendingMouse = new(Queued.MouseReport, Buttons: buttons,
                        Dx: pending.Dx + dx, Dy: pending.Dy + dy, Wheel: pending.Wheel + wheel);
                    _buttons = buttons;
                    return;
                }

                if (buttons != _buttons)
                {
                    FlushEven();
                    _ordered.Enqueue(new(Queued.MouseReport, Buttons: buttons, Dx: dx, Dy: dy, Wheel: wheel));
                    _buttons = buttons;
                    return;
                }

                if (dx != 0 || dy != 0) _resampler.Add(_clockMs(), dx, dy);
                _evenWheel += wheel;
            }
        }

        public void EnqueueTargetChange(Queued kind)
        {
            lock (_mouseLock)
            {
                if (_pendingMouse is { } mouse)
                {
                    _ordered.Enqueue(mouse);
                    _pendingMouse = null;
                }
                FlushEven();
                _ordered.Enqueue(new(kind));
            }
        }

        public bool TryDequeue(out InputReport report) => _ordered.TryDequeue(out report);

        /// <summary>
        /// False when nothing is due. With even pacing that can happen while motion is still
        /// pending (<see cref="HasMouseReport"/> stays true), so the caller looks again shortly.
        /// </summary>
        public bool TryTakeMouseReport(out InputReport report)
        {
            lock (_mouseLock)
            {
                report = default;
                if (!_ordered.IsEmpty) return false;

                if (!_even)
                {
                    report = _pendingMouse.GetValueOrDefault();
                    var available = _pendingMouse.HasValue;
                    _pendingMouse = null;
                    return available;
                }

                var (dx, dy) = _resampler.Take(_clockMs());
                var wheel = _evenWheel;
                _evenWheel = 0;
                if (dx == 0 && dy == 0 && wheel == 0) return false;
                report = new(Queued.MouseReport, Buttons: _buttons, Dx: dx, Dy: dy, Wheel: wheel);
                return true;
            }
        }

        // Caller holds _mouseLock.
        private void FlushEven()
        {
            var (dx, dy) = _resampler.Flush();
            if (dx == 0 && dy == 0 && _evenWheel == 0) return;
            _ordered.Enqueue(new(Queued.MouseReport, Buttons: _buttons, Dx: dx, Dy: dy, Wheel: _evenWheel));
            _evenWheel = 0;
        }
    }

    /// <summary>
    /// Runs one shutdown step without letting it block or abort the steps after it: a notification
    /// to a host that just vanished can hang, and key release still has to be attempted.
    /// </summary>
    internal static async Task<bool> CompletesWithinAsync(
        Func<Task> step, TimeSpan timeout, Action<string> log, string name)
    {
        try
        {
            await step().WaitAsync(timeout);
            return true;
        }
        catch (TimeoutException)
        {
            log($"  [stop] {name} timed out");
            return false;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
        catch (Exception ex)
        {
            log($"  [stop] {name} failed: {ex.Message}");
            return false;
        }
    }
}

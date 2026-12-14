using PhoneDeck.Core;

namespace PhoneDeck.Linux.Input;

/// <summary>
/// Turns an absolute touchpad into mouse motion, two-finger scrolling and taps. While PhoneDeck
/// holds the touchpad GNOME's libinput no longer sees it, so this does a small part of its job.
/// </summary>
public sealed class TouchpadTranslator(int resolutionX, int resolutionY)
{
    private const double ScrollMm = 2.5, TapMs = 180, TapMm = 1.5;

    // Units per mm; 10 is a guess for pads that don't say.
    private readonly double _resolutionX = resolutionX > 0 ? resolutionX : 10;
    private readonly double _resolutionY = resolutionY > 0 ? resolutionY : 10;

    private int? _x, _y;
    private (int X, int Y)? _last;
    private double _carryX, _carryY, _scrollCarry, _movedMm;
    private double? _downAt;
    private int _fingers, _mostFingers;

    public double CountsPerMm { get; set; } = 6;
    public bool NaturalScroll { get; set; } = true;
    public bool TapToClick { get; set; } = true;
    public int Fingers => _fingers;

    public void Position(int? x, int? y)
    {
        _x = x ?? _x;
        _y = y ?? _y;
    }

    public void SetFingers(int count)
    {
        if (count == _fingers) return;
        // A finger landing or lifting moves the reported point; that jump is not motion.
        _last = null;
        _scrollCarry = 0;
        _fingers = count;
        _mostFingers = Math.Max(_mostFingers, count);
    }

    public void TouchDown(double nowMs)
    {
        _downAt = nowMs;
        _movedMm = 0;
        _mostFingers = _fingers;
        _last = null;
    }

    /// <summary>The button a tap stands for, or None when the touch was a move, a hold or a click.</summary>
    public MouseButtons TouchUp(double nowMs)
    {
        var downAt = _downAt;
        _downAt = null;
        _last = null;
        if (!TapToClick || downAt is null || nowMs - downAt > TapMs || _movedMm > TapMm) return MouseButtons.None;
        return _mostFingers switch
        {
            1 => MouseButtons.Left, 2 => MouseButtons.Right, 3 => MouseButtons.Middle, _ => MouseButtons.None
        };
    }

    /// <summary>A physical click during the touch, so lifting afterwards is not a tap as well.</summary>
    public void Clicked() => _downAt = null;

    /// <summary>Motion since the last complete frame: pointer counts, or wheel steps.</summary>
    public (int Dx, int Dy, int Wheel) Frame()
    {
        if (_x is not { } x || _y is not { } y || _fingers is 0 or > 2) return default;
        if (_last is not { } last)
        {
            _last = (x, y);
            return default;
        }

        var dx = (x - last.X) / _resolutionX;
        var dy = (y - last.Y) / _resolutionY;
        _last = (x, y);
        _movedMm += Math.Sqrt(dx * dx + dy * dy);

        if (_fingers == 2)
        {
            var total = _scrollCarry + (NaturalScroll ? dy : -dy);
            var steps = (int)(total / ScrollMm);
            _scrollCarry = total - steps * ScrollMm;
            return (0, 0, steps);
        }

        var fx = dx * CountsPerMm + _carryX;
        var fy = dy * CountsPerMm + _carryY;
        var (ix, iy) = ((int)fx, (int)fy);
        (_carryX, _carryY) = (fx - ix, fy - iy);
        return (ix, iy, 0);
    }
}

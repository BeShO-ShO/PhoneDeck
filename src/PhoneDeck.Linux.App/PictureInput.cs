using System.Runtime.InteropServices;
using PhoneDeck.Core;

namespace PhoneDeck.Linux.App;

/// <summary>
/// Touch and pen on the phone's picture, sent to the phone by Core's rules: a finger counts when it
/// lands on the picture and keeps going when dragged off it. GTK gives positions inside the widget,
/// so there are no screen pixels to work out.
/// </summary>
internal sealed partial class PictureInput
{
    private readonly Gtk.Widget _area;
    private readonly ServiceClient _service;
    private readonly Func<VideoRect> _picture;
    private readonly Func<Settings> _settings;
    private readonly MultiTouchTracker _fingers = new();
    private readonly PenTracker _pen = new();
    private readonly Dictionary<nint, int> _sequences = [];
    private int _nextId;

    // Kept here so it isn't collected while GTK still calls it.
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool EventHandler(nint controller, nint ev, nint data);
    private readonly EventHandler _handler;

    /// <summary>The picture was clicked or touched while this PC has control.</summary>
    public event Action? Picked;

    /// <summary>The black area beside the picture was touched.</summary>
    public event Action? TouchedOutside;

    public event Action? DoubleClicked;

    public PictureInput(Gtk.Widget area, ServiceClient service, Func<VideoRect> picture, Func<Settings> settings)
    {
        (_area, _service, _picture, _settings) = (area, service, picture, settings);
        var events = Gtk.EventControllerLegacy.New();
        // Gir.Core 0.8 throws when it converts this signal's GdkEvent, so it is connected in C.
        _handler = (_, ev, _) =>
        {
            try { return Handle(ev); }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"touch: {ex}"); // an exception must not cross into GTK
                return false;
            }
        };
        g_signal_connect_data(events.Handle.DangerousGetHandle(), "event", Marshal.GetFunctionPointerForDelegate(_handler), 0, 0, 0);
        area.AddController(events);
        var click = Gtk.GestureClick.New();
        click.TouchOnly = false;
        click.OnPressed += (gesture, args) =>
        {
            if (gesture.GetCurrentEventDevice()?.GetSource() is Gdk.InputSource.Touchscreen or Gdk.InputSource.Pen) return;
            // With click-to-control on, a click on the picture is taken, so only the bars are left.
            if (args.NPress == 2 && (!_settings().ClickGivesControl || !Picture().Contains(args.X, args.Y))) DoubleClicked?.Invoke();
            else if (Picture().Contains(args.X, args.Y)) Picked?.Invoke();
        };
        area.AddController(click);
    }

    private VideoRect Picture() => _picture();

    private bool Handle(nint ev)
    {
        if (!_settings().Touch) return false;
        switch (gdk_event_get_event_type(ev))
        {
            case Gdk.EventType.TouchBegin or Gdk.EventType.TouchUpdate: return Finger(ev, true);
            case Gdk.EventType.TouchEnd or Gdk.EventType.TouchCancel: return Finger(ev, false);
            case Gdk.EventType.ProximityOut:
                SendPen(_pen.Cancel());
                return true;
            case Gdk.EventType.ProximityIn or Gdk.EventType.MotionNotify or Gdk.EventType.ButtonPress or Gdk.EventType.ButtonRelease:
                return gdk_event_get_device_tool(ev) is not 0 and var tool && Pen(ev, tool);
            default: return false;
        }
    }

    private bool Finger(nint ev, bool down)
    {
        var sequence = gdk_event_get_event_sequence(ev);
        if (!TryPosition(ev, out var x, out var y)) return false;
        var landed = false;
        if (!_sequences.TryGetValue(sequence, out var id))
        {
            if (!down) return false;
            _sequences[sequence] = id = _nextId++;
            landed = true;
        }
        if (!down) _sequences.Remove(sequence);

        var picture = Picture();
        if (landed)
        {
            if (picture.Contains(x, y)) Picked?.Invoke();
            else TouchedOutside?.Invoke();
        }
        // Only the finger that changed is listed; the tracker remembers the others.
        Send(_fingers.Update([new RawContact(id, down, x, y)], picture.Contains));
        return true;
    }

    private bool Pen(nint ev, nint tool)
    {
        if (!TryPosition(ev, out var x, out var y)) return false;
        var type = gdk_event_get_event_type(ev);
        var state = gdk_event_get_modifier_state(ev);
        // The state is from before this event, so a press or release of the tip is added by hand.
        var tip = state.HasFlag(Gdk.ModifierType.Button1Mask);
        if (type is Gdk.EventType.ButtonPress or Gdk.EventType.ButtonRelease && gdk_button_event_get_button(ev) == 1)
            tip = type == Gdk.EventType.ButtonPress;
        var barrel = (state & (Gdk.ModifierType.Button2Mask | Gdk.ModifierType.Button3Mask)) != 0;
        var eraser = gdk_device_tool_get_tool_type(tool) == Gdk.DeviceToolType.Eraser;
        var pressure = gdk_event_get_axis(ev, Gdk.AxisUse.Pressure, out var value) ? value : tip ? 1 : 0;
        SendPen(_pen.Update(new RawPen(true, tip && !eraser, barrel, eraser, tip && eraser, x, y, pressure), Picture().Contains(x, y)));
        return true;
    }

    /// <summary>Lifts everything, as when the window closes or the phone goes away.</summary>
    public void Cancel()
    {
        _sequences.Clear();
        Send(_fingers.Cancel());
        SendPen(_pen.Cancel());
    }

    private void Send(List<TrackedContact>? frame)
    {
        if (frame is null) return;
        var picture = Picture();
        _service.Touch(frame.Select(finger => (finger.Slot, finger.Down, (finger.X - picture.Left) / picture.Width, (finger.Y - picture.Top) / picture.Height)).ToList());
    }

    private void SendPen(PenOutput? pen)
    {
        if (pen is not { } output) return;
        var picture = Picture();
        _service.Pen(output.Flags, (output.X - picture.Left) / picture.Width, (output.Y - picture.Top) / picture.Height, output.Pressure);
    }

    /// <summary>Events are placed on the window's surface; this moves them into the picture area.</summary>
    private bool TryPosition(nint ev, out double x, out double y)
    {
        (x, y) = (0, 0);
        if (!gdk_event_get_position(ev, out var surfaceX, out var surfaceY) || _area.GetNative() is not { } native) return false;
        native.GetSurfaceTransform(out var offsetX, out var offsetY);
        return gtk_widget_translate_coordinates(native.Handle.DangerousGetHandle(), _area.Handle.DangerousGetHandle(),
            surfaceX - offsetX, surfaceY - offsetY, out x, out y);
    }

    private const string Gtk4 = "libgtk-4.so.1";
    [LibraryImport("libgobject-2.0.so.0", StringMarshalling = StringMarshalling.Utf8)]
    private static partial ulong g_signal_connect_data(nint instance, string signal, nint handler, nint data, nint destroy, int flags);
    [LibraryImport(Gtk4)] private static partial Gdk.EventType gdk_event_get_event_type(nint ev);
    [LibraryImport(Gtk4)] private static partial Gdk.ModifierType gdk_event_get_modifier_state(nint ev);
    [LibraryImport(Gtk4)] private static partial nint gdk_event_get_device_tool(nint ev);
    [LibraryImport(Gtk4)] private static partial Gdk.DeviceToolType gdk_device_tool_get_tool_type(nint tool);
    [LibraryImport(Gtk4)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool gdk_event_get_axis(nint ev, Gdk.AxisUse axis, out double value);
    [LibraryImport(Gtk4)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool gdk_event_get_position(nint ev, out double x, out double y);
    [LibraryImport(Gtk4)] private static partial nint gdk_event_get_event_sequence(nint ev);
    [LibraryImport(Gtk4)] private static partial uint gdk_button_event_get_button(nint ev);
    [LibraryImport(Gtk4)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool gtk_widget_translate_coordinates(nint from, nint to, double x, double y, out double outX, out double outY);
}

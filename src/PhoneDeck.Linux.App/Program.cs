using PhoneDeck.Core;
using PhoneDeck.Linux.App;

const string Id = "io.github.beshosho.PhoneDeck";

Adw.Module.Initialize();
Gst.Module.Initialize();
string[]? none = [];
Gst.Functions.Init(ref none);

// A moving picture in place of a capture device, to try the viewer without one.
if (args.Contains("--test-picture"))
    ViewerWindow.TestSource = ("videotestsrc is-live=true pattern=ball ! video/x-raw,format=YUY2,width=1920,height=1080,framerate=60/1 ! identity",
        new CaptureFormat(CapturePixels.Yuy2, 1920, 1080, 60, 1));
else if (args.Contains("--test-picture-jpeg"))
    ViewerWindow.TestSource = ("videotestsrc is-live=true pattern=ball ! video/x-raw,format=I420,width=1920,height=1080,framerate=60/1 ! jpegenc",
        new CaptureFormat(CapturePixels.Mjpg, 1920, 1080, 60, 1));

GLib.Functions.SetApplicationName("PhoneDeck");
var app = Adw.Application.New(Id, Gio.ApplicationFlags.DefaultFlags);
MainWindow? window = null;
ServiceClient? service = null;

app.OnActivate += (_, _) =>
{
    if (window is null)
    {
        var css = Gtk.CssProvider.New();
        css.LoadFromString("window.viewer { background: black; } .on-black { color: white; } window.viewer headerbar, window.viewer .toolbar { background: #1e1e1e; color: white; }");
        Gtk.StyleContext.AddProviderForDisplay(Gdk.Display.GetDefault()!, css, 600);
        service = new ServiceClient();
        window = new MainWindow(app, service);
        // Listening before the service can answer, or its first answer may come and go unheard.
        if (args.Contains("--launch")) LaunchWhenKnown(window, service);
        _ = service.StartAsync();
    }
    if (!window.ShowViewer()) window.Window.Present();
    Snapshots.Schedule(args, window);
};

// --launch opens the phone's screen at once, for a shortcut or the app's right-click menu. It
// waits for the service's first answer, so the phone also gets control if it is connected.
static void LaunchWhenKnown(MainWindow window, ServiceClient service)
{
    void Once()
    {
        service.Changed -= Once;
        // Never a toggle here: if the phone already has control, this only shows its screen.
        try { window.Launch(toggle: false); }
        catch (Exception ex) { Console.Error.WriteLine($"launch: {ex}"); }
    }
    service.Changed += Once;
}

var result = app.RunWithSynchronizationContext(null);
service?.Dispose();
return result;

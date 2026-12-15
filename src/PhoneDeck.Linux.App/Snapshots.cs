namespace PhoneDeck.Linux.App;

/// <summary>
/// --snapshot FOLDER saves pictures of the pages and the viewer, then quits. For checking the look
/// and for the README, since GNOME on Wayland lets no program photograph another's window.
/// </summary>
internal static class Snapshots
{
    public static bool Active { get; private set; }

    public static void Schedule(string[] args, MainWindow main)
    {
        var at = Array.IndexOf(args, "--snapshot");
        if (at < 0 || at + 1 >= args.Length) return;
        Active = true;
        var folder = args[at + 1];
        var stack = FindStack(main.Window)!;
        var steps = new Queue<Action>();
        foreach (var page in new[] { "home", "settings", "details" })
        {
            steps.Enqueue(() => stack.VisibleChildName = page);
            steps.Enqueue(() => Save(main.Window, Path.Combine(folder, page + ".png")));
        }
        if (ViewerWindow.TestSource is not null)
        {
            steps.Enqueue(() => main.Launch());
            steps.Enqueue(() => { });
            steps.Enqueue(() => Save(main.Window.Application!.ActiveWindow!, Path.Combine(folder, "viewer.png")));
        }
        steps.Enqueue(() => main.Window.Application!.Quit());
        GLib.Functions.TimeoutAdd(0, 1200, () =>
        {
            if (!steps.TryDequeue(out var step)) return false;
            step();
            return true;
        });
    }

    private static Adw.ViewStack? FindStack(Gtk.Widget widget)
    {
        if (widget is Adw.ViewStack stack) return stack;
        for (var child = widget.GetFirstChild(); child is not null; child = child.GetNextSibling())
            if (FindStack(child) is { } found) return found;
        return null;
    }

    private static void Save(Gtk.Window window, string path)
    {
        var snapshot = Gtk.Snapshot.New();
        Gtk.WidgetPaintable.New(window).Snapshot(snapshot, window.GetWidth(), window.GetHeight());
        if (snapshot.ToNode() is { } node) window.GetRenderer()!.RenderTexture(node, null).SaveToPng(path);
    }
}

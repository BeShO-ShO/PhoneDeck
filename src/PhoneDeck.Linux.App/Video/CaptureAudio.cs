using System.Diagnostics;
using System.Text.Json;

namespace PhoneDeck.Linux.App.Video;

/// <summary>Plays the capture device's own sound input on the PC's speakers.</summary>
internal sealed class CaptureAudio : IDisposable
{
    private readonly Gst.Element _pipeline;

    private CaptureAudio(string source)
    {
        _pipeline = Gst.Functions.ParseLaunch(
            $"pulsesrc device=\"{source}\" latency-time=10000 buffer-time=40000 ! queue max-size-time=60000000 leaky=downstream ! " +
            "audioconvert ! audioresample ! pulsesink latency-time=10000 buffer-time=40000 client-name=PhoneDeck");
        _pipeline.SetState(Gst.State.Playing);
    }

    /// <returns>Null when the device has no sound input.</returns>
    public static async Task<CaptureAudio?> TryStartAsync(CaptureDevice device)
    {
        if (device.UsbPath is null) return null;
        try
        {
            using var pactl = Process.Start(new ProcessStartInfo("pactl", ["-f", "json", "list", "sources"]) { RedirectStandardOutput = true })!;
            var json = await pactl.StandardOutput.ReadToEndAsync();
            await pactl.WaitForExitAsync();
            return SourceFor(device.UsbPath, json) is { } source ? new CaptureAudio(source) : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or JsonException or GLib.GException)
        {
            return null;
        }
    }

    /// <summary>The sound input that belongs to the same USB device as the picture.</summary>
    internal static string? SourceFor(string usbPath, string json)
    {
        var usb = usbPath.StartsWith("/sys", StringComparison.Ordinal) ? usbPath[4..] : usbPath;
        using var document = JsonDocument.Parse(json);
        foreach (var source in document.RootElement.EnumerateArray())
        {
            // A device that can also play has a "monitor" of its own output; that isn't its input.
            var name = source.GetProperty("name").GetString();
            if (name is null || name.EndsWith(".monitor", StringComparison.Ordinal)) continue;
            if (!source.TryGetProperty("properties", out var properties)) continue;
            foreach (var key in new[] { "sysfs.path", "device.sysfs.path", "api.alsa.path" })
            {
                if (!properties.TryGetProperty(key, out var path) || path.GetString() is not { } text) continue;
                if (text.StartsWith("/sys", StringComparison.Ordinal)) text = text[4..];
                if (text.StartsWith(usb + "/", StringComparison.Ordinal)) return name;
            }
        }
        return null;
    }

    public void Dispose() => _pipeline.SetState(Gst.State.Null);
}

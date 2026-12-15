using System.Runtime.InteropServices;
using PhoneDeck.Core;

namespace PhoneDeck.Linux.App.Video;

/// <summary>
/// Shows a capture device with as little delay as possible: newest frame only, no clock sync,
/// decoding and colour conversion on the GPU where it can.
/// </summary>
internal sealed partial class CapturePipeline : IDisposable
{
    private readonly Gst.Pipeline _pipeline;
    private readonly uint _poll;
    private bool _stopped;

    public Gdk.Paintable Paintable { get; }

    /// <summary>The picture stopped, with the reason. Raised once, on GTK's thread.</summary>
    public event Action<string>? Failed;

    /// <param name="hardwareDecoding">False retries with the CPU when the GPU's JPEG decoder fails.</param>
    public CapturePipeline(string source, CaptureFormat format, PictureRange range, bool hardwareDecoding)
    {
        _pipeline = (Gst.Pipeline)Gst.Functions.ParseLaunch(Describe(source, format, range,
            hardwareDecoding && Gst.ElementFactory.Find("vajpegdec") is not null && Gst.ElementFactory.Find("vapostproc") is not null));
        var sink = _pipeline.GetByName("picture") ?? throw new InvalidOperationException("No video sink.");
        using var value = new GObject.Value();
        sink.GetProperty("paintable", value);
        Paintable = value.GetObject() as Gdk.Paintable ?? throw new InvalidOperationException("The video sink can't draw in GTK.");

        var bus = _pipeline.GetBus();
        _poll = GLib.Functions.TimeoutAdd(0, 200, () =>
        {
            if (_stopped) return false;
            if (bus?.PopFiltered(Gst.MessageType.Error | Gst.MessageType.Eos) is not { } message) return true;
            var reason = "the device stopped sending";
            if (message.Type == Gst.MessageType.Error)
            {
                // Gir.Core 0.8 has no wrapper for gst_message_parse_error.
                gst_message_parse_error(message.Handle.DangerousGetHandle(), out var error, out var details);
                if (error != 0) reason = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(error, 8)) ?? reason;
                g_clear_error(ref error);
                g_free(details);
            }
            _stopped = true;
            _pipeline.SetState(Gst.State.Null);
            Failed?.Invoke(reason);
            return false;
        });
    }

    [LibraryImport("libgstreamer-1.0.so.0")] private static partial void gst_message_parse_error(nint message, out nint error, out nint details);
    [LibraryImport("libglib-2.0.so.0")] private static partial void g_clear_error(ref nint error);
    [LibraryImport("libglib-2.0.so.0")] private static partial void g_free(nint memory);

    public void Play() => _pipeline.SetState(Gst.State.Playing);

    public static string Source(string node) => $"v4l2src device={node} do-timestamp=true";

    internal static string Describe(string source, CaptureFormat format, PictureRange range, bool gpu)
    {
        var size = $"width={format.Width},height={format.Height},framerate={format.RateNumerator}/{format.RateDenominator}";
        var caps = format.Pixels switch
        {
            CapturePixels.Mjpg => $"image/jpeg,{size}",
            CapturePixels.Nv12 => $"video/x-raw,format=NV12,{size}",
            _ => $"video/x-raw,format=YUY2,{size}"
        };
        var jpeg = format.Pixels == CapturePixels.Mjpg;
        // Core's rule, as on Windows: BT.709 from 720 lines, full range for JPEG and limited for raw
        // video unless chosen otherwise. V4L2 doesn't say which a device sends. JPEG is labelled
        // before decoding, because the GPU's frames can't be relabelled after it (capssetter
        // breaks their negotiation).
        var color = CaptureColor.Choose(format.Pixels, format.Height, null, null, range);
        var matrix = color.Bt709 ? "3:5:1" : "4:16:4";
        var label = $"capssetter caps=\"{(jpeg ? "image/jpeg" : "video/x-raw")},colorimetry=(string){(color.FullRange ? 1 : 2)}:{matrix}\" ! ";
        // The GPU also turns the picture into RGB. Left to GTK, the conversion took a whole core.
        const string rgb = "vapostproc ! video/x-raw(memory:DMABuf),format=DMA_DRM,drm-format=AR24:0x0100000000000002,colorimetry=sRGB ! ";
        var decode = !jpeg ? "" : gpu ? $"jpegparse ! {label}vajpegdec ! {rgb}" : $"{label}jpegdec ! ";
        // Raw frames take the same way through the GPU, so GTK has nothing left to do.
        var levels = jpeg ? "" : gpu ? $"{label}{rgb}" : label;
        // One waiting frame at most: an old frame is worth nothing once a newer one is here.
        const string newest = "queue max-size-buffers=1 max-size-bytes=0 max-size-time=0 leaky=downstream ! ";
        // Without the GPU's converter the sink takes YUY2 and NV12 as they are, and GTK converts them.
        return $"{source} ! {caps} ! {newest}{decode}{levels}gtk4paintablesink name=picture sync=false";
    }

    public void Dispose()
    {
        if (!_stopped) GLib.Functions.SourceRemove(_poll);
        _stopped = true;
        _pipeline.SetState(Gst.State.Null);
    }
}

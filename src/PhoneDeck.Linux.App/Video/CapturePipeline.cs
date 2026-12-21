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
    // Frames so far from the device and at the sink, counted on GStreamer's threads, so in memory
    // the collector doesn't move; and those that reached GTK.
    private readonly nint _counts = Marshal.AllocHGlobal(2 * sizeof(long));
    private long _shown;
    private long _shownBefore;
    private int _quiet;

    public Gdk.Paintable Paintable { get; }

    /// <summary>The picture stopped, with the reason. Raised once, on GTK's thread.</summary>
    public event Action<string>? Failed;

    /// <summary>Frames stopped arriving without an error. Raised once, on GTK's thread.</summary>
    public event Action? Stalled;

    public (long Device, long Sink, long Shown) Frames =>
        (Marshal.ReadInt64(_counts), Marshal.ReadInt64(_counts, sizeof(long)), _shown);

    /// <param name="hardwareDecoding">False retries with the CPU when the GPU's JPEG decoder fails.</param>
    public CapturePipeline(string source, CaptureFormat format, PictureRange range, bool hardwareDecoding)
        : this(Describe(source, format, range,
            hardwareDecoding && Gst.ElementFactory.Find("vajpegdec") is not null && Gst.ElementFactory.Find("vapostproc") is not null))
    {
    }

    /// <summary>A wireless add-on's stream (docs/wireless-addon.xml) in place of a capture device.</summary>
    public static CapturePipeline ForStream(string address, bool hardwareDecoding)
    {
        var port = StreamPort(address) ?? throw new InvalidOperationException($"The add-on's stream address isn't one PhoneDeck plays: {address}");
        var decoder = hardwareDecoding && Gst.ElementFactory.Find("vah264dec") is not null && Gst.ElementFactory.Find("vapostproc") is not null ? "va"
            : Gst.ElementFactory.Find("openh264dec") is not null ? "openh264"
            : "avdec";
        var sound = new[] { "fdkaacdec", "avdec_aac" }.FirstOrDefault(name => Gst.ElementFactory.Find(name) is not null);
        if (Gst.ElementFactory.Find("pulsesink") is null) sound = null;
        return new CapturePipeline(DescribeStream(port, decoder, sound));
    }

    private CapturePipeline(string description)
    {
        _pipeline = (Gst.Pipeline)Gst.Functions.ParseLaunch(description);
        var sink = _pipeline.GetByName("picture") ?? throw new InvalidOperationException("No video sink.");
        using var value = new GObject.Value();
        sink.GetProperty("paintable", value);
        Paintable = value.GetObject() as Gdk.Paintable ?? throw new InvalidOperationException("The video sink can't draw in GTK.");

        Marshal.WriteInt64(_counts, 0);
        Marshal.WriteInt64(_counts, sizeof(long), 0);
        Count("newest", _counts);
        Count("picture", _counts + sizeof(long));
        Paintable.OnInvalidateContents += (_, _) => _shown++;

        var bus = _pipeline.GetBus();
        _poll = GLib.Functions.TimeoutAdd(0, 200, () =>
        {
            if (_stopped) return false;
            if (bus?.PopFiltered(Gst.MessageType.Error | Gst.MessageType.Eos) is not { } message)
            {
                // Counted in checks, not time, so a busy GTK thread doesn't look like a stall.
                // The first frame gets 5 s, later ones 2 s.
                _quiet = _shown == _shownBefore ? _quiet + 1 : 0;
                _shownBefore = _shown;
                if (_quiet < (_shown == 0 ? 25 : 10)) return true;
                _stopped = true;
                Stalled?.Invoke();
                return false;
            }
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

    private unsafe void Count(string element, nint counter)
    {
        using var found = _pipeline.GetByName(element) ?? throw new InvalidOperationException($"No {element} in the pipeline.");
        var pad = gst_element_get_static_pad(found.Handle.DangerousGetHandle(), "sink");
        const int buffers = 1 << 4;
        gst_pad_add_probe(pad, buffers, &OnBuffer, counter, 0);
        gst_object_unref(pad);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static unsafe int OnBuffer(nint pad, nint info, nint counter)
    {
        Interlocked.Increment(ref *(long*)counter);
        return 1; // GST_PAD_PROBE_OK
    }

    [LibraryImport("libgstreamer-1.0.so.0", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint gst_element_get_static_pad(nint element, string name);
    [LibraryImport("libgstreamer-1.0.so.0")]
    private static unsafe partial nuint gst_pad_add_probe(nint pad, int mask, delegate* unmanaged[Cdecl]<nint, nint, nint, int> callback, nint data, nint destroy);
    [LibraryImport("libgstreamer-1.0.so.0")] private static partial void gst_object_unref(nint item);
    [LibraryImport("libgstreamer-1.0.so.0")] private static partial void gst_message_parse_error(nint message, out nint error, out nint details);
    [LibraryImport("libglib-2.0.so.0")] private static partial void g_clear_error(ref nint error);
    [LibraryImport("libglib-2.0.so.0")] private static partial void g_free(nint memory);

    public void Play() => _pipeline.SetState(Gst.State.Playing);

    public static string Source(string node) => $"v4l2src device={node} do-timestamp=true";

    // The GPU also turns the picture into RGB. Left to GTK, the conversion took a whole core.
    private const string Rgb = "vapostproc ! video/x-raw(memory:DMABuf),format=DMA_DRM,drm-format=AR24:0x0100000000000002,colorimetry=sRGB ! ";

    /// <summary>The UDP port of a loopback stream address, udp://127.0.0.1:PORT; null for anything else.</summary>
    internal static int? StreamPort(string address)
    {
        const string prefix = "udp://127.0.0.1:";
        return address.StartsWith(prefix, StringComparison.Ordinal)
               && int.TryParse(address[prefix.Length..], System.Globalization.NumberStyles.None, null, out var port)
               && port is > 0 and < 65536 ? port : null;
    }

    /// <param name="decoder">va (the GPU), openh264 or avdec.</param>
    /// <param name="sound">The AAC decoder, or null to leave the sound out.</param>
    internal static string DescribeStream(int port, string decoder, string? sound = null)
    {
        // Only the add-on on this PC can reach a loopback address. It is MPEG-TS with H.264 video
        // and, if the phone sends its sound this way, AAC.
        var source = $"udpsrc address=127.0.0.1 port={port} buffer-size=2097152 caps=\"video/mpegts,systemstream=(boolean)true,packetsize=(int)188\" ! "
                     + "tsdemux name=streams latency=0 streams. ! video/x-h264 ! "
                     // Each packet out of the demuxer is a whole picture. Unless told so, h264parse
                     // waits for the next one to be sure, which shows every picture one late: 33 ms
                     // at 30 a second, and longer when the phone sends fewer (2026-12-21).
                     + "capssetter join=true caps=\"video/x-h264,stream-format=byte-stream,alignment=au\" ! h264parse ! ";
        var decode = decoder switch
        {
            "va" => $"vah264dec ! {Rgb}",
            "openh264" => "openh264dec ! videoconvert ! ",
            _ => "avdec_h264 ! videoconvert ! ",
        };
        // No buffer before the decoder: every H.264 frame is needed for the next, so they all go
        // straight through. After it, only the newest decoded picture waits for GTK; an older one
        // is dropped rather than shown late. The queue also counts frames.
        const string newest = "queue name=newest max-size-buffers=1 max-size-bytes=0 max-size-time=0 leaky=downstream ! ";
        // The sound plays as it arrives, like the picture. Its queue drops rather than fills, so
        // speakers that fall behind never hold up the picture, and async=false because a phone
        // that plays elsewhere sends no sound at all.
        var speakers = sound is null ? "" :
            " streams. ! audio/mpeg ! queue name=sound max-size-buffers=0 max-size-bytes=0 max-size-time=150000000 leaky=downstream ! "
            + $"aacparse ! {sound} ! audioconvert ! audioresample ! "
            + "pulsesink latency-time=10000 buffer-time=80000 sync=false async=false client-name=PhoneDeck";
        return $"{source}{decode}{newest}gtk4paintablesink name=picture sync=false{speakers}";
    }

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
        const string rgb = Rgb;
        var decode = !jpeg ? "" : gpu ? $"jpegparse ! {label}vajpegdec ! {rgb}" : $"{label}jpegdec ! ";
        // Raw frames take the same way through the GPU, so GTK has nothing left to do.
        var levels = jpeg ? "" : gpu ? $"{label}{rgb}" : label;
        // One waiting frame at most: an old frame is worth nothing once a newer one is here.
        const string newest = "queue name=newest max-size-buffers=1 max-size-bytes=0 max-size-time=0 leaky=downstream ! ";
        // Without the GPU's converter the sink takes YUY2 and NV12 as they are, and GTK converts them.
        return $"{source} ! {caps} ! {newest}{decode}{levels}gtk4paintablesink name=picture sync=false";
    }

    public void Dispose()
    {
        if (!_stopped) GLib.Functions.SourceRemove(_poll);
        _stopped = true;
        // Waits for GStreamer's threads, so nothing counts any more. The memory is left alone if it didn't.
        if (_pipeline.SetState(Gst.State.Null) == Gst.StateChangeReturn.Success) Marshal.FreeHGlobal(_counts);
    }
}

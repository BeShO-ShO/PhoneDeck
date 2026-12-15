using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using PhoneDeck.Core;

namespace PhoneDeck.Linux.App.Video;

/// <param name="UsbPath">The USB device's folder in sysfs; its sound input lives under the same one.</param>
internal sealed record CaptureDevice(string Name, string Node, string? UsbPath);

/// <summary>Finds USB capture devices and the modes they offer, through V4L2.</summary>
internal static unsafe partial class CaptureDevices
{
    private const string ClassFolder = "/sys/class/video4linux";

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)] private static partial int Open(string path, int flags);
    [LibraryImport("libc", EntryPoint = "close")] private static partial int Close(int fd);
    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)] private static partial int Ioctl(int fd, nuint request, byte* argument);

    /// <summary>Only USB: a tablet's built-in camera nodes can't show a phone.</summary>
    public static List<CaptureDevice> Find()
    {
        var found = new List<CaptureDevice>();
        if (!Directory.Exists(ClassFolder)) return found;
        foreach (var folder in Directory.GetDirectories(ClassFolder, "video*").OrderBy(NodeNumber))
        {
            if (UsbDeviceOf(folder) is not { } usb) continue;
            var node = "/dev/" + Path.GetFileName(folder);
            // Each device also has a metadata node, which offers no picture modes.
            if (Formats(node).Count == 0) continue;
            var name = File.ReadAllText(Path.Combine(folder, "name")).Trim();
            found.Add(new CaptureDevice(name, node, usb));
        }
        return found;
    }

    private static int NodeNumber(string folder) => int.TryParse(Path.GetFileName(folder).AsSpan(5), out var number) ? number : int.MaxValue;

    private static string? UsbDeviceOf(string classFolder)
    {
        var link = Directory.ResolveLinkTarget(classFolder, true)?.FullName;
        return link is null ? null : UsbDevice(link, path => File.Exists(Path.Combine(path, "idVendor")));
    }

    /// <summary>The nearest parent that is a whole USB device rather than one of its interfaces.</summary>
    internal static string? UsbDevice(string sysfsPath, Func<string, bool> isDevice)
    {
        for (var path = sysfsPath; path is { Length: > 1 }; path = Path.GetDirectoryName(path))
            if (isDevice(path)) return path;
        return null;
    }

    public static List<CaptureFormat> Formats(string node)
    {
        var formats = new List<CaptureFormat>();
        var fd = Open(node, 0x80802); // read-write, non-blocking, close on exec
        if (fd < 0) return formats;
        try
        {
            var format = stackalloc byte[64];  // v4l2_fmtdesc
            var size = stackalloc byte[44];    // v4l2_frmsizeenum
            var rate = stackalloc byte[52];    // v4l2_frmivalenum
            for (uint f = 0; f < 64; f++)
            {
                new Span<byte>(format, 64).Clear();
                Put(format, 0, f);
                Put(format, 4, 1); // video capture
                if (Ioctl(fd, Request(2, 64), format) < 0) break;
                var fourCc = Get(format, 44);
                var pixels = PixelsOf(fourCc);
                if (pixels == CapturePixels.Other) continue;

                for (uint s = 0; s < 256; s++)
                {
                    new Span<byte>(size, 44).Clear();
                    Put(size, 0, s);
                    Put(size, 4, fourCc);
                    if (Ioctl(fd, Request(74, 44), size) < 0) break;
                    if (Get(size, 8) != 1) break; // only fixed sizes; capture devices use those
                    var (width, height) = (Get(size, 12), Get(size, 16));

                    for (uint r = 0; r < 64; r++)
                    {
                        new Span<byte>(rate, 52).Clear();
                        Put(rate, 0, r);
                        Put(rate, 4, fourCc);
                        Put(rate, 8, width);
                        Put(rate, 12, height);
                        if (Ioctl(fd, Request(75, 52), rate) < 0 || Get(rate, 16) != 1) break;
                        // V4L2 gives seconds per frame; a rate is the other way up.
                        formats.Add(new CaptureFormat(pixels, (int)width, (int)height, Get(rate, 24), Get(rate, 20)));
                    }
                }
            }
        }
        finally { Close(fd); }
        return formats;
    }

    private static CapturePixels PixelsOf(uint fourCc) => Encoding.ASCII.GetString(BitConverter.GetBytes(fourCc)) switch
    {
        "YUYV" => CapturePixels.Yuy2, "NV12" => CapturePixels.Nv12, "MJPG" => CapturePixels.Mjpg, _ => CapturePixels.Other
    };

    /// <summary>_IOWR('V', number, size)</summary>
    private static nuint Request(int number, int size) => 3u << 30 | (uint)size << 16 | (uint)'V' << 8 | (uint)number;
    private static void Put(byte* at, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(new Span<byte>(at + offset, 4), value);
    private static uint Get(byte* at, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(new ReadOnlySpan<byte>(at + offset, 4));
}

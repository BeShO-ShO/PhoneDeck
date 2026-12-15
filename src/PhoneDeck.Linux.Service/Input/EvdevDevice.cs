using System.Runtime.InteropServices;
using System.Text;

namespace PhoneDeck.Linux.Input;

[StructLayout(LayoutKind.Sequential)]
internal struct InputEvent
{
    public long Seconds, Microseconds; // 64-bit only, like Fedora
    public ushort Type, Code;
    public int Value;
}

/// <summary>The libc calls evdev needs.</summary>
internal static unsafe partial class Libc
{
    public const int ReadOnly = 0, NonBlock = 0x800, CloseOnExec = 0x80000;
    public const short PollIn = 1, PollErr = 8, PollHup = 16, PollNval = 32;
    public const int Again = 11, Interrupted = 4, AccessDenied = 13;

    [StructLayout(LayoutKind.Sequential)]
    public struct PollFd { public int Fd; public short Events, Returned; }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int Open(string path, int flags);
    [LibraryImport("libc", EntryPoint = "close")] public static partial int Close(int fd);
    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)] public static partial nint Read(int fd, void* buffer, nuint count);
    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)] public static partial nint Write(int fd, void* buffer, nuint count);
    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)] public static partial int Poll(PollFd* fds, nuint count, int timeout);
    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)] public static partial int Ioctl(int fd, nuint request, void* argument);
    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)] public static partial int Ioctl(int fd, nuint request, nint argument);
    [LibraryImport("libc", EntryPoint = "eventfd", SetLastError = true)] public static partial int EventFd(uint initial, int flags);

    /// <summary>_IOC(read, 'E', number, size)</summary>
    public static nuint EvdevRead(int number, int size) => (nuint)(2u << 30 | (uint)size << 16 | 'E' << 8 | (uint)number);
    public const uint EvdevGrab = 1u << 30 | 4u << 16 | 'E' << 8 | 0x90;
}

/// <summary>One open /dev/input/event* device that PhoneDeck can forward.</summary>
internal sealed unsafe class EvdevDevice : IDisposable
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public required DeviceKind Kind { get; init; }
    public required int Fd { get; init; }
    public int ResolutionX { get; private init; }
    public int ResolutionY { get; private init; }
    public bool Grabbed { get; private set; }

    /// <param name="denied">True when the device exists but this user may not read it.</param>
    public static EvdevDevice? Open(string path, out bool denied)
    {
        var fd = Libc.Open(path, Libc.ReadOnly | Libc.NonBlock | Libc.CloseOnExec);
        denied = fd < 0 && Marshal.GetLastPInvokeError() == Libc.AccessDenied;
        if (fd < 0) return null;

        if (KindOf(Bits(fd, 0x20 + Ev.Key, 96), Bits(fd, 0x20 + Ev.Rel, 8), Bits(fd, 0x20 + Ev.Abs, 8), Bits(fd, 0x09, 8)) is not { } kind)
        {
            Libc.Close(fd);
            return null;
        }

        return new EvdevDevice
        {
            Path = path, Fd = fd, Kind = kind, Name = NameOf(fd),
            ResolutionX = kind == DeviceKind.Touchpad ? Resolution(fd, Ev.AbsX) : 0,
            ResolutionY = kind == DeviceKind.Touchpad ? Resolution(fd, Ev.AbsY) : 0,
        };
    }

    /// <summary>Touchscreens and pens are left to GNOME: the viewer window gets those.</summary>
    internal static DeviceKind? KindOf(byte[] keys, byte[] relative, byte[] absolute, byte[] properties)
    {
        if (Has(properties, Ev.PropDirect)) return null;
        if (Has(absolute, Ev.AbsMtPositionX) && Has(keys, Ev.BtnToolFinger)) return DeviceKind.Touchpad;
        if (Has(relative, Ev.RelX) && Has(keys, Ev.BtnLeft)) return DeviceKind.Mouse;
        if (Has(keys, Ev.KeyA) && Has(keys, Ev.KeySpace)) return DeviceKind.Keyboard;
        return null;
    }

    private static bool Has(byte[] bits, int bit) => bit / 8 < bits.Length && (bits[bit / 8] & 1 << bit % 8) != 0;

    private static byte[] Bits(int fd, int number, int size)
    {
        var bits = new byte[size];
        fixed (byte* pointer = bits)
            return Libc.Ioctl(fd, Libc.EvdevRead(number, size), pointer) < 0 ? new byte[size] : bits;
    }

    private static string NameOf(int fd)
    {
        var name = Bits(fd, 0x06, 256);
        var end = Array.IndexOf(name, (byte)0);
        return Encoding.UTF8.GetString(name, 0, end < 0 ? name.Length : end);
    }

    private static int Resolution(int fd, int axis)
    {
        var info = stackalloc int[6]; // value, minimum, maximum, fuzz, flat, resolution
        return Libc.Ioctl(fd, Libc.EvdevRead(0x40 + axis, 24), info) < 0 ? 0 : info[5];
    }

    public bool AnythingHeld() => Array.Exists(Bits(Fd, 0x18, 96), bits => bits != 0);

    public bool Grab()
    {
        if (!Grabbed) Grabbed = Libc.Ioctl(Fd, Libc.EvdevGrab, 1) == 0;
        return Grabbed;
    }

    public void Ungrab()
    {
        if (Grabbed) Libc.Ioctl(Fd, Libc.EvdevGrab, 0);
        Grabbed = false;
    }

    /// <returns>Events read, 0 when there are none now, or -1 when the device is gone.</returns>
    public int Read(Span<InputEvent> events)
    {
        fixed (InputEvent* pointer = events)
        {
            var read = Libc.Read(Fd, pointer, (nuint)(events.Length * sizeof(InputEvent)));
            if (read > 0) return (int)read / sizeof(InputEvent);
            return read < 0 && Marshal.GetLastPInvokeError() is Libc.Again or Libc.Interrupted ? 0 : -1;
        }
    }

    public void Dispose() => Libc.Close(Fd); // closing also ends a grab
}

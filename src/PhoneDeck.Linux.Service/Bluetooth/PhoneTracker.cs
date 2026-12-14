namespace PhoneDeck.Linux.Bluetooth;

/// <summary>
/// Which phones are on the LE link, from BlueZ's device properties. A phone can stay connected for
/// classic audio after its LE link dropped, and the keyboard needs LE, so the LE bearer decides
/// where BlueZ reports it. A device we connected to ourselves (a mouse, say) isn't a phone: there
/// this PC is the central.
/// </summary>
internal sealed class PhoneTracker
{
    private sealed class Device
    {
        public string Name = "Phone";
        public bool Connected, Paired;
        public bool? LeConnected;
        public string? LeRole;
    }

    private readonly Dictionary<string, Device> _devices = [];

    /// <summary>Connected and paired phones: D-Bus path and name.</summary>
    public IReadOnlyList<(string Path, string Name)> Phones => _devices
        .Where(entry => IsPhone(entry.Value)).Select(entry => (entry.Key, entry.Value.Name)).ToList();

    private static bool IsPhone(Device device) =>
        device.Paired && (device.LeConnected ?? device.Connected) && device.LeRole is null or "" or "central";

    public void Set(string path, string iface, string property, object value)
    {
        if (!_devices.TryGetValue(path, out var device)) _devices[path] = device = new Device();
        switch (iface, property)
        {
            case (BluezNames.Device, "Alias"): device.Name = (string)value; break;
            case (BluezNames.Device, "Connected"): device.Connected = (bool)value; break;
            case (BluezNames.Device, "Paired"): device.Paired = (bool)value; break;
            case (BluezNames.LeBearer, "Connected"): device.LeConnected = (bool)value; break;
            case (BluezNames.LeBearer, "Role"): device.LeRole = (string)value; break;
        }
    }

    public void Remove(string path) => _devices.Remove(path);
    public void Clear() => _devices.Clear();
}

internal static class BluezNames
{
    public const string Bus = "org.bluez";
    public const string Adapter = "org.bluez.Adapter1", Device = "org.bluez.Device1", LeBearer = "org.bluez.Bearer.LE1";
    public const string GattManager = "org.bluez.GattManager1", AdvertisingManager = "org.bluez.LEAdvertisingManager1";
    public const string AgentManager = "org.bluez.AgentManager1", Agent = "org.bluez.Agent1";
    public const string Service = "org.bluez.GattService1", Characteristic = "org.bluez.GattCharacteristic1";
    public const string Descriptor = "org.bluez.GattDescriptor1", Advertisement = "org.bluez.LEAdvertisement1";
    public const string ObjectManager = "org.freedesktop.DBus.ObjectManager", Properties = "org.freedesktop.DBus.Properties";
}

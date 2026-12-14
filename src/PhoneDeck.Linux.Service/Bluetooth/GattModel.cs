using PhoneDeck.Core;

namespace PhoneDeck.Linux.Bluetooth;

/// <summary>A characteristic BlueZ publishes for us. Values are read on D-Bus threads.</summary>
internal sealed class Characteristic(string path, string servicePath, Guid uuid, string[] flags, byte[] value, string name)
{
    public string Path => path;
    public string ServicePath => servicePath;
    public string Uuid { get; } = uuid.ToString();
    public string[] Flags => flags;
    public string Name => name;
    public volatile byte[] Value = value;
    public volatile bool Notifying;
    public Action<string?, byte[]>? Written { get; init; }

    /// <summary>The Report Reference descriptor (report id, type), on report characteristics.</summary>
    public byte[]? ReportReference { get; init; }
    public string DescriptorPath => path + "/desc0";
}

/// <summary>
/// The same GATT layout as BleHidPeripheral on Windows and the Python spike: one HID service with
/// keyboard (plus lamps), mouse, touch (plus its certificate) and pen, and a Battery service.
/// Phones cache it at pairing, so a change here means forgetting and pairing again.
/// </summary>
internal sealed class HidGatt
{
    public const string Root = "/io/github/beshosho/PhoneDeck/gatt";
    private const string HidPath = Root + "/service0", BatteryPath = Root + "/service1";
    private const byte Input = 1, Output = 2, Feature = 3;

    // HOGP requires encryption; without it Android refuses the service.
    private static readonly string[] Read = ["encrypt-read"], ReadWrite = ["encrypt-read", "encrypt-write"],
        Notify = ["encrypt-read", "notify"], Lamps = ["encrypt-read", "encrypt-write", "write-without-response"];

    public IReadOnlyList<(string Path, Guid Uuid)> Services { get; } =
        [(HidPath, HidDescriptors.HidService), (BatteryPath, HidDescriptors.BatteryService)];

    public IReadOnlyList<Characteristic> Characteristics { get; }
    public Characteristic Keyboard { get; }
    public Characteristic Mouse { get; }
    public Characteristic Touch { get; }
    public Characteristic Pen { get; }

    public HidGatt(Action<string?, byte> lampsWritten)
    {
        var all = new List<Characteristic>();

        Characteristic Add(Guid uuid, string[] flags, byte[] value, string name,
            Action<string?, byte[]>? written = null, byte[]? reference = null)
        {
            var chrc = new Characteristic($"{HidPath}/char{all.Count}", HidPath, uuid, flags, value, name)
                { Written = written, ReportReference = reference };
            all.Add(chrc);
            return chrc;
        }

        Add(HidDescriptors.HidInformation, Read, HidDescriptors.HidInformationValue, "HID information");
        Add(HidDescriptors.ReportMap, Read, HidDescriptors.ReportMapValue, "report map");
        Add(HidDescriptors.HidControlPoint, ["write-without-response"], [], "control point", (_, _) => { });
        Add(HidDescriptors.ProtocolMode, ["encrypt-read", "write-without-response"], [1], "protocol mode", (_, _) => { });

        Keyboard = Add(HidDescriptors.Report, Notify, HidReports.KeyboardRelease(), "keyboard", reference: [HidDescriptors.KeyboardReportId, Input]);
        Add(HidDescriptors.Report, Lamps, [0], "lamps", (device, data) => lampsWritten(device, data.Length > 0 ? data[0] : (byte)0),
            [HidDescriptors.KeyboardReportId, Output]);
        Mouse = Add(HidDescriptors.Report, Notify, new byte[HidReports.MouseReportLength], "mouse", reference: [HidDescriptors.MouseReportId, Input]);
        Touch = Add(HidDescriptors.Report, Notify, new byte[HidReports.TouchReportLength], "touch", reference: [HidDescriptors.TouchReportId, Input]);
        Add(HidDescriptors.Report, ReadWrite, new byte[HidDescriptors.TouchCertificateLength], "touch certificate", (_, _) => { },
            [HidDescriptors.TouchCertificateReportId, Feature]);
        Pen = Add(HidDescriptors.Report, Notify, new byte[HidReports.PenReportLength], "pen", reference: [HidDescriptors.PenReportId, Input]);

        all.Add(new Characteristic($"{BatteryPath}/char0", BatteryPath, HidDescriptors.BatteryLevel, ["read", "notify"], [100], "battery"));
        Characteristics = all;
    }

    public Characteristic For(ReportKind kind) => kind switch
    {
        ReportKind.Keyboard => Keyboard, ReportKind.Mouse => Mouse, ReportKind.Touch => Touch, _ => Pen
    };
}

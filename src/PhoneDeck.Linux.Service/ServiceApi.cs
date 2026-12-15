using PhoneDeck.Core;
using Tmds.DBus.Protocol;

namespace PhoneDeck.Linux;

/// <summary>What the window, the command line and the GNOME extension can ask of the service.</summary>
internal interface IServiceActions
{
    Dictionary<string, VariantValue> Status();
    string[] Log();
    void GivePhone();
    void GiveBack(string why);
    void Toggle();
    bool Navigate(string where);
    void SendText(string text);
    void Touch(TouchPoint[] frame);
    void Pen(PenFlags flags, double x, double y, double pressure);
    Task OpenPairingAsync(int seconds);
    Task ClosePairingAsync();
    void Reload();
}

/// <summary>The service's D-Bus object on the session bus.</summary>
internal sealed class ServiceApi(IServiceActions actions) : IPathMethodHandler
{
    private static readonly ReadOnlyMemory<byte> Xml = System.Text.Encoding.UTF8.GetBytes($"""
        <interface name="{Ipc.Interface}">
          <method name="GetStatus"><arg type="a{"{sv}"}" direction="out"/></method>
          <method name="GetLog"><arg type="as" direction="out"/></method>
          <method name="GivePhone"/>
          <method name="GiveBack"/>
          <method name="Toggle"/>
          <method name="Navigate"><arg name="where" type="s" direction="in"/></method>
          <method name="SendText"><arg name="text" type="s" direction="in"/></method>
          <method name="Touch"><arg name="fingers" type="a(ibdd)" direction="in"/></method>
          <method name="Pen"><arg name="flags" type="u" direction="in"/><arg name="x" type="d" direction="in"/><arg name="y" type="d" direction="in"/><arg name="pressure" type="d" direction="in"/></method>
          <method name="OpenPairing"><arg name="seconds" type="u" direction="in"/></method>
          <method name="ClosePairing"/>
          <method name="Reload"/>
          <signal name="StatusChanged"><arg type="a{"{sv}"}"/></signal>
          <signal name="Notice"><arg type="s"/></signal>
        </interface>
        """);

    public string Path => Ipc.Path;
    public bool HandlesChildPaths => false;

    public async ValueTask HandleMethodAsync(MethodContext context)
    {
        if (context.IsDBusIntrospectRequest)
        {
            context.ReplyIntrospectXml([Xml], []);
            return;
        }
        if (context.Request.InterfaceAsString is { Length: > 0 } iface && iface != Ipc.Interface)
        {
            context.ReplyUnknownMethodError();
            return;
        }

        try
        {
            switch (context.Request.MemberAsString)
            {
                case "GetStatus":
                    using (var writer = context.CreateReplyWriter("a{sv}"))
                    {
                        writer.WriteDictionary(actions.Status());
                        context.Reply(writer.CreateMessage());
                    }
                    return;
                case "GetLog":
                    using (var writer = context.CreateReplyWriter("as"))
                    {
                        writer.WriteArray(actions.Log());
                        context.Reply(writer.CreateMessage());
                    }
                    return;
                case "GivePhone": actions.GivePhone(); break;
                case "GiveBack": actions.GiveBack("asked"); break;
                case "Toggle": actions.Toggle(); break;
                case "Navigate":
                    if (!actions.Navigate(context.Request.GetBodyReader().ReadString()))
                        throw new ArgumentException("Use back, home, recents or split.");
                    break;
                case "SendText": actions.SendText(context.Request.GetBodyReader().ReadString()); break;
                case "Touch": actions.Touch(ReadFingers(context.Request)); break;
                case "Pen": ReadPen(context.Request); break;
                case "OpenPairing":
                    await actions.OpenPairingAsync((int)Math.Min(context.Request.GetBodyReader().ReadUInt32(), 600));
                    break;
                case "ClosePairing": await actions.ClosePairingAsync(); break;
                case "Reload": actions.Reload(); break;
                default:
                    context.ReplyUnknownMethodError();
                    return;
            }
            if (context.NoReplyExpected) return;
            using var done = context.CreateReplyWriter(null!);
            context.Reply(done.CreateMessage());
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or DBusErrorReplyException)
        {
            context.ReplyError(Ipc.Interface + ".Error", ex.Message);
        }
    }

    private static TouchPoint[] ReadFingers(Message message)
    {
        var reader = message.GetBodyReader();
        var fingers = new List<TouchPoint>();
        var end = reader.ReadArrayStart(DBusType.Struct);
        while (reader.HasNext(end))
        {
            reader.AlignStruct();
            fingers.Add(new TouchPoint(reader.ReadInt32(), reader.ReadBool(), Scale(reader.ReadDouble()), Scale(reader.ReadDouble())));
        }
        return fingers.Take(HidReports.MaxTouchContacts).ToArray();
    }

    private void ReadPen(Message message)
    {
        var reader = message.GetBodyReader();
        actions.Pen((PenFlags)(reader.ReadUInt32() & 0x1F), reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble());
    }

    /// <summary>A 0 to 1 fraction of the picture as HID touch units.</summary>
    internal static int Scale(double fraction) =>
        double.IsFinite(fraction) ? (int)Math.Round(Math.Clamp(fraction, 0, 1) * HidReports.TouchLogicalMax) : 0;
}

using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhoneDeck.Linux;

/// <summary>How the phone's screen is shown: in PhoneDeck's viewer, or on a monitor of its own.</summary>
public enum ScreenRoute { CaptureDevice, KeyboardOnly, Wireless }

/// <summary>
/// Settings shared by the service and the window, in ~/.config/phonedeck/settings.json. The window
/// writes it and asks the service to reload; a missing or broken file means the defaults.
/// </summary>
public sealed record Settings
{
    public string Hotkey { get; init; } = "Ctrl+Alt+Q";
    public bool CtrlAltTapReturns { get; init; } = true;
    public bool CopilotKeyReturns { get; init; } = true;
    public bool Notifications { get; init; } = true;

    /// <summary>Shortest time between reports. Phones usually negotiate a 15 ms link.</summary>
    public int ReportIntervalMs { get; init; } = 15;
    public double TouchpadSpeed { get; init; } = 7;
    public bool NaturalScroll { get; init; } = true;
    public bool TapToClick { get; init; } = true;

    public ScreenRoute Route { get; init; } = ScreenRoute.CaptureDevice;
    public string? CaptureDevice { get; init; }
    public bool Sound { get; init; } = true;
    public bool Touch { get; init; } = true;
    public bool ClickGivesControl { get; init; } = true;
    public bool TouchOutsideReturns { get; init; } = true;

    /// <summary>The capture device's black and white levels, when Automatic guesses wrong.</summary>
    public Core.PictureRange Range { get; init; } = Core.PictureRange.Auto;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string DefaultPath => Path.Combine(
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } config
            ? config
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"),
        "phonedeck", "settings.json");

    public static Settings Load(string? path = null)
    {
        try
        {
            return (JsonSerializer.Deserialize<Settings>(File.ReadAllText(path ?? DefaultPath), Json) ?? new()).Clean();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new Settings();
        }
    }

    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Replaced in one step, so the service never reads half a file.
        var temporary = path + ".new";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this, Json));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>Hand-edited values outside the useful range are pulled back into it.</summary>
    private Settings Clean() => this with
    {
        Hotkey = Core.Hotkey.Parse(Hotkey).ToString(),
        ReportIntervalMs = Math.Clamp(ReportIntervalMs, 5, 100),
        TouchpadSpeed = double.IsFinite(TouchpadSpeed) ? Math.Clamp(TouchpadSpeed, 1, 30) : 7,
    };
}

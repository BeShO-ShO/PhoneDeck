using System.Reflection;
using System.Text.RegularExpressions;

namespace PhoneDeck.Core;

/// <summary>The version the apps show, from the build (see Directory.Build.props).</summary>
public static partial class AppVersion
{
    /// <summary>Such as "1.8.0", or "1.8.0 + 3 commits (c0636cc)" between releases.</summary>
    public static string Current { get; } = Describe(
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    internal const string Development = "development build";

    /// <summary>Turns what the build recorded (a tag or "git describe") into words.</summary>
    internal static string Describe(string? recorded)
    {
        var text = recorded?.Trim() ?? "";
        // 1.0.0 is the SDK's own default: nothing told the build a version.
        if (text is "" or "1.0.0") return Development;

        var modified = text.EndsWith("-dirty", StringComparison.Ordinal);
        if (modified) text = text[..^"-dirty".Length];

        var match = DescribePattern().Match(text);
        if (match.Success)
        {
            var commits = int.Parse(match.Groups["commits"].Value);
            text = $"{match.Groups["tag"].Value} + {commits} commit{(commits == 1 ? "" : "s")} ({match.Groups["hash"].Value})";
        }

        if (text.Length > 1 && text[0] is 'v' or 'V' && char.IsDigit(text[1])) text = text[1..];
        return modified ? $"{text}, modified" : text;
    }

    // git describe: <tag>-<commits since>-g<abbreviated hash>
    [GeneratedRegex(@"^(?<tag>.+)-(?<commits>\d+)-g(?<hash>[0-9a-f]{4,40})$")]
    private static partial Regex DescribePattern();
}

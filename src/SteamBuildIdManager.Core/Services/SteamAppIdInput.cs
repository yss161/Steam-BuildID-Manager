using System.Text.RegularExpressions;

namespace SteamBuildIdManager.Core.Services;

/// <summary>
/// Accepts what users actually paste into the add-game box: a bare AppID, a Steam store link,
/// a steam:// link or a SteamDB link, and extracts the numeric AppID.
/// </summary>
public static class SteamAppIdInput
{
    private static readonly Regex[] LinkPatterns =
    [
        new(@"/app/(?<id>[0-9]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled),
        new(@"steam://rungameid/(?<id>[0-9]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled),
        new(@"steam://store/(?<id>[0-9]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled),
        new(@"steam://run/(?<id>[0-9]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled),
    ];

    public static bool TryParse(string? text, out string appId)
    {
        appId = "";
        if (string.IsNullOrWhiteSpace(text)) return false;

        var trimmed = text.Trim();
        if (trimmed.All(char.IsAsciiDigit))
            return SteamAppInfoService.TryNormalizeAppId(trimmed, out appId);

        foreach (var pattern in LinkPatterns)
        {
            var match = pattern.Match(trimmed);
            if (match.Success && SteamAppInfoService.TryNormalizeAppId(match.Groups["id"].Value, out appId))
                return true;
        }

        return false;
    }
}
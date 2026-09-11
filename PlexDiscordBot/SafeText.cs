using System.Text.RegularExpressions;

namespace PlexDiscordBot;

internal static partial class SafeText
{
    public static string Message(string value)
    {
        const int limit = 2000;
        const string suffix = "\n[truncated]";
        if (value.Length <= limit)
        {
            return value;
        }

        var length = limit - suffix.Length;
        if (char.IsHighSurrogate(value[length - 1]))
        {
            length--;
        }
        return value[..length] + suffix;
    }

    public static string RedactStreamCredentials(string value, string streamUrl)
    {
        value = value.Replace(streamUrl, "[Plex stream]", StringComparison.Ordinal);
        foreach (Match match in TokenParameter().Matches(streamUrl))
        {
            var token = match.Groups[1].Value;
            if (token.Length > 0)
            {
                value = value.Replace(token, "[redacted]", StringComparison.Ordinal)
                    .Replace(Uri.UnescapeDataString(token), "[redacted]", StringComparison.Ordinal);
            }
        }
        return TokenParameter().Replace(value, "X-Plex-Token=[redacted]");
    }

    [GeneratedRegex(@"X-Plex-Token=([^&\s""'<>]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TokenParameter();
}

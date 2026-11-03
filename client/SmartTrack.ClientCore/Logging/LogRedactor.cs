using System.Text.RegularExpressions;

namespace SmartTrack.ClientCore.Logging;

/// <summary>
/// Last line of defence against credentials reaching the log file. It masks values
/// that are labelled as sensitive; it cannot recognise an unlabelled secret, so
/// callers must still never pass passwords, tokens or connection strings to a logger.
/// </summary>
internal static partial class LogRedactor
{
    public const string Mask = "[REDACTED]";

    private const string SensitiveName =
        "password|passwd|pwd|secret|token|api[_-]?key|credential|authorization|connection[_-]?string|x-smarttrack-session";

    public static string Redact(string message, IEnumerable<KeyValuePair<string, object?>>? properties)
    {
        // Structured values whose placeholder name is sensitive, e.g. "{Password}".
        if (properties is not null)
        {
            foreach (var (name, value) in properties)
            {
                var text = value?.ToString();
                if (!string.IsNullOrEmpty(text) && name != "{OriginalFormat}" && SensitiveNameRegex().IsMatch(name))
                {
                    message = message.Replace(text, Mask, StringComparison.Ordinal);
                }
            }
        }

        // Free text: "Authorization: Bearer x", "Bearer x", "password=x", "Token: x".
        message = SessionAndPasswordRegex().Replace(message, "$1" + Mask);
        message = AuthorizationRegex().Replace(message, "$1" + Mask);
        message = BearerRegex().Replace(message, "$1" + Mask);
        return LabelledValueRegex().Replace(message, "$1" + Mask);
    }

    [GeneratedRegex(@"((?:[""']?(?:x-smarttrack-session|session[_-]token|(?:current[_-]|new[_-])?password)[""']?)\s*[:=]\s*)(?:""(?:\\.|[^""\\])*""|'[^']*'|[^\s;,]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SessionAndPasswordRegex();

    [GeneratedRegex(SensitiveName, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveNameRegex();

    [GeneratedRegex(@"(\bauthorization\s*[:=]\s*)(?:[A-Za-z]+\s+)?[^\s;,]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuthorizationRegex();

    [GeneratedRegex(@"(\bbearer\s+)[A-Za-z0-9._~+/=-]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(
        @"((?:" + "password|passwd|pwd|secret|token|api[_-]?key|credential|connection[_-]?string" + @")[\w-]*\s*[=:]\s*)(?:""[^""]*""|[^\s;,]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LabelledValueRegex();
}

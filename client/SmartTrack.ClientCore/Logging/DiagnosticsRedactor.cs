using System.Text.RegularExpressions;

namespace SmartTrack.ClientCore.Logging;

/// <summary>Export defence in depth. Only allowlisted files and settings reach this boundary.</summary>
public static partial class DiagnosticsRedactor
{
    public static string Redact(string text)
    {
        text = UserInfo().Replace(text, "$1***@");
        text = Authorization().Replace(text, "$1***");
        text = SessionAndPassword().Replace(text, "$1***");
        text = Labelled().Replace(text, "$1***");
        text = SqlPassword().Replace(text, "$1***");
        text = Bearer().Replace(text, "Bearer ***");
        text = StationKey().Replace(text, "***");
        return RandomValue().Replace(text, "***");
    }

    public static bool Sensitive(string text) => SensitiveName().IsMatch(text);

    [GeneratedRegex(@"((?:[""']?(?:x-smarttrack-session|session[_-]token|(?:current[_-]|new[_-])?password)[""']?)\s*[:=]\s*)(?:""(?:\\.|[^""\\])*""|'[^']*'|[^\r\n]*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 2000)]
    private static partial Regex SessionAndPassword();

    [GeneratedRegex(@"password|passwd|pwd|secret|token|credential|api[_-]?key|x-smarttrack-session", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 2000)]
    private static partial Regex SensitiveName();

    [GeneratedRegex(@"([a-z][a-z0-9+.-]*://)[^\s/]*@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 2000)]
    private static partial Regex UserInfo();

    [GeneratedRegex(@"((?:[""']?authorization[\\""']*)\s*[:=]\s*)(?:""(?:\\.|[^""\\])*""|'[^']*'|[^\r\n]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 2000)]
    private static partial Regex Authorization();

    // A labelled secret consumes the rest of its line, including unquoted spaces and JSON fragments.
    // Quoted multiline values are removed in full rather than leaking the continuation.
    [GeneratedRegex(@"((?:[""']?(?:password|passwd|pwd|secret|token|credential|api[_-]?key|connection[_-]?string)[\w.\\-]*[""']?)\s*[:=]\s*)(?:""(?:\\.|[^""\\])*""|'[^']*'|[^\r\n]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 2000)]
    private static partial Regex Labelled();

    [GeneratedRegex(@"\bBearer\s+[^\s,;""']+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 2000)]
    private static partial Regex Bearer();

    [GeneratedRegex(@"stv2s_[A-Za-z0-9_-]*", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 2000)]
    private static partial Regex StationKey();

    [GeneratedRegex(@"(\bpassword\s+)(?:'[^']*'|""[^""]*""|[^\s;]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 2000)]
    private static partial Regex SqlPassword();

    [GeneratedRegex(@"[A-Za-z0-9_+/-]{32,}={0,2}", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 2000)]
    private static partial Regex RandomValue();
}

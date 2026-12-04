namespace SmartTrack.ClientCore.Production;

/// <summary>
/// When the "Add fixed field" action of the Fixed Fields tab may be used, and which
/// target stays selected when the Scope or the offered targets change (Phase 1.1G-M3-0,
/// correction of the M2 P2). Pure rules: no request, no window state.
///
/// A target is only ever one the current Scope's list offers: after a Scope change
/// the previous Scope's target is never kept, so a field cannot be added to it
/// silently. The backend still decides whether the field is valid.
/// </summary>
public static class FixedFieldAddRules
{
    public static readonly IReadOnlyList<string> Scopes = ["FACTORY", "PRODUCT", "BATCH"];

    /// <summary>
    /// The target to select after the offered targets changed: the previous one if it
    /// is still offered; otherwise the only offered target; otherwise none.
    /// </summary>
    public static Guid? TargetAfterChange(IReadOnlyList<Guid> offered, Guid? previous)
    {
        ArgumentNullException.ThrowIfNull(offered);
        if (previous is { } kept && offered.Contains(kept))
        {
            return kept;
        }

        return offered.Count == 1 ? offered[0] : null;
    }

    /// <summary>
    /// Whether Add may be used: the window may edit (not running here, a Factory is
    /// selected, nothing in progress), the Scope is known, the target is one the
    /// current Scope's list offers, and the name and the value are not blank.
    /// </summary>
    public static bool CanAdd(
        bool editable, string? scope, Guid? target, IReadOnlyList<Guid> offered, string? name, string? value)
    {
        ArgumentNullException.ThrowIfNull(offered);
        return editable
               && scope is not null && Scopes.Contains(scope)
               && target is { } chosen && offered.Contains(chosen)
               && !string.IsNullOrWhiteSpace(name) && NameProblem(name) is null
               && !string.IsNullOrWhiteSpace(value);
    }

    public const int MaxNameLength = 32;

    /// <summary>The scan columns a fixed field may not be named after (backend RESERVED_FIXED_KEYS), lower case.</summary>
    public static readonly IReadOnlySet<string> ReservedNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "timestamp", "captured", "factory", "product", "batch", "barcode", "ocr", "score", "count", "result", "reasons",
    };

    /// <summary>
    /// Why the backend would refuse this fixed field name (the rule of app.domain.custom_fields: 1-32 characters, an
    /// ASCII letter or a Chinese character first, then ASCII letters, digits, Chinese characters, _ . -; not a scan
    /// column), told to the operator in Chinese; null when the name is valid or still empty.
    /// </summary>
    public static string? NameProblem(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        var text = name.Normalize(System.Text.NormalizationForm.FormC);
        var length = System.Globalization.StringInfo.ParseCombiningCharacters(text).Length;
        if (length > MaxNameLength)
        {
            return $"字段名最多 {MaxNameLength} 个字（现在 {length} 个）。";
        }

        if (text.Any(char.IsWhiteSpace))
        {
            return "字段名不能有空格。可以用 _ 或 - 代替，例如 Line_1。";
        }

        if (char.IsAsciiDigit(text[0]))
        {
            return "字段名不能用数字开头，请用英文字母或中文开头，例如 Line1、一号线。";
        }

        if (!IsAsciiLetter(text[0]) && !IsChinese(text[0]))
        {
            return $"字段名要用英文字母或中文开头，不能用“{text[0]}”开头。";
        }

        var wrong = text.Where(c => !IsAsciiLetter(c) && !char.IsAsciiDigit(c) && !IsChinese(c) && c is not ('_' or '.' or '-'))
            .Distinct().Take(3).ToList();
        if (wrong.Count > 0)
        {
            return $"字段名不能有“{string.Join(" ", wrong)}”。只能用英文字母、数字、中文和 _ . - 这三个符号。";
        }

        var key = new string(text.Select(c => c is >= 'A' and <= 'Z' ? (char)(c + 32) : c).ToArray());
        return ReservedNames.Contains(key) ? $"“{text}”是扫码记录自带的列名，不能用作字段名，请换一个名字。" : null;
    }

    private static bool IsAsciiLetter(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    // The backend's ranges: CJK Unified Ideographs and Extension A.
    private static bool IsChinese(char c) => c is >= '㐀' and <= '䶿' or >= '一' and <= '鿿';
}

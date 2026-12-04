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

    public const int MaxNameLength = 64;

    /// <summary>Whether the backend accepts this fixed field name (NameProblem finds nothing).</summary>
    public static bool IsValidName(string? name) => !string.IsNullOrEmpty(name) && NameProblem(name) is null;

    /// <summary>
    /// Why the backend would refuse this fixed field name (app.domain.custom_fields since revision 0020: free text,
    /// 1-64 characters, no space at either end, no invisible character), told to the operator in Chinese; null when
    /// the name is valid or still empty.
    /// </summary>
    public static string? NameProblem(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        string text;
        try
        {
            text = name.Normalize(System.Text.NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            return Invisible;
        }

        if (text.Trim().Length == 0)
        {
            return "字段名不能只有空格。";
        }

        var runes = new List<System.Text.Rune>();
        for (var index = 0; index < text.Length;)
        {
            if (System.Text.Rune.DecodeFromUtf16(text.AsSpan(index), out var rune, out var used) != System.Buffers.OperationStatus.Done)
            {
                return Invisible;
            }

            runes.Add(rune);
            index += used;
        }

        if (runes.Count > MaxNameLength)
        {
            return $"字段名最多 {MaxNameLength} 个字（现在 {runes.Count} 个）。";
        }

        if (text != text.Trim())
        {
            return "字段名开头和结尾不能有空格（中间可以有）。";
        }

        return runes.Any(rune => System.Text.Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.Control
                or System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.Surrogate
                or System.Globalization.UnicodeCategory.PrivateUse or System.Globalization.UnicodeCategory.OtherNotAssigned
                or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator)
            ? Invisible
            : null;
    }

    private const string Invisible = "字段名里有看不见的特殊字符（可能是从别处复制来的），请删掉后重新输入。";
}

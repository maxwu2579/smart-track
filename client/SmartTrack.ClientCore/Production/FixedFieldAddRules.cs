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
               && !string.IsNullOrWhiteSpace(name)
               && !string.IsNullOrWhiteSpace(value);
    }
}

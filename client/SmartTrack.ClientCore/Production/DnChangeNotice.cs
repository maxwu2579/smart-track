using System.Globalization;

namespace SmartTrack.ClientCore.Production;

/// <summary>
/// The Console's notice when the SAP mapping of the selected Product changes while it is shown: a new picklist file
/// (or a change by hand) gave its SAP code another DN or customer. The backend copies the mapping into each scan when it
/// is recorded, so the bottles after the change already carry the new DN; this only makes the change seen.
/// </summary>
public static class DnChangeNotice
{
    /// <summary>The notice, or null when the DN and the customer are the same as those shown.</summary>
    public static string? Describe(string? shownDn, string? shownCustomer, string? dn, string? customer, DateTimeOffset at)
    {
        if (string.Equals(shownDn, dn, StringComparison.Ordinal) && string.Equals(shownCustomer, customer, StringComparison.Ordinal))
        {
            return null;
        }

        var time = at.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        if (dn is null)
        {
            return $"{time}: this Product no longer has a DN (was {shownDn}). Bottles from now on are recorded without DN.";
        }

        var change = shownDn is null ? $"NO DN → {dn}"
            : string.Equals(shownDn, dn, StringComparison.Ordinal) ? $"DN {dn}, customer changed"
            : $"DN {shownDn} → {dn}";
        var who = shownCustomer is null || string.Equals(shownCustomer, customer, StringComparison.Ordinal)
            ? customer : $"{shownCustomer} → {customer}";
        return $"{time}: {change} · {who}. Bottles from now on are recorded with the new DN. Check that the order on the line is the new one.";
    }
}

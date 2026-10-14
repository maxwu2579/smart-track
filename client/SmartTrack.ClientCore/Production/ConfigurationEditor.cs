using System.Globalization;
using SmartTrack.ClientCore.Api;

namespace SmartTrack.ClientCore.Production;

/// <summary>
/// The operator's changes to configuration: create a Factory, a Product or a
/// Batch, and save new limits of a Product as a new profile version. Records
/// are only ever added, through the backend's existing endpoints; nothing here
/// edits or deletes one, and nothing is created that the operator did not ask for.
///
/// Whether a code, a name or a limit is acceptable is the backend's decision and
/// its refusal is passed on as text. The only thing checked here is that a limit
/// was typed as a number at all, because otherwise there is nothing to send.
///
/// A save of limits is written to the durable <see cref="ProfileSaveGuard"/> before
/// it is sent and stays there until the backend's own answer to that request
/// settles it, so that production cannot be started for that Product meanwhile
/// (owner decision). A save is sent once. Three outcomes are told apart:
///
/// - CONFIRMED: the backend answered the request with the stored version. The
///   profile is then read back, and only a successful reading ends the block.
/// - REFUSED: the backend answered the request with a refusal. Nothing was stored.
/// - UNKNOWN: no answer that settles it (no answer at all, a timeout, a server
///   error, an answer that does not fit the request). It is not sent again, and
///   nothing this client can read afterwards settles it: the version history can
///   be shown, but another client can save the same limits, so it proves neither
///   that this save was stored nor that it will not still arrive. The block stays.
/// </summary>
public sealed class ConfigurationEditor(FakeScanApiClient api, ProductionConsole console, ProfileSaveGuard saveGuard)
{
    /// <summary>Creates a Factory and, because the operator asked for it, selects it.</summary>
    public async Task<ConsoleResult> CreateFactoryAsync(string code, string name, CancellationToken cancellationToken)
    {
        if (!console.CanChangeFactory)
        {
            return ConsoleResult.Refused(
                "A Factory is not created while the Batch is locked or production is running:"
                + " the new Factory would have to be selected.");
        }

        var created = await api.CreateFactoryAsync(code, name, cancellationToken);
        if (!created.IsConfirmed)
        {
            return NotCreated("Factory", created);
        }

        var selected = await console.LoadFactoriesAsync(cancellationToken, select: created.Value!.Id);
        return selected.Ok
            ? ConsoleResult.Done($"Factory {created.Value.Code} created and selected.")
            : ConsoleResult.Done($"Factory {created.Value.Code} created. {selected.Message}");
    }

    public async Task<ConsoleResult> CreateProductAsync(string code, string name, CancellationToken cancellationToken)
    {
        if (!console.CanEditProfiles)
        {
            return ConsoleResult.Refused("Product Profiles are read-only while production is running.");
        }

        if (console.Factory is not { } factory)
        {
            return ConsoleResult.Refused("Select a Factory first.");
        }

        var created = await api.CreateProductAsync(factory.Id, code, name, cancellationToken);
        if (!created.IsConfirmed)
        {
            return NotCreated("Product", created);
        }

        await console.ReloadListsAsync(cancellationToken);
        return ConsoleResult.Done($"Product {created.Value!.Code} created. It has no Barcode Profile yet.");
    }

    /// <summary>
    /// Saves limits as the next profile version of a Product. Earlier versions are
    /// not touched. The texts are what the operator typed.
    /// </summary>
    public async Task<ConsoleResult> SaveLimitsAsync(
        Guid productId, string minimumScoreText, string expectedCountText, CancellationToken cancellationToken)
    {
        if (!console.CanEditProfiles)
        {
            return ConsoleResult.Refused("Product Profiles are read-only while production is running.");
        }

        if (!decimal.TryParse(
                minimumScoreText.Trim(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out var minimumScore))
        {
            return ConsoleResult.Refused("Not saved: Minimum Score must be a number, for example 50 or 62.5.");
        }

        if (!int.TryParse(
                expectedCountText.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture,
                out var expectedCount))
        {
            return ConsoleResult.Refused("Not saved: Expected Count must be a whole number.");
        }

        if (saveGuard.Fault is { } fault)
        {
            return ConsoleResult.Refused($"Not saved: {fault}");
        }

        if (saveGuard.For(productId) is { } unsettled)
        {
            return ConsoleResult.Refused(unsettled.State == ProfileSaveState.InFlight
                ? "Not saved: a save for this Product is already in progress."
                : "Not saved: an earlier save for this Product is not settled. No further save is sent for it.");
        }

        // What the backend has now. Shown later as information; it settles nothing.
        var before = await api.GetProfileVersionsAsync(productId, cancellationToken);
        if (!before.IsConfirmed)
        {
            return ConsoleResult.Refused($"Not saved: the current versions could not be read. {before.Message}");
        }

        var code = console.Products.FirstOrDefault(product => product.Id == productId)?.Code ?? "";
        var baseline = before.Value!.Items.Count == 0 ? 0 : before.Value.Items.Max(version => version.VersionNumber);
        // Written to the durable record first. If that fails, nothing is sent.
        var registered = console.BeginProfileSave(productId, code, minimumScore, expectedCount, baseline);
        if (!registered.Ok)
        {
            return registered;
        }

        ApiResult<BarcodeProfileVersionResponse> created;
        try
        {
            created = await api.CreateProfileVersionAsync(productId, minimumScore, expectedCount, cancellationToken);
        }
        catch
        {
            // The window is closing, or something unexpected: the outcome is not known.
            saveGuard.MarkUnknown(productId);
            throw;
        }

        if (created.Outcome == ApiOutcome.Refused)
        {
            // REFUSED by the backend's own answer to this request: nothing was
            // stored. The display is read again so that it shows what the backend has.
            var cleared = saveGuard.Clear(productId);
            if (console.Product?.Id == productId)
            {
                await console.RefreshProfileAsync(cancellationToken);
            }

            var refusal = NotCreated("profile version", created);
            return cleared.Ok ? refusal : ConsoleResult.Refused($"{refusal.Message} {cleared.Message}");
        }

        // CONFIRMED only when the answer to this request is a version of this
        // Product, newer than what existed before, carrying what was sent.
        if (created.Value is not { } stored
            || stored.ProductId != productId
            || stored.VersionNumber <= baseline
            || stored.MinCameraScore != minimumScore
            || stored.ExpectedCameraCount != expectedCount)
        {
            saveGuard.MarkUnknown(productId);
            return ConsoleResult.Refused(
                $"It is NOT KNOWN whether the limits (Minimum Score {minimumScore.ToString(CultureInfo.InvariantCulture)},"
                + $" Expected Count {expectedCount.ToString(CultureInfo.InvariantCulture)}) were saved;"
                + $" it was not sent a second time. {created.Message} The outcome cannot be established from this"
                + " client. Production cannot be started for this Product, and no further save is sent for it.");
        }

        // Stored. Start stays blocked until the profile was read back successfully.
        saveGuard.MarkRefreshRequired(productId, stored.VersionNumber);
        console.ApplyConfirmedProfile(stored);
        var readBack = await ReadBackAsync(productId, stored.VersionNumber, cancellationToken);
        var summary =
            $"Saved as version {stored.VersionNumber}: Minimum Score {stored.MinCameraScore},"
            + $" Expected Count {stored.ExpectedCameraCount}. Earlier versions are unchanged.";
        return readBack.Ok ? ConsoleResult.Done(summary) : ConsoleResult.Refused($"{summary} BUT: {readBack.Message}");
    }

    /// <summary>
    /// Reads the profile of a Product with an unsettled save from the backend.
    ///
    /// For a save the backend confirmed, this is the reading that is still owed:
    /// when it succeeds the block ends. For a save whose outcome is unknown it is
    /// information only. It never ends the block and never says whether the save
    /// was stored. Nothing is sent again.
    /// </summary>
    public async Task<ConsoleResult> ReadBackendProfileAsync(Guid productId, CancellationToken cancellationToken)
    {
        if (saveGuard.For(productId) is not { } save)
        {
            return ConsoleResult.Refused("There is no unsettled save for this Product.");
        }

        if (save.State == ProfileSaveState.InFlight)
        {
            return ConsoleResult.Refused("The save is still in progress.");
        }

        if (save.State == ProfileSaveState.RefreshRequired && save.ConfirmedVersion is { } confirmed)
        {
            return await ReadBackAsync(productId, confirmed, cancellationToken);
        }

        var versions = await api.GetProfileVersionsAsync(productId, cancellationToken);
        if (!versions.IsConfirmed)
        {
            return ConsoleResult.Refused($"The versions could not be read. {versions.Message} Start stays blocked.");
        }

        var newest = versions.Value!.Items.MaxBy(version => version.VersionNumber);
        var sent = $"Minimum Score {save.MinimumScore.ToString(CultureInfo.InvariantCulture)}, Expected Count"
            + $" {save.ExpectedCount.ToString(CultureInfo.InvariantCulture)}";
        var now = newest is null
            ? "no version"
            : $"version {newest.VersionNumber} (Minimum Score {newest.MinCameraScore.ToString(CultureInfo.InvariantCulture)},"
              + $" Expected Count {newest.ExpectedCameraCount.ToString(CultureInfo.InvariantCulture)})";
        // Refused, because nothing was settled: this is information, not a result.
        return ConsoleResult.Refused(
            $"INFORMATION ONLY. The backend's newest profile is {now}; before the save it was"
            + $" {(save.BaselineVersion == 0 ? "no version" : "version " + save.BaselineVersion.ToString(CultureInfo.InvariantCulture))}."
            + $" The save sent {sent}. This does not show whether that save was stored: another client can have saved"
            + " the same limits, and the save can still arrive. The outcome stays UNKNOWN and Start stays blocked.");
    }

    // The reading owed after a confirmed save. Only its success ends the block.
    private async Task<ConsoleResult> ReadBackAsync(Guid productId, int confirmedVersion, CancellationToken cancellationToken)
    {
        var profile = await api.GetCurrentProfileAsync(productId, cancellationToken);
        if (!profile.IsConfirmed || profile.Value!.ProductId != productId || profile.Value.VersionNumber < confirmedVersion)
        {
            return ConsoleResult.Refused(
                "The profile could not be read back from the backend"
                + (profile.IsConfirmed ? " (it answered with an older version)." : $". {profile.Message}")
                + " Start stays blocked for this Product until Read backend profile succeeds.");
        }

        console.ApplyConfirmedProfile(profile.Value);
        if (console.Product?.Id == productId)
        {
            await console.RefreshProfileAsync(cancellationToken);
        }

        var cleared = saveGuard.Clear(productId);
        return cleared.Ok
            ? ConsoleResult.Done(
                $"The backend's profile was read back: version {profile.Value.VersionNumber} is in force."
                + " Start is available again for this Product.")
            : cleared;
    }

    public async Task<ConsoleResult> CreateBatchAsync(string code, CancellationToken cancellationToken)
    {
        if (console.Factory is not { } factory)
        {
            return ConsoleResult.Refused("Select a Factory first.");
        }

        var created = await api.CreateBatchAsync(factory.Id, code, cancellationToken);
        if (!created.IsConfirmed)
        {
            return NotCreated("Batch", created);
        }

        // The list is read again; the Console's selection and its lock are not touched.
        await console.ReloadListsAsync(cancellationToken);
        return ConsoleResult.Done($"Batch {created.Value!.Code} created.");
    }

    /// <summary>Associates a Product with a Batch, or confirms the association. Safe to repeat.</summary>
    public async Task<ConsoleResult> AssociateAsync(Guid batchId, Guid productId, CancellationToken cancellationToken)
    {
        var association = await api.AssociateProductWithBatchAsync(batchId, productId, cancellationToken);
        if (!association.IsConfirmed)
        {
            return ConsoleResult.Refused($"Not associated. {association.Message}");
        }

        return ConsoleResult.Done(
            association.StatusCode == 201 ? "Product associated with the Batch." : "The association already existed.");
    }

    private static ConsoleResult NotCreated<T>(string what, ApiResult<T> result)
        where T : class =>
        ConsoleResult.Refused(result.Outcome == ApiOutcome.Refused
            ? $"The {what} was not created. {result.Message}"
            : $"It is NOT KNOWN whether the {what} was created. {result.Message}"
              + " Reload the list before trying again; it was not sent a second time.");
}

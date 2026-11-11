using Microsoft.Extensions.Logging;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.ClientCore.Production;

/// <summary>Whether an operator action was carried out, with text that is safe to display.</summary>
public sealed record ConsoleResult(bool Ok, string Message)
{
    public static ConsoleResult Done(string message = "") => new(true, message);

    public static ConsoleResult Refused(string message) => new(false, message);
}

/// <summary>What is known about the limits of the selected Product.</summary>
public enum ProfileState
{
    /// <summary>No Product is selected.</summary>
    None,

    /// <summary>Being read from the backend.</summary>
    Loading,

    /// <summary>The backend returned the version in force.</summary>
    Loaded,

    /// <summary>The Product has no profile version. Production cannot start with it.</summary>
    NotConfigured,

    /// <summary>The backend could not be asked. Nothing is assumed in its place.</summary>
    Unknown,
}

/// <summary>What this window has shown since the last Start. A display aid, not a stored record.</summary>
public sealed record ConsoleCounters(int Pass, int Red, int NoRead, int Fault, int Unconfirmed)
{
    public static ConsoleCounters Zero { get; } = new(0, 0, 0, 0, 0);

    public int Total => Pass + Red + NoRead + Fault + Unconfirmed;
}

/// <summary>
/// One scan with the context it was emitted under. Immutable: Stop, Unlock and
/// later selections never change the Product or the Batch of a scan that exists.
/// </summary>
/// <param name="Session">The number of the production session that emitted it.</param>
/// <param name="DisplayedProfile">The limits the Console displayed at that moment.</param>
public sealed record ConsoleScan(
    ScanObservation Observation,
    int Session,
    ProductResponse Product,
    BatchResponse Batch,
    BarcodeProfileVersionResponse DisplayedProfile);

/// <param name="FromEarlierSession">
/// The result arrived after its session ended and another one began. It is shown
/// and, when RED, dispatched as usual, but it is not counted in the new session.
/// </param>
/// <param name="LimitsNotice">Set when the backend applied limits other than the displayed ones.</param>
/// <summary>A Camera line on the Console: a scan to process, or an input fault (Phase 1.1G-M1).</summary>
public sealed record ConsoleEmission(ConsoleScan? Scan, InputFault? Fault);

public sealed record ConsoleScanResult(
    ConsoleScan Scan, ScanOutcome Outcome, bool FromEarlierSession, string? LimitsNotice);

/// <summary>
/// The operator's production context and its three states:
///
/// - not started, Batch unlocked (also the state after every start of the application);
/// - not started, Batch locked;
/// - running, Batch locked.
///
/// Everything here is local to this window and held in memory. Locking sends
/// nothing to the backend and gives the Batch no state there; nothing is written
/// to disk, so a restart begins unlocked and not started.
///
/// It decides nothing about a scan. It supplies the Product and the Batch of a
/// scan, taken at the moment the scan is emitted, and hands the scan to the one
/// existing scan flow (<see cref="ScanProcessor"/>). The limits it holds are for
/// display; the backend applies its own.
///
/// Meant to be driven by one window. Selections and Start are refused while
/// another Start is in progress, and an answer that arrives after the operator
/// has selected something else is discarded instead of overriding the selection.
///
/// Limits on display only ever move forward. An answer about the limits is
/// applied when it belongs to the Product that is selected now, when no later
/// request about that Product was applied before it, and when it does not carry
/// a lower version than the one already confirmed for that same Product.
/// Versions of different Products are never compared. Selecting a Batch has no
/// part in this.
///
/// Start is refused while a save of limits sent by this client for the selected
/// Product is not settled (owner decision). That record is durable and belongs
/// to <see cref="ProfileSaveGuard"/>; this class only asks it.
/// </summary>
public sealed class ProductionConsole
{
    private readonly FakeScanApiClient api;
    private readonly FakeCamera camera;
    private readonly ScanProcessor processor;
    private readonly ProfileSaveGuard saveGuard;
    private readonly AuditReporter? audit;
    private readonly LicenseMonitor? license;

    private readonly Microsoft.Extensions.Logging.ILogger<ProductionConsole> _logger;

    public ProductionConsole(
        FakeScanApiClient api, FakeCamera camera, ScanProcessor processor, ProfileSaveGuard saveGuard,
        Microsoft.Extensions.Logging.ILogger<ProductionConsole>? logger = null, AuditReporter? audit = null,
        LicenseMonitor? license = null)
    {
        this.api = api;
        this.camera = camera;
        this.processor = processor;
        this.saveGuard = saveGuard;
        this.audit = audit;
        this.license = license;
        if (license is not null)
        {
            license.Changed += (_, _) => OnChanged();
        }
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<ProductionConsole>.Instance;
        // What blocks Start can change without anything else changing here.
        saveGuard.Changed += (_, _) => OnChanged();
    }

    private readonly object _gate = new();
    private IReadOnlyList<FactoryResponse> _factories = [];
    private IReadOnlyList<ProductResponse> _products = [];
    private IReadOnlyList<BatchResponse> _batches = [];
    private FactoryResponse? _factory;
    private ProductResponse? _product;
    private BatchResponse? _batch;
    private (Guid BatchId, string Extra)? _carton;
    private BarcodeProfileVersionResponse? _profile;
    private ProfileState _profileState = ProfileState.None;
    private string _profileMessage = "";
    private bool _factoriesLoaded;
    private bool _locked;
    private bool _running;
    private bool _starting;
    private int _session;
    // Scans in ProcessAsync (submission and, for a RED, its one dispatch), also after Stop. A manual PLC test waits for 0.
    private int _processing;
    // A manual PLC test holds the stopped state: Start is refused until it ends.
    private bool _plcTest;
    private ConsoleCounters _counters = ConsoleCounters.Zero;
    private string? _limitsNotice;
    // Incremented by every change of the Factory or Product selection. An answer
    // belongs to the selection that asked for it only while this number is unchanged.
    private int _epoch;
    // Incremented when the selected Product changes. An answer about limits is
    // for the Product selected now only while this number is unchanged.
    private int _productEpoch;
    // Requests about the limits of the selected Product are numbered in the order
    // they are sent; an answer to an earlier one never follows a later one.
    private int _profileReadsSent;
    private int _profileReadApplied;

    /// <summary>Raised after any change of what the window should show. Any thread.</summary>
    public event EventHandler? Changed;

    public IReadOnlyList<FactoryResponse> Factories { get { lock (_gate) { return _factories; } } }

    public IReadOnlyList<ProductResponse> Products { get { lock (_gate) { return _products; } } }

    public IReadOnlyList<BatchResponse> Batches { get { lock (_gate) { return _batches; } } }

    /// <summary>False until the Factory list was read from the backend once.</summary>
    public bool FactoriesLoaded { get { lock (_gate) { return _factoriesLoaded; } } }

    public FactoryResponse? Factory { get { lock (_gate) { return _factory; } } }

    public ProductResponse? Product { get { lock (_gate) { return _product; } } }

    public BatchResponse? Batch { get { lock (_gate) { return _batch; } } }

    /// <summary>The limits to display for the selected Product, when the backend returned them.</summary>
    public BarcodeProfileVersionResponse? Profile { get { lock (_gate) { return _profile; } } }

    public ProfileState ProfileState { get { lock (_gate) { return _profileState; } } }

    public string ProfileMessage { get { lock (_gate) { return _profileMessage; } } }

    public bool IsBatchLocked { get { lock (_gate) { return _locked; } } }

    public bool IsRunning { get { lock (_gate) { return _running; } } }

    public bool IsStarting { get { lock (_gate) { return _starting; } } }

    /// <summary>0 before the first Start; then the number of the current or last session.</summary>
    public int Session { get { lock (_gate) { return _session; } } }

    public ConsoleCounters Counters { get { lock (_gate) { return _counters; } } }

    /// <summary>The last difference between displayed and applied limits, until the next Start.</summary>
    public string? LimitsNotice { get { lock (_gate) { return _limitsNotice; } } }

    public bool CanChangeFactory { get { lock (_gate) { return !_locked && !_running && !_starting; } } }

    public bool CanChangeProduct { get { lock (_gate) { return !_running && !_starting; } } }

    public bool CanChangeBatch { get { lock (_gate) { return !_locked && !_running && !_starting; } } }

    public bool CanLockBatch { get { lock (_gate) { return !_locked && !_running && !_starting && _batch is not null; } } }

    public bool CanUnlockBatch { get { lock (_gate) { return _locked && !_running && !_starting; } } }

    /// <summary>Product Profile editing is read-only while this window runs production.</summary>
    public bool CanEditProfiles { get { lock (_gate) { return !_running && !_starting; } } }

    public bool CanEmit { get { lock (_gate) { return _running; } } }

    /// <summary>Why Start is unavailable now, or null when it may be pressed.</summary>
    public string? StartBlocker
    {
        get
        {
            lock (_gate)
            {
                return _running ? "Production is running."
                    : _starting ? "Start is in progress."
                    : _plcTest ? "A manual PLC test is running (Settings › PLC)."
                    : _factory is null ? "Select a Factory."
                    : _product is null ? "Select a Product."
                    : SaveBlocker() is { } save ? save
                    : _profileState == ProfileState.NotConfigured ? "The Product has no Barcode Profile."
                    : _batch is null ? "Select a Batch."
                    : !_locked ? "Lock Batch first. Start never locks the Batch."
                    : LicenseMonitor.StartBlock(license?.Status);
            }
        }
    }

    /// <summary>
    /// Why a manual PLC test may not run now, or null: production must be fully stopped (not running, not starting)
    /// and no scan may still be in its flow (a RED emitted before Stop still dispatches).
    /// </summary>
    public string? PlcTestBlocker
    {
        get
        {
            lock (_gate)
            {
                return PlcTestBlockerLocked();
            }
        }
    }

    private string? PlcTestBlockerLocked() =>
        _running ? "production is running; Stop Production first."
        : _starting ? "production is starting."
        : _processing > 0 ? $"{_processing} scan(s) are still being processed (a Reject may still be dispatched); wait until they finish."
        : _plcTest ? "a PLC test is running."
        : null;

    /// <summary>
    /// Reserves the stopped state for one manual PLC test: true when production is fully stopped and no scan is in its
    /// flow; Start is then refused until <see cref="EndPlcTest"/>. Otherwise false with the reason.
    /// </summary>
    public bool TryBeginPlcTest(out string? reason)
    {
        lock (_gate)
        {
            reason = PlcTestBlockerLocked();
            if (reason is not null)
            {
                return false;
            }

            _plcTest = true;
        }

        OnChanged();
        return true;
    }

    public void EndPlcTest()
    {
        lock (_gate)
        {
            _plcTest = false;
        }

        OnChanged();
    }

    // --- Factory ----------------------------------------------------------------

    /// <summary>
    /// Reads the Factory list. A Factory is selected only when the caller names
    /// one (a Factory the operator just created), when the selected one still
    /// exists, or when exactly one exists. Several Factories and none selected
    /// stay that way: the operator chooses.
    /// </summary>
    public async Task<ConsoleResult> LoadFactoriesAsync(CancellationToken cancellationToken, Guid? select = null)
    {
        int epoch;
        lock (_gate)
        {
            if (_locked || _running || _starting)
            {
                return ConsoleResult.Refused("The Factory list is not reloaded while the Batch is locked.");
            }

            epoch = _epoch;
        }

        var factories = await api.GetFactoriesAsync(cancellationToken);
        Guid? target;
        var unchanged = false;
        lock (_gate)
        {
            if (epoch != _epoch || _locked || _running || _starting)
            {
                return ConsoleResult.Refused("Superseded by a newer selection; the answer was discarded.");
            }

            if (!factories.IsConfirmed)
            {
                return ConsoleResult.Refused($"The Factories could not be read. {factories.Message}");
            }

            _factories = factories.Value!.Items;
            _factoriesLoaded = true;
            target = select is { } wanted && _factories.Any(f => f.Id == wanted) ? wanted
                : _factory is { } current && _factories.Any(f => f.Id == current.Id) ? current.Id
                : _factories.Count == 1 ? _factories[0].Id
                : null;
            if (target is null)
            {
                ClearFactory();
            }
            else if (_factory?.Id == target)
            {
                unchanged = true;
            }
        }

        if (unchanged)
        {
            return Notify(ConsoleResult.Done());
        }

        if (target is { } id)
        {
            return await SelectFactoryAsync(id, cancellationToken);
        }

        OnChanged();
        return ConsoleResult.Done(
            Factories.Count == 0
                ? "No Factory exists. Create one in Product Profiles."
                : "Several Factories exist. Select one.");
    }

    public async Task<ConsoleResult> SelectFactoryAsync(Guid factoryId, CancellationToken cancellationToken)
    {
        int epoch;
        lock (_gate)
        {
            if (_locked)
            {
                return ConsoleResult.Refused("The Batch is locked. Unlock Batch before changing the Factory.");
            }

            if (_running || _starting)
            {
                return ConsoleResult.Refused("The Factory cannot change while production is running.");
            }

            if (_factories.FirstOrDefault(f => f.Id == factoryId) is not { } factory)
            {
                return ConsoleResult.Refused("That Factory is not in the list read from the backend.");
            }

            ClearFactory();
            _factory = factory;
            epoch = ++_epoch;
        }

        OnChanged();
        var products = await api.GetProductsAsync(factoryId, cancellationToken);
        var batches = await api.GetBatchesAsync(factoryId, cancellationToken);
        lock (_gate)
        {
            if (epoch != _epoch)
            {
                return ConsoleResult.Refused("Superseded by a newer selection; the answer was discarded.");
            }

            if (products.IsConfirmed && batches.IsConfirmed)
            {
                _products = products.Value!.Items;
                _batches = batches.Value!.Items;
            }
        }

        return Notify(products.IsConfirmed && batches.IsConfirmed
            ? ConsoleResult.Done()
            : ConsoleResult.Refused(
                "The Products and Batches of the Factory could not be read. "
                + (products.IsConfirmed ? batches.Message : products.Message)));
    }

    /// <summary>
    /// Reads the Products and Batches of the selected Factory again, after one
    /// was created. Selections are kept; nothing is selected or deselected here.
    /// </summary>
    public async Task<ConsoleResult> ReloadListsAsync(CancellationToken cancellationToken)
    {
        Guid factoryId;
        lock (_gate)
        {
            if (_factory is null)
            {
                return ConsoleResult.Refused("Select a Factory.");
            }

            factoryId = _factory.Id;
        }

        var products = await api.GetProductsAsync(factoryId, cancellationToken);
        var batches = await api.GetBatchesAsync(factoryId, cancellationToken);
        lock (_gate)
        {
            if (_factory?.Id != factoryId)
            {
                return ConsoleResult.Refused("Superseded by a newer selection; the answer was discarded.");
            }

            if (!products.IsConfirmed || !batches.IsConfirmed)
            {
                return ConsoleResult.Refused(
                    $"The lists could not be read. {(products.IsConfirmed ? batches.Message : products.Message)}");
            }

            _products = products.Value!.Items;
            _batches = batches.Value!.Items;
        }

        return Notify(ConsoleResult.Done());
    }

    // --- Product ----------------------------------------------------------------

    public async Task<ConsoleResult> SelectProductAsync(Guid? productId, CancellationToken cancellationToken)
    {
        int epoch;
        int read;
        ProductResponse? product;
        lock (_gate)
        {
            if (_running || _starting)
            {
                return ConsoleResult.Refused("The Product is fixed while production is running. Stop Production first.");
            }

            product = productId is { } id ? _products.FirstOrDefault(p => p.Id == id) : null;
            if (productId is not null && product is null)
            {
                return ConsoleResult.Refused("That Product does not belong to the selected Factory.");
            }

            _product = product;
            _profile = null;
            _profileMessage = "";
            _profileState = product is null ? ProfileState.None : ProfileState.Loading;
            _epoch++;
            _productEpoch++;
            _profileReadApplied = _profileReadsSent;
            (epoch, read) = (_productEpoch, ++_profileReadsSent);
        }

        OnChanged();
        if (product is null)
        {
            return ConsoleResult.Done();
        }

        var profile = await api.GetCurrentProfileAsync(product.Id, cancellationToken);
        lock (_gate)
        {
            // Only another Product (or Factory) selection makes this answer out of
            // date. Selecting a Batch meanwhile does not.
            if (epoch != _productEpoch)
            {
                return ConsoleResult.Refused("Superseded by a newer selection; the answer was discarded.");
            }

            ApplyProfile(profile, read);
        }

        return Notify(ProfileResult());
    }

    /// <summary>Reads the limits of the selected Product again. The selection is not changed.</summary>
    public async Task<ConsoleResult> RefreshProfileAsync(CancellationToken cancellationToken)
    {
        int epoch;
        int read;
        Guid productId;
        lock (_gate)
        {
            if (_product is null)
            {
                return ConsoleResult.Refused("Select a Product.");
            }

            productId = _product.Id;
            (epoch, read) = (_productEpoch, ++_profileReadsSent);
        }

        var profile = await api.GetCurrentProfileAsync(productId, cancellationToken);
        lock (_gate)
        {
            if (epoch != _productEpoch || _product?.Id != productId)
            {
                return ConsoleResult.Refused("Superseded by a newer selection; the answer was discarded.");
            }

            ApplyProfile(profile, read);
        }

        return Notify(ProfileResult());
    }

    // --- saves of limits sent by this window ------------------------------------------

    /// <summary>
    /// Registers a save of limits before it is sent, in the durable record. Refused
    /// while production is running or starting, while an earlier save for the same
    /// Product is not settled, and when the record cannot be written: then the
    /// request must not be sent. Start and this registration exclude each other.
    /// </summary>
    internal ConsoleResult BeginProfileSave(
        Guid productId, string productCode, decimal minimumScore, int expectedCount, int baselineVersion)
    {
        lock (_gate)
        {
            if (_running || _starting)
            {
                return ConsoleResult.Refused("Product Profiles are read-only while production is running.");
            }

            return saveGuard.TryBegin(productId, productCode, minimumScore, expectedCount, baselineVersion);
        }
    }

    /// <summary>
    /// Applies a profile version that the backend itself returned for a save.
    /// Subject to the same rules as any answer: the selected Product only, and
    /// never a lower version over a higher one.
    /// </summary>
    internal void ApplyConfirmedProfile(BarcodeProfileVersionResponse profile)
    {
        lock (_gate)
        {
            if (_product?.Id != profile.ProductId || (_profile is { } shown && shown.ProductId == profile.ProductId
                && shown.VersionNumber >= profile.VersionNumber))
            {
                return;
            }

            (_profile, _profileState, _profileMessage) = (profile, ProfileState.Loaded, "");
        }

        OnChanged();
    }

    // --- Batch and its selection lock -------------------------------------------

    public ConsoleResult SelectBatch(Guid? batchId)
    {
        lock (_gate)
        {
            if (_locked)
            {
                return ConsoleResult.Refused("The Batch is locked. Unlock Batch before selecting another one.");
            }

            if (_running || _starting)
            {
                return ConsoleResult.Refused("The Batch cannot change while production is running.");
            }

            var batch = batchId is { } id ? _batches.FirstOrDefault(b => b.Id == id) : null;
            if (batchId is not null && batch is null)
            {
                return ConsoleResult.Refused("That Batch does not belong to the selected Factory.");
            }

            // A Batch selection invalidates nothing that is being read: the
            // lists and the limits belong to the Factory and the Product.
            _batch = batch;
            if (batch?.Id != _carton?.BatchId)
            {
                _carton = null;
            }
        }

        return Notify(ConsoleResult.Done());
    }

    /// <summary>
    /// Freezes the Batch selection of this window. Local only: nothing is sent to
    /// the backend, the Batch gets no state, and scanning is not affected.
    /// </summary>
    public ConsoleResult LockBatch()
    {
        lock (_gate)
        {
            if (_starting)
            {
                return ConsoleResult.Refused("Start is in progress.");
            }

            if (_locked)
            {
                return ConsoleResult.Refused("The Batch is already locked.");
            }

            if (_batch is null)
            {
                return ConsoleResult.Refused("Select a Batch before locking.");
            }

            _locked = true;
        }

        return Notify(ConsoleResult.Done("Batch selection locked in this window."));
    }

    /// <summary>
    /// The carton barcode the selected Batch came from (Leschaco): its last 7 digits are sent with every scan of
    /// that Batch. Forgotten as soon as another Batch (or Factory) is selected.
    /// </summary>
    public ConsoleResult SetCarton(Guid batchId, string extra)
    {
        if (extra is not { Length: 7 } || !extra.All(char.IsAsciiDigit))
        {
            return ConsoleResult.Refused("The carton digits are not valid.");
        }

        lock (_gate)
        {
            if (_batch?.Id != batchId)
            {
                return ConsoleResult.Refused("The Batch changed.");
            }

            _carton = (batchId, extra);
        }

        return Notify(ConsoleResult.Done());
    }

    /// <summary>The last 7 digits of the carton the selected Batch came from, or null.</summary>
    public string? CartonExtra { get { lock (_gate) { return CartonExtraLocked(); } } }

    private string? CartonExtraLocked() => _carton is { } carton && carton.BatchId == _batch?.Id ? carton.Extra : null;

    /// <summary>Raised after a Batch was unlocked, with its Factory and Batch (the automatic export queues it).</summary>
    public event EventHandler<(Guid FactoryId, Guid BatchId)>? BatchUnlocked;

    /// <param name="confirmed">The operator's explicit confirmation. Without it nothing is unlocked.</param>
    public ConsoleResult UnlockBatch(bool confirmed)
    {
        (Guid FactoryId, Guid BatchId)? unlocked = null;
        lock (_gate)
        {
            if (_running || _starting)
            {
                return ConsoleResult.Refused("Unlock Batch is not available while production is running. Stop Production first.");
            }

            if (!_locked)
            {
                return ConsoleResult.Refused("The Batch is not locked.");
            }

            if (!confirmed)
            {
                return ConsoleResult.Refused("Unlock was not confirmed. The Batch stays locked.");
            }

            _locked = false;
            if (_factory is not null && _batch is not null)
            {
                unlocked = (_factory.Id, _batch.Id);
            }
        }

        var result = Notify(ConsoleResult.Done("Batch selection unlocked."));
        if (unlocked is { } done)
        {
            try
            {
                BatchUnlocked?.Invoke(this, done);
            }
            catch (Exception ex)
            {
                // A subscriber (the export request) never changes the unlock.
                _logger.LogWarning("Batch unlocked handler failed: {Type}", ex.GetType().Name);
            }
        }

        return result;
    }

    // --- Start and Stop -----------------------------------------------------------

    /// <summary>
    /// Starts a production session, after the backend confirmed every part of the
    /// context: the Product and the Batch belong to the Factory, the Product has a
    /// profile, and the two are associated (created or already there). Anything
    /// unconfirmed leaves production not started. Start never locks the Batch.
    /// </summary>
    public async Task<ConsoleResult> StartAsync(CancellationToken cancellationToken)
    {
        var result = await StartCoreAsync(cancellationToken);
        _logger.Log(result.Ok ? Microsoft.Extensions.Logging.LogLevel.Information : Microsoft.Extensions.Logging.LogLevel.Warning,
            "Production Start {Outcome}. Session={Session} Product={Product} Batch={Batch} Reason={Reason}",
            result.Ok ? "accepted" : "refused", Session, Product?.Code, Batch?.Code, result.Message);
        return result;
    }

    private async Task<ConsoleResult> StartCoreAsync(CancellationToken cancellationToken)
    {
        FactoryResponse factory;
        ProductResponse product;
        BatchResponse batch;
        int epoch;
        int read;
        lock (_gate)
        {
            if (_running)
            {
                return ConsoleResult.Refused("Production is already running.");
            }

            if (_starting)
            {
                return ConsoleResult.Refused("Start is already in progress.");
            }

            if (_plcTest)
            {
                return ConsoleResult.Refused("Production not started: a manual PLC test is running (Settings › PLC).");
            }

            if (_factory is null)
            {
                return ConsoleResult.Refused("Production not started: select a Factory.");
            }

            if (_product is null)
            {
                return ConsoleResult.Refused("Production not started: select a Product.");
            }

            if (_batch is null)
            {
                return ConsoleResult.Refused("Production not started: select a Batch.");
            }

            if (SaveBlocker() is { } save)
            {
                return ConsoleResult.Refused($"Production not started: {save}");
            }

            if (!_locked)
            {
                return ConsoleResult.Refused(
                    "Production not started: Lock Batch first. Start never locks the Batch.");
            }

            (factory, product, batch, epoch) = (_factory, _product, _batch, _epoch);
            read = ++_profileReadsSent;
            _starting = true;
        }

        OnChanged();
        try
        {
            if (license is not null)
            {
                var checkedLicense = await license.RefreshAsync(cancellationToken);
                var currentLicense = license.Status;
                if (!checkedLicense && currentLicense?.Enforced == true)
                {
                    return ConsoleResult.Refused("The license could not be checked. Try again.");
                }
                if (LicenseMonitor.StartBlock(currentLicense) is { } blocker)
                {
                    return ConsoleResult.Refused(blocker);
                }
            }
            var refusal = await VerifyAsync(factory, product, batch, cancellationToken);
            int startedSession;
            lock (_gate)
            {
                if (refusal.Problem is { } problem)
                {
                    return ConsoleResult.Refused($"Production not started: {problem}");
                }

                if (epoch != _epoch || !_locked)
                {
                    return ConsoleResult.Refused("Production not started: the context changed while it was verified.");
                }

                // Start's own reading of the limits is an answer like any other:
                // it does not replace a newer version that is already on display.
                ApplyConfirmed(refusal.Profile!, read);
                _limitsNotice = null;
                _counters = ConsoleCounters.Zero;
                _session++;
                _running = true;
                startedSession = _session;
            }

            audit?.ReportProductionStarted(factory.Id, product.Code, batch.Code, startedSession);
            return ConsoleResult.Done("Production started in this window.");
        }
        finally
        {
            lock (_gate)
            {
                _starting = false;
            }

            OnChanged();
        }
    }

    /// <summary>
    /// Ends the scanning session of this window. No
    /// equipment is stopped, and a scan that was already emitted finishes its flow.
    /// The Batch stays locked.
    /// </summary>
    public ConsoleResult Stop()
    {
        Guid factoryId;
        string? productCode, batchCode;
        int stoppedSession;
        lock (_gate)
        {
            if (!_running)
            {
                return ConsoleResult.Refused("Production is not running.");
            }

            _running = false;
            factoryId = _factory!.Id;
            productCode = _product?.Code;
            batchCode = _batch?.Code;
            stoppedSession = _session;
            _logger.LogInformation("Production Stop. Session={Session} Product={Product} Batch={Batch}",
                _session, _product?.Code, _batch?.Code);
        }

        audit?.ReportProductionStopped(factoryId, productCode, batchCode, stoppedSession);
        return Notify(ConsoleResult.Done(
            "Production stopped in this window. No equipment was stopped. The Batch stays locked."));
    }

    // --- Scans ------------------------------------------------------------------

    /// <summary>
    /// A new scan under the context of this moment, or null when production is
    /// not running. The scan is never given a guessed or earlier Product.
    /// </summary>
    public ConsoleScan? Emit(string barcode, decimal cameraScore, int cameraCount)
    {
        lock (_gate)
        {
            if (!_running || _product is null || _batch is null || _profile is null)
            {
                return null;
            }

            var observation = camera.EmitScan(
                new FakeTestContext(_product.Id, _batch.Id), barcode, cameraScore, cameraCount) with { CartonExtra = CartonExtraLocked() };
            return new(observation, _session, _product, _batch, _profile);
        }
    }

    /// <summary>
    /// A synthetic Camera line (Phase 1.1G-M1) under the context of this moment.
    /// Null when production is not running. A line whose core (OCR, Score, Count)
    /// cannot be read is an input fault: counted, shown, never submitted. Extra
    /// fields never change the scan: a Camera field called "Batch" is text only,
    /// and the scan is always submitted for the Console's own Product and Batch.
    /// </summary>
    public ConsoleEmission? EmitFrame(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        ConsoleEmission emission;
        lock (_gate)
        {
            if (!_running || _product is null || _batch is null || _profile is null)
            {
                return null;
            }

            var emitted = camera.EmitFrame(new FakeTestContext(_product.Id, _batch.Id), line);
            if (emitted.Fault is { } fault)
            {
                _counters = _counters with { Fault = _counters.Fault + 1 };
                emission = new(null, fault);
            }
            else
            {
                emission = new(new(emitted.Observation! with { CartonExtra = CartonExtraLocked() }, _session, _product, _batch, _profile), null);
            }
        }

        if (emission.Fault is not null)
        {
            _logger.LogWarning("Camera input FAULT Kind={Kind}", emission.Fault.Kind);
            OnChanged();
        }

        return emission;
    }

    /// <summary>
    /// A frame received from the real Camera adapter (Phase 2, development), under the
    /// context of this moment. The same rules as <see cref="EmitFrame"/>: null when
    /// production is not running (the frame is not a scan of any Product and is not
    /// submitted); a frame whose core cannot be read is an input fault, counted and
    /// never submitted; otherwise a new scan with a new event ID for the Console's own
    /// Product and Batch, captured at <paramref name="receivedAt"/> (the Camera sends
    /// no time of its own). Nothing is evaluated here.
    /// </summary>
    /// <param name="receivedTimestamp">
    /// The frame's receipt on the monotonic clock, as stamped by the adapter; null when unknown (then the scan has
    /// no monotonic capture stamp, and a Reject driver with a time window is never called for it).
    /// </param>
    public ConsoleEmission? EmitCameraResult(CameraLineResult result, DateTimeOffset receivedAt, long? receivedTimestamp = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        ConsoleEmission emission;
        lock (_gate)
        {
            if (!_running || _product is null || _batch is null || _profile is null)
            {
                return null;
            }

            // The real camera (SICK adapter): the only source that is not synthetic.
            var emitted = CameraEmissions.From(
                new FakeTestContext(_product.Id, _batch.Id), result, receivedAt, "Camera", receivedTimestamp, synthetic: false);
            if (emitted.Fault is { } fault)
            {
                _counters = _counters with { Fault = _counters.Fault + 1 };
                emission = new(null, fault);
            }
            else
            {
                emission = new(new(emitted.Observation! with { CartonExtra = CartonExtraLocked() }, _session, _product, _batch, _profile), null);
            }
        }

        if (emission.Fault is not null)
        {
            OnChanged();
        }

        return emission;
    }

    /// <summary>
    /// Runs a scan through the one scan flow. Not tied to Start and Stop: a scan
    /// that was emitted is processed to its end, and a RED result of it is
    /// dispatched once as for any scan, also when production was stopped meanwhile.
    /// </summary>
    public async Task<ConsoleScanResult> ProcessAsync(ConsoleScan scan, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scan);
        lock (_gate)
        {
            _processing++;
        }

        try
        {
            return await ProcessCoreAsync(scan, cancellationToken);
        }
        finally
        {
            lock (_gate)
            {
                _processing--;
            }

            OnChanged();
        }
    }

    private async Task<ConsoleScanResult> ProcessCoreAsync(ConsoleScan scan, CancellationToken cancellationToken)
    {
        var outcome = await processor.ProcessAsync(scan.Observation, cancellationToken);

        bool earlier;
        string? notice = null;
        var refresh = false;
        lock (_gate)
        {
            earlier = scan.Session != _session;
            if (!earlier)
            {
                _counters = outcome.Status switch
                {
                    ScanStatus.Pass => _counters with { Pass = _counters.Pass + 1 },
                    ScanStatus.Red => _counters with { Red = _counters.Red + 1 },
                    ScanStatus.NoRead => _counters with { NoRead = _counters.NoRead + 1 },
                    ScanStatus.Fault => _counters with { Fault = _counters.Fault + 1 },
                    _ => _counters with { Unconfirmed = _counters.Unconfirmed + 1 },
                };
            }

            // Comparing what was displayed with what the backend says it applied.
            // Nothing is evaluated here: the result is the backend's either way.
            var shown = scan.DisplayedProfile;
            if (outcome.Response is { } applied
                && (applied.ProfileVersionId != shown.Id
                    || applied.MinCameraScore != shown.MinCameraScore
                    || applied.ExpectedCameraCount != shown.ExpectedCameraCount))
            {
                notice =
                    $"LIMITS CHANGED: the backend applied Minimum Score {applied.MinCameraScore} and Expected Count"
                    + $" {applied.ExpectedCameraCount} to a scan of {scan.Product.Code}; the Console displayed"
                    + $" {shown.MinCameraScore} and {shown.ExpectedCameraCount} (version {shown.VersionNumber})."
                    + " The result shown is the backend's. The displayed limits were read again.";
                _limitsNotice = notice;
                refresh = _product?.Id == scan.Product.Id;
            }
        }

        if (refresh)
        {
            await RefreshProfileAsync(cancellationToken);
        }

        // Changed is raised by ProcessAsync once the scan has left the flow.
        return new(scan, outcome, earlier, notice);
    }

    /// <summary>Counts a synthetic input fault shown while production is running.</summary>
    public void RecordInputFault()
    {
        lock (_gate)
        {
            if (!_running)
            {
                return;
            }

            _counters = _counters with { Fault = _counters.Fault + 1 };
        }

        OnChanged();
    }

    // --- internals ----------------------------------------------------------------

    private async Task<(string? Problem, BarcodeProfileVersionResponse? Profile)> VerifyAsync(
        FactoryResponse factory, ProductResponse product, BatchResponse batch, CancellationToken cancellationToken)
    {
        var products = await api.GetProductsAsync(factory.Id, cancellationToken);
        if (!products.IsConfirmed)
        {
            return ($"the Products of the Factory could not be read. {products.Message}", null);
        }

        if (!products.Value!.Items.Any(p => p.Id == product.Id && p.FactoryId == factory.Id))
        {
            return ("the Product does not belong to the selected Factory.", null);
        }

        var batches = await api.GetBatchesAsync(factory.Id, cancellationToken);
        if (!batches.IsConfirmed)
        {
            return ($"the Batches of the Factory could not be read. {batches.Message}", null);
        }

        if (!batches.Value!.Items.Any(b => b.Id == batch.Id && b.FactoryId == factory.Id))
        {
            return ("the Batch does not belong to the selected Factory.", null);
        }

        var profile = await api.GetCurrentProfileAsync(product.Id, cancellationToken);
        if (!profile.IsConfirmed)
        {
            return (profile.ErrorCode == FakeScanApiClient.ProfileNotConfigured
                ? "the Product has no Barcode Profile. Save its limits in Product Profiles first."
                : $"the limits of the Product could not be read. {profile.Message}", null);
        }

        if (profile.Value!.ProductId != product.Id)
        {
            return ("the backend returned the profile of another Product.", null);
        }

        var association = await api.AssociateProductWithBatchAsync(batch.Id, product.Id, cancellationToken);
        if (!association.IsConfirmed)
        {
            return ($"the Product could not be associated with the Batch. {association.Message}", null);
        }

        if (association.Value!.BatchId != batch.Id || association.Value.ProductId != product.Id)
        {
            return ("the backend confirmed another association than the one asked for.", null);
        }

        return (null, profile.Value);
    }

    // Callers hold the lock.
    private void ClearFactory()
    {
        _factory = null;
        _products = [];
        _batches = [];
        _product = null;
        _batch = null;
        _carton = null;
        _profile = null;
        _profileState = ProfileState.None;
        _profileMessage = "";
        _epoch++;
        _productEpoch++;
        _profileReadApplied = _profileReadsSent;
    }

    // Callers hold the lock.
    private string? SaveBlocker() => _product is null ? null : saveGuard.BlockerFor(_product.Id);

    // Callers hold the lock. `read` is the number of the request this answers.
    private void ApplyProfile(ApiResult<BarcodeProfileVersionResponse> profile, int read)
    {
        if (profile.IsConfirmed && profile.Value!.ProductId == _product?.Id)
        {
            ApplyConfirmed(profile.Value, read);
            return;
        }

        if (read < _profileReadApplied)
        {
            // An answer to an earlier request arriving after a later one was
            // applied says nothing about the present, whatever it says.
            return;
        }

        _profileReadApplied = read;
        if (profile.ErrorCode == FakeScanApiClient.ProfileNotConfigured && _profile is null)
        {
            (_profileState, _profileMessage) =
                (ProfileState.NotConfigured, "This Product has no Barcode Profile yet.");
        }
        else if (_profile is not null && profile.ErrorCode == FakeScanApiClient.ProfileNotConfigured)
        {
            // A version was confirmed for this Product and versions are never removed:
            // "none" cannot be the present state. The confirmed limits stay.
            _profileState = ProfileState.Loaded;
        }
        else
        {
            // The limits last displayed are kept on screen as "not confirmed"; none is invented.
            (_profileState, _profileMessage) =
                (ProfileState.Unknown, $"The limits could not be read. {profile.Message} Use Refresh beside Limits to try again.");
        }
    }

    // Callers hold the lock. The three displayed values always come from one
    // version record, so they cannot disagree with each other.
    private void ApplyConfirmed(BarcodeProfileVersionResponse answer, int read)
    {
        if (answer.ProductId != _product?.Id)
        {
            return;
        }

        var shown = _profile is { } current && current.ProductId == answer.ProductId ? current : null;
        var stale = read < _profileReadApplied || (shown is not null && answer.VersionNumber < shown.VersionNumber);
        _profileReadApplied = Math.Max(_profileReadApplied, read);
        if (stale && shown is not null)
        {
            // Versions are only ever added, so a lower number is an older answer.
            // The newer confirmed version stays on display.
            (_profileState, _profileMessage) = (ProfileState.Loaded, "");
            return;
        }

        (_profile, _profileState, _profileMessage) = (answer, ProfileState.Loaded, "");
    }

    private ConsoleResult ProfileResult()
    {
        lock (_gate)
        {
            return _profileState == ProfileState.Loaded
                ? ConsoleResult.Done()
                : ConsoleResult.Refused(_profileMessage);
        }
    }

    private ConsoleResult Notify(ConsoleResult result)
    {
        OnChanged();
        return result;
    }

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);
}

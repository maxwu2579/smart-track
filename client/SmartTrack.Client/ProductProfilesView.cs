using System.Globalization;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client;

/// <summary>
/// Product Profiles in Fake mode: create a Factory, list and create Products,
/// show the limits in force, save new limits as a new version, and show the
/// version history read-only.
///
/// Presentation only. Whether a code, a name or a limit is acceptable is the
/// backend's decision; its refusal is shown as received. No limit is ever filled
/// in for the operator.
/// </summary>
public sealed class ProductProfilesView : OperatorView
{
    private readonly FakeScanApiClient _api;
    private readonly ProductionConsole _console;
    private readonly ConfigurationEditor _editor;
    private readonly ProfileSaveGuard _saveGuard;
    private readonly bool _enabled;
    private IReadOnlyList<ProductResponse>? _shownProducts;
    private int _tableLoad;
    private int _historyLoad;
    private bool _busy;

    private readonly Label _factoryLabel = NewText("", 900, bold: true);
    private readonly Label _readOnlyLabel = NewText("", 900, bold: true);
    private readonly ListView _productsList;
    private readonly Button _refreshButton = NewButton("Refresh list", 110);
    private readonly TextBox _factoryCodeBox = NewBox();
    private readonly TextBox _factoryNameBox = NewBox();
    private readonly Button _createFactoryButton = NewButton("Create Factory", 130);
    private readonly TextBox _productCodeBox = NewBox();
    private readonly TextBox _productNameBox = NewBox();
    private readonly Button _createProductButton = NewButton("Create Product", 130);
    private readonly Label _selectedProductLabel = NewText("Select a Product in the list.");
    private readonly TextBox _minimumScoreBox = NewBox();
    private readonly TextBox _expectedCountBox = NewBox();
    private readonly Button _saveLimitsButton = NewButton("Save as new version", 160);
    private readonly Label _saveStateLabel = NewText("", 330, bold: true);
    private readonly Button _readBackButton = NewButton("Read backend profile", 160);
    private readonly ListView _versionsList;
    private readonly Label _feedbackLabel = NewText("", 900, bold: true);

    public ProductProfilesView(
        FakeScanApiClient api, ProductionConsole console, ConfigurationEditor editor, ProfileSaveGuard saveGuard,
        IOptions<ClientOptions> options)
    {
        _api = api;
        _console = console;
        _editor = editor;
        _saveGuard = saveGuard;
        _enabled = options.Value.FakeScanEnabled;
        _productsList = NewList(
            ("Code", 120), ("Name", 180), ("Minimum Score", 110), ("Expected Count", 110), ("Profile version", 110));
        _versionsList = NewList(("Version", 70), ("Minimum Score", 110), ("Expected Count", 110), ("Created (UTC)", 150));

        SuspendLayout();
        BuildLayout();
        UseDesignScale();
        ResumeLayout(false);

        _createFactoryButton.Click += async (_, _) => await RunAsync(
            token => _editor.CreateFactoryAsync(_factoryCodeBox.Text, _factoryNameBox.Text, token),
            () => (_factoryCodeBox.Text, _factoryNameBox.Text) = ("", ""));
        _createProductButton.Click += async (_, _) => await RunAsync(
            token => _editor.CreateProductAsync(_productCodeBox.Text, _productNameBox.Text, token),
            () => (_productCodeBox.Text, _productNameBox.Text) = ("", ""));
        _saveLimitsButton.Click += async (_, _) => await SaveLimitsAsync();
        _readBackButton.Click += async (_, _) => await ReadBackAsync();
        _refreshButton.Click += async (_, _) => await RunAsync(
            async token =>
            {
                var result = await _console.ReloadListsAsync(token);
                await LoadTableAsync();
                return result.Ok ? ConsoleResult.Done("List read again.") : result;
            },
            null);
        _productsList.SelectedIndexChanged += async (_, _) => await ProductPickedAsync();
        _console.Changed += Console_Changed;
        Render();
    }

    protected override void OnClosing() => _console.Changed -= Console_Changed;

    private void Console_Changed(object? sender, EventArgs e) => OnUi(RenderNow);

    protected override void RenderNow()
    {
        Render();
        if (!ReferenceEquals(_shownProducts, _console.Products))
        {
            _ = LoadTableAsync();
        }
    }

    private Guid? PickedProduct => _productsList.SelectedItems.Count == 1 ? (Guid)_productsList.SelectedItems[0].Tag! : null;

    private void Render()
    {
        var factory = _console.Factory;
        _factoryLabel.Text = !_console.FactoriesLoaded ? "The Factory list has not been read from the backend yet."
            : _console.Factories.Count == 0 ? "NO FACTORY EXISTS. Create one below; nothing is created automatically."
            : factory is null ? "No Factory is selected. Select one at the top of the window, or create one below."
            : $"Selected Factory: {factory.Code} - {factory.Name}";
        _factoryLabel.ForeColor = factory is null ? Color.DarkRed : SystemColors.ControlText;

        var editable = _enabled && _console.CanEditProfiles && !_busy;
        _readOnlyLabel.Text = !_console.CanEditProfiles
            ? "READ-ONLY: production is running in this window. Stop Production to edit Product Profiles."
            : !_console.CanChangeFactory ? "A Factory cannot be created while the Batch is locked (the new Factory would be selected)."
            : "";
        _readOnlyLabel.ForeColor = Color.DarkRed;
        _createFactoryButton.Enabled = editable && _console.CanChangeFactory;
        _factoryCodeBox.Enabled = _factoryNameBox.Enabled = _createFactoryButton.Enabled;
        _createProductButton.Enabled = editable && factory is not null;
        _productCodeBox.Enabled = _productNameBox.Enabled = _createProductButton.Enabled;
        // A save that this client sent and that is not settled: shown here. It
        // keeps production from starting for that Product, also after a restart
        // (ClientCore decides; there is nothing here that can lift it).
        var unsettled = PickedProduct is { } picked ? _saveGuard.For(picked) : null;
        _saveStateLabel.ForeColor = Color.DarkRed;
        _saveStateLabel.Text = _saveGuard.Fault ?? unsettled?.State switch
        {
            null => "",
            ProfileSaveState.InFlight =>
                "SAVE IN PROGRESS. Production cannot be started for this Product until the save is confirmed.",
            ProfileSaveState.RefreshRequired =>
                $"SAVED as version {unsettled.ConfirmedVersion}, but the profile has not been read back from the backend."
                + " Start is blocked for this Product until Read backend profile succeeds.",
            _ =>
                $"SAVE OUTCOME UNKNOWN - Start is blocked for this Product. A save of Minimum Score {unsettled.MinimumScore}"
                + $" and Expected Count {unsettled.ExpectedCount}, started {unsettled.StartedAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC,"
                + " ended without a known outcome. It was not sent again. It cannot be confirmed from this client,"
                + " and no further save is sent for this Product.",
        };
        _readBackButton.Enabled = _enabled && !_busy && _saveGuard.Fault is null
            && unsettled is { State: ProfileSaveState.Unknown or ProfileSaveState.RefreshRequired };
        _saveLimitsButton.Enabled = editable && PickedProduct is not null && unsettled is null && _saveGuard.Fault is null;
        _minimumScoreBox.Enabled = _expectedCountBox.Enabled = _saveLimitsButton.Enabled;
        _refreshButton.Enabled = _enabled && factory is not null && !_busy;
    }

    private async Task RunAsync(Func<CancellationToken, Task<ConsoleResult>> action, Action? onSuccess)
    {
        if (_busy)
        {
            return;
        }

        // One action at a time: a second click does not send a second request.
        _busy = true;
        Render();
        try
        {
            await GuardedAsync(async token =>
            {
                var result = await action(token);
                if (IsDisposed)
                {
                    return;
                }

                _feedbackLabel.ForeColor = result.Ok ? Color.DarkGreen : Color.DarkRed;
                _feedbackLabel.Text = result.Message;
                if (result.Ok)
                {
                    onSuccess?.Invoke();
                }
            });
        }
        finally
        {
            _busy = false;
            if (!IsDisposed)
            {
                Render();
            }
        }
    }

    private async Task SaveLimitsAsync()
    {
        if (PickedProduct is not { } productId)
        {
            return;
        }

        await RunAsync(token => _editor.SaveLimitsAsync(productId, _minimumScoreBox.Text, _expectedCountBox.Text, token), null);
        await LoadTableAsync(productId);
    }

    private async Task ReadBackAsync()
    {
        if (PickedProduct is not { } productId)
        {
            return;
        }

        // Reads what the backend holds. Nothing is sent again. For a save with an
        // unknown outcome this is information only and lifts nothing.
        await RunAsync(token => _editor.ReadBackendProfileAsync(productId, token), null);
        await LoadTableAsync(productId);
    }

    /// <summary>Lists the Products of the selected Factory, each with the limits the backend has in force.</summary>
    private async Task LoadTableAsync(Guid? keep = null)
    {
        var products = _console.Products;
        _shownProducts = products;
        var load = ++_tableLoad;
        keep ??= PickedProduct;
        await GuardedAsync(async token =>
        {
            var rows = new List<ListViewItem>();
            foreach (var product in products)
            {
                var profile = await _api.GetCurrentProfileAsync(product.Id, token);
                if (load != _tableLoad || IsDisposed)
                {
                    // A newer list is being read; this one is out of date.
                    return;
                }

                var cells = profile.IsConfirmed
                    ? new[]
                    {
                        profile.Value!.MinCameraScore.ToString(CultureInfo.InvariantCulture),
                        profile.Value.ExpectedCameraCount.ToString(CultureInfo.InvariantCulture),
                        profile.Value.VersionNumber.ToString(CultureInfo.InvariantCulture),
                    }
                    : profile.ErrorCode == FakeScanApiClient.ProfileNotConfigured
                        ? ["-", "-", "NO PROFILE"]
                        : new[] { "?", "?", "NOT READ" };
                rows.Add(new ListViewItem([product.Code, product.Name, .. cells])
                {
                    Tag = product.Id,
                    ForeColor = profile.IsConfirmed ? SystemColors.WindowText : Color.DarkRed,
                });
            }

            _productsList.BeginUpdate();
            _productsList.Items.Clear();
            _productsList.Items.AddRange([.. rows]);
            _productsList.EndUpdate();
            if (keep is { } id && rows.FirstOrDefault(row => (Guid)row.Tag! == id) is { } again)
            {
                again.Selected = true;
            }
            else
            {
                await ProductPickedAsync();
            }
        });
    }

    private async Task ProductPickedAsync()
    {
        var load = ++_historyLoad;
        Render();
        if (PickedProduct is not { } productId)
        {
            _selectedProductLabel.Text = "Select a Product in the list.";
            _versionsList.Items.Clear();
            (_minimumScoreBox.Text, _expectedCountBox.Text) = ("", "");
            return;
        }

        var code = _productsList.SelectedItems[0].Text;
        _selectedProductLabel.Text = $"Product {code}: reading its versions...";
        await GuardedAsync(async token =>
        {
            var versions = await _api.GetProfileVersionsAsync(productId, token);
            if (load != _historyLoad || IsDisposed)
            {
                return;
            }

            _versionsList.Items.Clear();
            if (!versions.IsConfirmed)
            {
                _selectedProductLabel.Text = $"Product {code}: the versions could not be read. {versions.Message}";
                return;
            }

            // Newest first. These rows are history: there is nothing to edit.
            foreach (var version in versions.Value!.Items.Reverse())
            {
                _versionsList.Items.Add(new ListViewItem(
                [
                    version.VersionNumber.ToString(CultureInfo.InvariantCulture),
                    version.MinCameraScore.ToString(CultureInfo.InvariantCulture),
                    version.ExpectedCameraCount.ToString(CultureInfo.InvariantCulture),
                    version.CreatedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                ]));
            }

            var current = versions.Value.Items.Count == 0 ? null : versions.Value.Items[^1];
            _selectedProductLabel.Text = current is null
                ? $"Product {code}: NO BARCODE PROFILE. Enter both limits and save. No default is applied."
                : $"Product {code}: version {current.VersionNumber} is in force. Saving adds version {current.VersionNumber + 1}.";
            // The fields show what is in force, or nothing: a limit is never suggested.
            _minimumScoreBox.Text = current?.MinCameraScore.ToString(CultureInfo.InvariantCulture) ?? "";
            _expectedCountBox.Text = current?.ExpectedCameraCount.ToString(CultureInfo.InvariantCulture) ?? "";
        });
    }

    private void BuildLayout()
    {
        const int groupWidth = 360;

        var right = new FlowLayoutPanel
        {
            Dock = DockStyle.Right, Width = groupWidth + 30, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, AutoScroll = true, Padding = new Padding(6, 4, 0, 4),
        };
        right.Controls.Add(Group(
            "Create Factory", groupWidth,
            ("Factory code", _factoryCodeBox), ("Factory name", _factoryNameBox), ("", Row(_createFactoryButton)),
            ("", NewText("The new Factory is selected after it was created.", groupWidth - 30))));
        right.Controls.Add(Group(
            "Create Product (in the selected Factory)", groupWidth,
            ("Product code", _productCodeBox), ("Product name", _productNameBox), ("", Row(_createProductButton))));
        right.Controls.Add(Group(
            "Limits of the Product selected in the list", groupWidth,
            ("", _selectedProductLabel), ("Minimum Score", _minimumScoreBox), ("Expected Count", _expectedCountBox),
            ("", Row(_saveLimitsButton)), ("", _saveStateLabel), ("", Row(_readBackButton)),
            ("", NewText(
                "Saving adds a new version. Earlier versions are never changed. The Camera Count is the value"
                + " the camera reports, not the length of the Barcode text.", groupWidth - 30))));

        var versions = new GroupBox
        {
            Text = "Profile versions of the selected Product (read-only, newest first)", Dock = DockStyle.Bottom, Height = 150,
        };
        versions.Controls.Add(_versionsList);

        var top = new FlowLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(6, 4, 6, 2),
        };
        top.Controls.AddRange([_factoryLabel, _readOnlyLabel, _feedbackLabel, Row(_refreshButton)]);

        var products = new GroupBox { Text = "Products of the selected Factory", Dock = DockStyle.Fill };
        products.Controls.Add(_productsList);

        var centre = new Panel { Dock = DockStyle.Fill };
        centre.Controls.Add(products);
        centre.Controls.Add(versions);
        centre.Controls.Add(top);

        Controls.Add(centre);
        Controls.Add(right);

        if (!_enabled)
        {
            _feedbackLabel.Text = "Fake scanning is not enabled in this configuration.";
        }
    }
}

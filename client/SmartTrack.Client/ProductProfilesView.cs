using SmartTrack.Client.Ui;
using System.Globalization;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Machine;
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
    private readonly FixedFieldEditor _fixedFields;
    private Guid? _detailsProduct;
    private string[] _detailsBaseline = [""];
    private readonly List<string> _titles = [];
    private readonly List<string> _pendingTitles = [];
    private Guid? _titlesFactory;
    private readonly TableLayoutPanel _detailsFields = new()
    {
        AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1,
        Anchor = AnchorStyles.Left | AnchorStyles.Right, BackColor = Color.Transparent,
    };
    private readonly TextBox _barcodeBox = NewBox();
    private TextBox[] _detailsBoxes = [];
    private readonly Button _addTitleButton = NewButton("Add title");
    private readonly Button _renameTitleButton = NewButton("Rename title");
    private readonly Button _removeTitleButton = NewButton("Remove title");
    private bool _selecting;
    private int _selectionRevision;
    private bool _selectBarcodeOnMouseUp;
    private string? _lastNormalizedBarcode;
    private readonly System.Windows.Forms.Timer _barcodeTimer = new() { Interval = 150 };
    private readonly Button _saveDetailsButton = NewButton("Save details", 130);
    private readonly ProfileSaveGuard _saveGuard;
    private readonly bool _enabled;
    private readonly bool _factoriesManaged;
    private IReadOnlyList<ProductResponse>? _shownProducts;
    private int _tableLoad;
    private int _historyLoad;
    private bool _busy;

    private readonly Label _factoryLabel = NewText("", 900, bold: true);
    private readonly Label _readOnlyLabel = NewText("", 900, bold: true);
    private readonly ListView _productsList;
    private readonly Button _refreshButton = NewButton("Refresh list", 110);
    private readonly DarkButton _editButton = new("EDIT", ButtonKind.Primary) { AutoSize = true, TouchHeight = 44 };
    private readonly MachineAccess? _access;
    private readonly AuditReporter? _audit;
    /// <summary>The password level that may save Product changes, when a password is set for it or a higher level.</summary>
    private const int EditLevel = 4; // ENGINEER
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
        FakeScanApiClient api, ProductionConsole console, ConfigurationEditor editor, ProfileSaveGuard saveGuard, FixedFieldEditor fixedFields,
        IOptions<ClientOptions> options, MachineAccess? access = null, AuditReporter? audit = null)
    {
        _access = access;
        _audit = audit;
        _api = api;
        _console = console;
        _editor = editor;
        _fixedFields = fixedFields;
        _saveGuard = saveGuard;
        _enabled = options.Value.BusinessApiEnabled;
        // A station works in its own Factory; Factories are created with the management command.
        _factoriesManaged = options.Value.StationApiEnabled;
        _productsList = NewList(("Code", 120), ("Name", 180), ("Barcode", 130),
            ("Minimum Score", 110), ("Expected Count", 110), ("Profile version", 110));
        _detailsBoxes = [_barcodeBox];
        _detailsFields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _detailsFields.Resize += (_, _) => PageKit.WrapLabels(_detailsFields);
        _versionsList = NewList(("Version", 70), ("Minimum Score", 110), ("Expected Count", 110), ("Created (UTC)", 150));

        SuspendLayout();
        BuildLayout();
        UseDesignScale();
        ResumeLayout(false);

        _createFactoryButton.Click += async (_, _) => await RunAsync(
            token => _editor.CreateFactoryAsync(_factoryCodeBox.Text, _factoryNameBox.Text, token),
            () => (_factoryCodeBox.Text, _factoryNameBox.Text) = ("", ""));
        _createProductButton.Click += async (_, _) =>
        {
            if (!ConfirmDiscard()) return;
            var code = _productCodeBox.Text.Trim();
            await RunAsync(async token =>
            {
                var result = await _editor.CreateProductAsync(_productCodeBox.Text, _productNameBox.Text, token);
                if (result.Ok)
                {
                    var created = _console.Products.FirstOrDefault(p => string.Equals(p.Code, code, StringComparison.OrdinalIgnoreCase));
                    await LoadTableAsync(created?.Id);
                }
                return result;
            }, () => (_productCodeBox.Text, _productNameBox.Text) = ("", ""));
        };
        var barcodeBox = _barcodeBox;
        barcodeBox.Enter += (_, _) =>
        {
            _selectBarcodeOnMouseUp = true;
            barcodeBox.SelectAll();
        };
        barcodeBox.MouseUp += (_, _) =>
        {
            if (_selectBarcodeOnMouseUp)
            {
                barcodeBox.SelectAll();
                _selectBarcodeOnMouseUp = false;
            }
        };
        barcodeBox.TextChanged += (_, _) =>
        {
            _lastNormalizedBarcode = null;
            if (barcodeBox.Focused)
            {
                _barcodeTimer.Stop();
                _barcodeTimer.Start();
            }
        };
        barcodeBox.Leave += (_, _) => NormalizeBarcode();
        _barcodeTimer.Tick += (_, _) => NormalizeBarcode();
        _addTitleButton.Click += (_, _) => AddTitle();
        _renameTitleButton.Click += async (_, _) => await ChangeTitleAsync(rename: true);
        _removeTitleButton.Click += async (_, _) => await ChangeTitleAsync(rename: false);
        _saveDetailsButton.Click += async (_, _) => await SaveDetailsAsync();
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
        _productsList.SelectedIndexChanged += async (_, _) => await SelectionChangedAsync();
        // Double-click, Enter or EDIT opens the Product's editor (values, barcode, limits, change history).
        _productsList.ItemActivate += async (_, _) => await EditProductAsync();
        _editButton.Click += async (_, _) => await EditProductAsync();
        _console.Changed += Console_Changed;
        _fixedFields.Changed += FixedFields_Changed;
        Render();
    }

    /// <summary>Prefills creation without changing the selected Product or its details draft.</summary>
    public void PrepareCreateProduct(string code)
    {
        _productCodeBox.Text = code;
        _feedbackLabel.ForeColor = Theme.Ink;
        _feedbackLabel.Text = $"Product code {code} filled in from the scanner. Enter a name and create it, "
            + "then fill in its details and limits, and add it to a Batch on the Batches page.";
        _productNameBox.Focus();
    }

    protected override void OnClosing()
    {
        _console.Changed -= Console_Changed;
        _fixedFields.Changed -= FixedFields_Changed;
        _barcodeTimer.Stop();
        _barcodeTimer.Dispose();
    }

    private void NormalizeBarcode()
    {
        _barcodeTimer.Stop();
        var box = _detailsBoxes[^1];
        if (box.Text == _lastNormalizedBarcode)
        {
            return;
        }

        var normalized = ProductDetails.NormalizeScannedCode(box.Text);
        if (box.Text != normalized)
        {
            box.Text = normalized;
            box.SelectionStart = box.TextLength;
            _barcodeTimer.Stop();
        }
        _lastNormalizedBarcode = normalized;
    }

    internal static bool IsValidBarcode(string barcode)
    {
        return barcode.Length is >= 4 and <= 64 && barcode.All(character =>
        {
            var category = char.GetUnicodeCategory(character);
            return !char.IsWhiteSpace(character) && category is not (UnicodeCategory.Control
                or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse
                or UnicodeCategory.OtherNotAssigned or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);
        });
    }

    private void Console_Changed(object? sender, EventArgs e) => OnUi(RenderNow);

    private void FixedFields_Changed(object? sender, EventArgs e) => OnUi(() =>
    {
        if (_busy || !_fixedFields.Confirmed || _fixedFields.FactoryId != _console.Factory?.Id)
        {
            return;
        }
        var stored = ProductDetails.Titles(_console.Products, _fixedFields.Fields);
        var expected = stored.Concat(_pendingTitles.Where(title => !stored.Contains(title, StringComparer.OrdinalIgnoreCase)));
        if (!_titles.SequenceEqual(expected, StringComparer.Ordinal))
        {
            _ = LoadTableAsync();
        }
    });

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
        _factoryLabel.ForeColor = factory is null ? Theme.BadText : Theme.Ink;

        var editable = _enabled && _console.CanEditProfiles && !_busy;
        _readOnlyLabel.Text = !_console.CanEditProfiles
            ? "READ-ONLY: production is running in this window. Stop Production to edit Product Profiles."
            : !_console.CanChangeFactory ? "A Factory cannot be created while the Batch is locked (the new Factory would be selected)."
            : "";
        _readOnlyLabel.ForeColor = Theme.BadText;
        _createFactoryButton.Enabled = editable && _console.CanChangeFactory && !_factoriesManaged;
        _factoryCodeBox.Enabled = _factoryNameBox.Enabled = _createFactoryButton.Enabled;
        _createProductButton.Enabled = editable && factory is not null;
        _productCodeBox.Enabled = _productNameBox.Enabled = _createProductButton.Enabled;
        // A save that this client sent and that is not settled: shown here. It
        // keeps production from starting for that Product, also after a restart
        // (ClientCore decides; there is nothing here that can lift it).
        var unsettled = PickedProduct is { } picked ? _saveGuard.For(picked) : null;
        _saveStateLabel.ForeColor = Theme.BadText;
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
        _productsList.Enabled = !_busy;
        _saveDetailsButton.Enabled = editable && PickedProduct is not null && _fixedFields.Confirmed && _fixedFields.FactoryId == factory?.Id;
        foreach (var box in _detailsBoxes)
        {
            box.Enabled = _saveDetailsButton.Enabled;
        }
        _editButton.Enabled = _saveDetailsButton.Enabled;
        var canEditTitles = editable && factory is not null && _fixedFields.Confirmed && _fixedFields.FactoryId == factory.Id;
        _addTitleButton.Enabled = canEditTitles;
        _renameTitleButton.Enabled = _removeTitleButton.Enabled = canEditTitles && _titles.Count > 0;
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

                _feedbackLabel.ForeColor = result.Ok ? Theme.GoodText : Theme.BadText;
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

    private void UpdateTitles(IReadOnlyList<ProductResponse> products)
    {
        var factoryId = _console.Factory?.Id;
        if (_titlesFactory != factoryId)
        {
            _pendingTitles.Clear();
            _titlesFactory = factoryId;
            _detailsProduct = null;
            _detailsBaseline = Enumerable.Repeat("", _detailsBoxes.Length).ToArray();
            foreach (var box in _detailsBoxes)
            {
                box.Text = "";
            }
            SetTitleList([]);
        }

        var stored = ProductDetails.Titles(products, _fixedFields.Fields);
        _pendingTitles.RemoveAll(title => stored.Contains(title, StringComparer.OrdinalIgnoreCase));
        SetTitleList([.. stored, .. _pendingTitles]);
    }

    private void SetTitleList(IEnumerable<string> titles)
    {
        var next = titles.ToArray();
        if (_titles.SequenceEqual(next, StringComparer.Ordinal))
        {
            return;
        }

        var oldNames = _titles.Append(ProductDetails.BarcodeName).ToArray();
        var draft = oldNames.Select((name, i) => (name, value: _detailsBoxes[i].Text))
            .ToDictionary(pair => pair.name, pair => pair.value, StringComparer.OrdinalIgnoreCase);
        var baseline = oldNames.Select((name, i) => (name, value: _detailsBaseline[i]))
            .ToDictionary(pair => pair.name, pair => pair.value, StringComparer.OrdinalIgnoreCase);
        _titles.Clear();
        _titles.AddRange(next);
        RebuildDetailsFields();
        var current = _detailsProduct is { } id
            ? ProductDetails.Read(_fixedFields.Fields, id, _titles)
            : Enumerable.Repeat("", _titles.Count + 1).ToArray();
        var names = _titles.Append(ProductDetails.BarcodeName).ToArray();
        _detailsBaseline = names.Select((name, i) => baseline.TryGetValue(name, out var value) ? value : current[i]).ToArray();
        for (var i = 0; i < names.Length; i++)
        {
            _detailsBoxes[i].Text = draft.TryGetValue(names[i], out var value) ? value : current[i];
        }
        RebuildProductColumns();
    }

    private void RebuildDetailsFields()
    {
        _barcodeBox.Parent?.Controls.Remove(_barcodeBox);
        foreach (Control control in _detailsFields.Controls.Cast<Control>().ToArray())
        {
            _detailsFields.Controls.Remove(control);
            control.Dispose();
        }
        _detailsFields.RowStyles.Clear();
        _detailsFields.RowCount = 0;
        _detailsBoxes = [.. _titles.Select(_ => NewBox()), _barcodeBox];
        for (var i = 0; i < _detailsBoxes.Length; i++)
        {
            var label = i == _titles.Count ? ProductDetails.BarcodeLabel : _titles[i];
            _detailsFields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            _detailsFields.Controls.Add(PageKit.Field(label, _detailsBoxes[i]), 0, _detailsFields.RowCount++);
        }
        _detailsFields.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var note = PageKit.Note("Click here and scan the barcode.");
        note.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        _detailsFields.Controls.Add(note, 0, _detailsFields.RowCount++);
        PageKit.WrapLabels(_detailsFields);
    }

    private void RebuildProductColumns()
    {
        var selected = PickedProduct ?? _detailsProduct;
        var previousSelecting = _selecting;
        _selecting = true;
        try
        {
            _productsList.Columns.Clear();
            _productsList.Columns.Add("Code", PageKit.Px(_productsList, 120));
            _productsList.Columns.Add("Name", PageKit.Px(_productsList, 180));
            foreach (var title in _titles)
            {
                _productsList.Columns.Add(title, PageKit.Px(_productsList, 110));
            }
            _productsList.Columns.Add("Barcode", PageKit.Px(_productsList, 130));
            _productsList.Columns.Add("Minimum Score", PageKit.Px(_productsList, 110));
            _productsList.Columns.Add("Expected Count", PageKit.Px(_productsList, 110));
            _productsList.Columns.Add("Profile version", PageKit.Px(_productsList, 110));
            PageKit.FillLastColumn(_productsList);
            if (selected is { } id && _productsList.Items.Cast<ListViewItem>()
                    .FirstOrDefault(item => (Guid)item.Tag! == id) is { } row)
            {
                row.Selected = true;
            }
        }
        finally
        {
            _selecting = previousSelecting;
        }
    }

    private (string Title, string NewName)? AskForTitle(string caption, bool choose, bool rename)
    {
        using var dialog = new ProductTitleDialog(caption, _titles, choose, rename);
        return dialog.ShowDialog(this) == DialogResult.OK ? (dialog.SelectedTitle, dialog.NewName) : null;
    }

    private void AddTitle()
    {
        if (AskForTitle("Add title", choose: false, rename: false) is not { } answer)
        {
            return;
        }
        _pendingTitles.Add(answer.NewName);
        SetTitleList([.. _titles, answer.NewName]);
        _ = LoadTableAsync();
        Render();
    }

    private async Task ChangeTitleAsync(bool rename)
    {
        if (!ConfirmDiscard() || AskForTitle(rename ? "Rename title" : "Remove title", choose: true, rename: rename) is not { } answer)
        {
            return;
        }
        var originalFactory = _console.Factory?.Id;
        await RunAsync(async token =>
        {
            var loaded = await _fixedFields.LoadAsync(token);
            if (!loaded.Ok || !_fixedFields.Confirmed || _fixedFields.FactoryId != originalFactory)
            {
                return ConsoleResult.Refused("Titles could not be read. Nothing was changed. " + loaded.Message);
            }
            var products = _console.Products.ToDictionary(product => product.Id);
            if (rename && ProductDetails.TitleError(answer.NewName,
                    ProductDetails.Titles(products.Values, _fixedFields.Fields).Concat(_pendingTitles)) is { } titleError)
            {
                return ConsoleResult.Refused(titleError + " Nothing was changed.");
            }
            var fields = _fixedFields.Fields.Where(field => field.Scope == "PRODUCT" && products.ContainsKey(field.TargetId)
                    && string.Equals(field.Name, answer.Title, StringComparison.OrdinalIgnoreCase) && (rename || field.Enabled))
                .OrderBy(field => field.CreatedAt).ThenBy(field => field.Id).ToArray();
            var count = fields.Select(field => field.TargetId).Distinct().Count();
            var question = rename ? $"Rename {answer.Title} to {answer.NewName} for all {count} Products?"
                : $"Stop using {answer.Title} for all {count} Products? Scans recorded earlier keep their values.";
            if (MessageBox.Show(this, question, rename ? "Rename title" : "Remove title", MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                return ConsoleResult.Done("No title changes made.");
            }
            if (_console.Factory?.Id != originalFactory || !_console.CanEditProfiles)
            {
                return ConsoleResult.Refused("The Factory or editing state changed. Nothing was changed.");
            }
            var changed = new List<string>();
            for (var i = 0; i < fields.Length; i++)
            {
                var field = fields[i];
                var result = _console.Factory?.Id != originalFactory
                    ? ConsoleResult.Refused("The Factory changed; no further title changes were sent.")
                    : await _fixedFields.ChangeAsync(field, rename ? answer.NewName : field.Name,
                        field.Value, rename && field.Enabled, token);
                if (result.Ok)
                {
                    changed.Add(products[field.TargetId].Code);
                }
                if (!result.Ok || !_fixedFields.Confirmed)
                {
                    var remaining = fields.Skip(i + 1).Select(item => products[item.TargetId].Code).Distinct();
                    var reread = await _fixedFields.LoadAsync(token);
                    await LoadTableAsync(_detailsProduct);
                    return ConsoleResult.Refused($"Changed: {(changed.Count == 0 ? "none" : string.Join(", ", changed))}. "
                        + $"Stopped at {products[field.TargetId].Code}: {result.Message} Not sent: "
                        + $"{(i + 1 == fields.Length ? "none" : string.Join(", ", remaining))}. "
                        + (reread.Ok ? "Read again from backend." : reread.Message));
                }
            }
            _pendingTitles.RemoveAll(title => string.Equals(title, answer.Title, StringComparison.OrdinalIgnoreCase));
            if (rename && fields.Length == 0)
            {
                _pendingTitles.Add(answer.NewName);
            }
            await LoadTableAsync(_detailsProduct);
            if (!_fixedFields.Confirmed)
            {
                return ConsoleResult.Refused("Changes sent, but titles could not be read again.");
            }
            SetDetails(_detailsProduct);
            return ConsoleResult.Done(rename ? "Title renamed." : "Title stopped.");
        }, null);
    }

    /// <summary>Lists the Products of the selected Factory, each with the limits the backend has in force.</summary>
    private async Task LoadTableAsync(Guid? keep = null)
    {
        var products = _console.Products;
        _shownProducts = products;
        var load = ++_tableLoad;
        keep ??= PickedProduct ?? _detailsProduct;
        var selectionRevision = _selectionRevision;
        await GuardedAsync(async token =>
        {
            var loaded = await _fixedFields.LoadAsync(token);
            if (load != _tableLoad || IsDisposed) return;
            if (!loaded.Ok) { _feedbackLabel.Text = loaded.Message; _feedbackLabel.ForeColor = Theme.BadText; }
            if (loaded.Ok)
            {
                UpdateTitles(products);
            }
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
                var details = _fixedFields.Confirmed
                    ? ProductDetails.Read(_fixedFields.Fields, product.Id, _titles)
                    : Enumerable.Repeat("?", _titles.Count + 1).ToArray();
                rows.Add(new ListViewItem([product.Code, product.Name, .. details, .. cells])
                {
                    Tag = product.Id,
                    ForeColor = profile.IsConfirmed ? Theme.Ink : Theme.BadText,
                });
            }

            if (selectionRevision != _selectionRevision)
            {
                keep = _detailsProduct;
            }
            _selecting = true;
            _productsList.BeginUpdate();
            ListViewItem? selectedRow = null;
            try
            {
                _productsList.Items.Clear();
                _productsList.Items.AddRange([.. rows]);
                if (keep is { } id)
                {
                    selectedRow = rows.FirstOrDefault(row => (Guid)row.Tag! == id);
                    if (selectedRow is not null)
                    {
                        selectedRow.Selected = true;
                    }
                }
            }
            finally
            {
                _productsList.EndUpdate();
                _selecting = false;
            }
            var selectedId = selectedRow is null ? (Guid?)null : (Guid)selectedRow.Tag!;
            if (_detailsProduct != selectedId)
            {
                SetDetails(selectedId);
            }
            Render();
            await ProductPickedAsync();
        });
    }

    private bool ConfirmDiscard() => !_detailsBoxes.Select((box, i) => box.Text.Trim() != _detailsBaseline[i]).Any(changed => changed)
        || MessageBox.Show(this, "Discard unsaved product details and switch products?", "Switch product",
            MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.OK;

    private async Task SelectionChangedAsync()
    {
        if (_selecting || _busy) return;
        var next = PickedProduct;
        // ListView reports deselection before selection; defer until the selection settles.
        await Task.Yield();
        if (_selecting || _busy || IsDisposed) return;
        next = PickedProduct;
        if (next == _detailsProduct) return;
        if (!ConfirmDiscard())
        {
            _selecting = true;
            foreach (ListViewItem item in _productsList.Items) item.Selected = (Guid)item.Tag! == _detailsProduct;
            _selecting = false;
            return;
        }
        _selectionRevision++;
        SetDetails(next);
        await ProductPickedAsync();
    }

    private void SetDetails(Guid? productId)
    {
        _detailsProduct = productId;
        _detailsBaseline = productId is { } id ? ProductDetails.Read(_fixedFields.Fields, id, _titles) : Enumerable.Repeat("", _titles.Count + 1).ToArray();
        for (var i = 0; i < _detailsBoxes.Length; i++) _detailsBoxes[i].Text = _detailsBaseline[i];
    }

    private async Task SaveDetailsAsync()
    {
        if (PickedProduct is not { } id || !_fixedFields.Confirmed || _fixedFields.FactoryId != _console.Factory?.Id)
        {
            return;
        }

        NormalizeBarcode();
        var values = _detailsBoxes.Select(box => box.Text).ToArray();
        var titles = _titles.ToArray();
        var barcode = values[^1];
        if (barcode.Length > 0 && !IsValidBarcode(barcode))
        {
            _feedbackLabel.ForeColor = Theme.BadText;
            _feedbackLabel.Text = "Product barcode must contain 4 to 64 visible characters without spaces. Nothing was saved.";
            return;
        }

        await RunAsync(async token =>
        {
            // Check a fresh field list before any writes; an unreadable list cannot prove uniqueness.
            var loaded = await _fixedFields.LoadAsync(token);
            if (!loaded.Ok || !_fixedFields.Confirmed || _fixedFields.FactoryId != _console.Factory?.Id)
            {
                return ConsoleResult.Refused("Product details were not saved because fixed fields could not be read. " + loaded.Message);
            }

            if (barcode.Length > 0)
            {
                var otherProducts = _console.Products.Where(product => product.Id != id).ToArray();
                var usedBy = otherProducts.FirstOrDefault(product =>
                    string.Equals(product.Code, barcode, StringComparison.Ordinal)
                    || _fixedFields.Fields.Any(field => field.Scope == "PRODUCT" && field.TargetId == product.Id
                        && field.Enabled && string.Equals(field.Name, "ProductBarcode", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(field.Value, barcode, StringComparison.Ordinal)));
                if (usedBy is not null)
                {
                    return ConsoleResult.Refused($"Product barcode is already used by {usedBy.Code} - {usedBy.Name}. Nothing was saved.");
                }
            }

            var operations = ProductDetails.Plan(_fixedFields.Fields, id, titles, values)
                .Where(operation => operation.Action != ProductDetailAction.None).ToArray();
            var saved = new List<string>();
            for (var i = 0; i < operations.Length; i++)
            {
                var op = operations[i];
                var result = op.Action == ProductDetailAction.Create
                    ? await _fixedFields.CreateAsync("PRODUCT", id, op.Name, op.Value, token)
                    : await _fixedFields.ChangeAsync(op.Field!, op.Field!.Name, op.Value, op.Enabled, token);
                if (!result.Ok || !_fixedFields.Confirmed)
                {
                    var reread = await _fixedFields.LoadAsync(token);
                    await LoadTableAsync(id);
                    SetDetails(id);
                    if (result.Ok) saved.Add(op.Label);
                    return ConsoleResult.Refused($"Saved: {(saved.Count == 0 ? "none" : string.Join(", ", saved))}. "
                        + $"Stopped at {op.Label}: {result.Message} Not sent: "
                        + $"{(i + 1 == operations.Length ? "none" : string.Join(", ", operations.Skip(i + 1).Select(x => x.Label)))}. "
                        + (reread.Ok ? "Read again from backend." : reread.Message));
                }
                saved.Add(op.Label);
            }
            await LoadTableAsync(id);
            if (!_fixedFields.Confirmed) return ConsoleResult.Refused("Changes sent, but product details could not be read again.");
            SetDetails(id);
            return ConsoleResult.Done(saved.Count == 0 ? "No details changed." : $"Saved: {string.Join(", ", saved)}.");
        }, null);
    }

    /// <summary>
    /// Opens the editor of the selected Product. It saves nothing itself: what it hands back is saved here by the same
    /// code as before (SaveDetailsAsync, SaveLimitsAsync), with the same checks. Afterwards the hidden boxes are set
    /// back to what the backend holds, so no unsaved draft is left behind.
    /// </summary>
    private async Task EditProductAsync()
    {
        if (_busy)
        {
            return;
        }

        if (!_editButton.Enabled || PickedProduct is not { } id || _console.Products.FirstOrDefault(p => p.Id == id) is not { } product)
        {
            if (PickedProduct is not null && _readOnlyLabel.Text.Length > 0)
            {
                MessageBox.Show(this, _readOnlyLabel.Text, "Edit product", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }

            return;
        }

        // Read this Product's limits again (a double-click can come before the selection's read has finished), so the
        // editor never shows another Product's or an old version.
        await ProductPickedAsync();
        if (IsDisposed || PickedProduct != id || !_editButton.Enabled)
        {
            return;
        }

        SetDetails(id);
        using (var dialog = new EditProductDialog(
                   product.Code, product.Name, [.. _titles], [.. _detailsBaseline],
                   _minimumScoreBox.Text, _expectedCountBox.Text, _selectedProductLabel.Text, _saveLimitsButton.Enabled,
                   CanSaveChanges, token => LoadChangesAsync(id, token)))
        {
            if (dialog.ShowDialog(this) != DialogResult.OK || IsDisposed)
            {
                return;
            }

            var messages = new List<string>();
            var failed = false;
            if (dialog.DetailsChanged)
            {
                var values = dialog.Values;
                for (var i = 0; i < _detailsBoxes.Length && i < values.Length; i++)
                {
                    _detailsBoxes[i].Text = values[i];
                }

                _feedbackLabel.Text = "";
                await SaveDetailsAsync();
                messages.Add(_feedbackLabel.Text.Length > 0 ? _feedbackLabel.Text : "Product details were not saved.");
                failed |= _feedbackLabel.Text.Length == 0 || _feedbackLabel.ForeColor != Theme.GoodText;
            }

            if (dialog.LimitsChanged && !IsDisposed)
            {
                (_minimumScoreBox.Text, _expectedCountBox.Text) = (dialog.MinimumScore, dialog.ExpectedCount);
                _feedbackLabel.Text = "";
                await SaveLimitsAsync();
                messages.Add(_feedbackLabel.Text.Length > 0 ? _feedbackLabel.Text : "The limits were not saved.");
                failed |= _feedbackLabel.Text.Length == 0 || _feedbackLabel.ForeColor != Theme.GoodText;
            }

            if (IsDisposed)
            {
                return;
            }

            if (PickedProduct is { } still)
            {
                SetDetails(still);
            }

            var text = string.Join(" ", messages.Where(m => m.Length > 0));
            _feedbackLabel.Text = text;
            _feedbackLabel.ForeColor = failed ? Theme.BadText : Theme.GoodText;
            if (failed)
            {
                MessageBox.Show(this, text, "Edit product: not all saved", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }

    /// <summary>
    /// Product changes need ENGINEER (or higher) once a password is set for ENGINEER or ADMIN; with none set they are
    /// open, as before. Each unlock is recorded in the Audit log by the prompt (the level only).
    /// </summary>
    private bool CanSaveChanges()
    {
        if (_access is null || !_access.Passwords.Levels().Any(level => level >= EditLevel && level <= MachineLevels.Changeable))
        {
            return true;
        }

        return MachineAccessPrompt.Require(this, _access, EditLevel, "Saving Product changes", _console, _audit);
    }

    /// <summary>The change history of one Product from the stored versions of its fields and its limits (read only).</summary>
    private async Task<(IReadOnlyList<ProductChange>? Changes, string Message)> LoadChangesAsync(Guid productId, CancellationToken token)
    {
        var fields = _fixedFields.Fields.Where(field => field.Scope == "PRODUCT" && field.TargetId == productId).ToList();
        var histories = new List<IReadOnlyList<CustomFieldVersionResponse>>();
        foreach (var field in fields)
        {
            var versions = await _api.GetCustomFieldVersionsAsync(field.Id, token);
            if (!versions.IsConfirmed)
            {
                return (null, "The change history could not be read: " + versions.Message);
            }

            histories.Add(versions.Value!.Items);
        }

        var limits = await _api.GetProfileVersionsAsync(productId, token);
        if (!limits.IsConfirmed)
        {
            return (null, "The change history of the limits could not be read: " + limits.Message);
        }

        return (ProductChangeLog.Build(histories, limits.Value!.Items), "");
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
        // R2.1 Profiles: the Products and the versions of the selected one on the left; the limits and the two
        // create forms on the right. The controls, their states and their actions are the ones above.
        var products = new Card("Products") { Margin = new Padding(0, 0, 0, 10) };
        products.SetBody(_productsList);
        var versions = new Card("Profile versions");
        versions.SetBody(_versionsList);
        var left = new TableLayoutPanel { ColumnCount = 1, RowCount = 2, BackColor = Theme.Bg, Margin = new Padding(0) };
        left.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 60));
        left.RowStyles.Add(new RowStyle(SizeType.Percent, 40));
        products.Dock = versions.Dock = DockStyle.Fill;
        left.Controls.Add(products, 0, 0);
        left.Controls.Add(versions, 0, 1);

        var right = new PageColumn();
        // Editing one Product happens in its editor (double-click, Enter or EDIT). The boxes behind it
        // (_detailsBoxes, the limit boxes) are not shown; the editor fills them and the same save code runs.
        var edit = right.Add(new Section("Edit product"));
        edit.Add(_selectedProductLabel);
        edit.Add(PageKit.Note("Double-click a Product (or select it and press EDIT) to change its values, barcode and "
            + "limits. Every change is kept in its change history."));
        edit.Add(PageKit.Buttons(_editButton, _readBackButton));
        edit.Add(PageKit.HideWhenEmpty(_saveStateLabel));
        RebuildDetailsFields();
        var titles = right.Add(new Section("Titles (shared by every Product)"));
        titles.Add(PageKit.Note("A title is a column for every Product; fill in each Product's value in its editor."));
        titles.Add(PageKit.Buttons(_addTitleButton, _renameTitleButton, _removeTitleButton));
        var product = right.Add(new Section("Create Product"));
        product.Add(PageKit.Field("Product code (scan the product barcode here)", _productCodeBox));
        product.Add(PageKit.Field("Product name", _productNameBox));
        product.Add(PageKit.Buttons(_createProductButton));
        var factory = right.Add(new Section("Create Factory"));
        factory.Add(PageKit.Pair(PageKit.Field("Factory code", _factoryCodeBox), PageKit.Field("Factory name", _factoryNameBox)));
        factory.Add(PageKit.Buttons(_createFactoryButton));
        right.Finish();

        var messages = new MessageStack();
        messages.Add(PageKit.HideWhenEmpty(_readOnlyLabel));
        messages.Add(PageKit.HideWhenEmpty(_feedbackLabel));

        Controls.Add(new PageSplit(left, right, 420));
        Controls.Add(messages);
        Controls.Add(new PageHeader("Product Profiles", _factoryLabel, _refreshButton));
        BackColor = Theme.Bg;

        if (!_enabled)
        {
            _feedbackLabel.Text = "No backend business connection is configured (no station credential).";
        }
    }
}

using System.Globalization;
using Microsoft.Extensions.Options;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Production;

namespace SmartTrack.Client;

/// <summary>
/// Batches in Fake mode: list and create the Batches of the selected Factory,
/// show a Batch and the Products associated with it, add an association, and
/// hand a Batch to the Console as its selection.
///
/// A Batch has no status here because it has none in the backend. The Console's
/// "Batch locked" is a selection lock of this window and is shown as that.
/// </summary>
public sealed class BatchesView : OperatorView
{
    private readonly FakeScanApiClient _api;
    private readonly ProductionConsole _console;
    private readonly ConfigurationEditor _editor;
    private readonly bool _enabled;
    private bool _rendering;
    private bool _busy;
    private int _membersLoad;

    private readonly Label _factoryLabel = NewText("", 900, bold: true);
    private readonly Label _consoleLabel = NewText("", 900);
    private readonly Label _feedbackLabel = NewText("", 900, bold: true);
    private readonly ListView _batchesList;
    private readonly TextBox _batchCodeBox = NewBox();
    private readonly Button _createBatchButton = NewButton("Create Batch", 120);
    private readonly Button _useButton = NewButton("Use on Console", 130);
    private readonly Label _detailsLabel = NewText("Select a Batch in the list.", 330);
    private readonly ListView _membersList;
    private readonly ComboBox _productBox = NewCombo();
    private readonly Button _associateButton = NewButton("Associate Product", 140);

    public BatchesView(
        FakeScanApiClient api, ProductionConsole console, ConfigurationEditor editor, IOptions<ClientOptions> options)
    {
        _api = api;
        _console = console;
        _editor = editor;
        _enabled = options.Value.FakeScanEnabled;
        _batchesList = NewList(("Code", 160), ("Created (UTC)", 150), ("Batch ID", 270));
        _membersList = NewList(("Product code", 130), ("Product name", 200));

        SuspendLayout();
        BuildLayout();
        UseDesignScale();
        ResumeLayout(false);

        _createBatchButton.Click += async (_, _) => await RunAsync(
            token => _editor.CreateBatchAsync(_batchCodeBox.Text, token), () => _batchCodeBox.Text = "");
        _useButton.Click += (_, _) => UseOnConsole();
        _associateButton.Click += async (_, _) => await AssociateAsync();
        _batchesList.SelectedIndexChanged += async (_, _) => await BatchPickedAsync();
        _productBox.SelectedIndexChanged += (_, _) =>
        {
            // Choosing a Product is what makes "Associate Product" available.
            if (!_rendering)
            {
                Render();
            }
        };
        _console.Changed += Console_Changed;
        Render();
    }

    protected override void OnClosing() => _console.Changed -= Console_Changed;

    private void Console_Changed(object? sender, EventArgs e) => OnUi(Render);

    protected override void RenderNow() => Render();

    private Guid? PickedBatch => _batchesList.SelectedItems.Count == 1 ? (Guid)_batchesList.SelectedItems[0].Tag! : null;

    private void Render()
    {
        _rendering = true;
        try
        {
            var factory = _console.Factory;
            _factoryLabel.Text = !_console.FactoriesLoaded ? "The Factory list has not been read from the backend yet."
                : _console.Factories.Count == 0 ? "NO FACTORY EXISTS. Create one in Product Profiles."
                : factory is null ? "No Factory is selected. Select one at the top of the window."
                : $"Selected Factory: {factory.Code} - {factory.Name}";
            _factoryLabel.ForeColor = factory is null ? Color.DarkRed : SystemColors.ControlText;

            var selected = _console.Batch;
            _consoleLabel.Text = selected is null
                ? "Console selection: no Batch."
                : _console.IsBatchLocked
                    ? $"Console selection: {selected.Code}. The selection is LOCKED in this window (Unlock Batch on the Console"
                      + " to change it). This is not a status of the Batch: scans are accepted as usual."
                    : $"Console selection: {selected.Code} (not locked).";

            var picked = PickedBatch;
            var batches = _console.Batches;
            if (!_batchesList.Items.Cast<ListViewItem>().Select(item => (Guid)item.Tag!).SequenceEqual(batches.Select(b => b.Id)))
            {
                _batchesList.BeginUpdate();
                _batchesList.Items.Clear();
                foreach (var batch in batches)
                {
                    _batchesList.Items.Add(new ListViewItem(
                    [
                        batch.Code,
                        batch.CreatedAt?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "",
                        batch.Id.ToString(),
                    ])
                    {
                        Tag = batch.Id,
                        Selected = batch.Id == picked,
                    });
                }

                _batchesList.EndUpdate();
            }

            Fill(_productBox, _console.Products.Select(p => new Choice(p.Id, $"{p.Code} - {p.Name}")), (_productBox.SelectedItem as Choice)?.Id);
            _createBatchButton.Enabled = _batchCodeBox.Enabled = _enabled && factory is not null && !_busy;
            _useButton.Enabled = _enabled && PickedBatch is not null && _console.CanChangeBatch;
            _associateButton.Enabled = _enabled && PickedBatch is not null && _productBox.SelectedItem is not null && !_busy;
            _productBox.Enabled = _enabled && PickedBatch is not null;
        }
        finally
        {
            _rendering = false;
        }
    }

    private void Show(ConsoleResult result)
    {
        _feedbackLabel.ForeColor = result.Ok ? Color.DarkGreen : Color.DarkRed;
        _feedbackLabel.Text = result.Message;
    }

    private async Task RunAsync(Func<CancellationToken, Task<ConsoleResult>> action, Action? onSuccess)
    {
        if (_busy)
        {
            return;
        }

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

                Show(result);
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

    private void UseOnConsole()
    {
        if (PickedBatch is not { } batchId)
        {
            return;
        }

        // The Console decides: it refuses while its Batch selection is locked.
        var result = _console.SelectBatch(batchId);
        Show(result.Ok
            ? ConsoleResult.Done("Selected on the Console. It is not locked: Lock Batch there before starting.")
            : result);
        Render();
    }

    private async Task AssociateAsync()
    {
        if (PickedBatch is not { } batchId || _productBox.SelectedItem is not Choice product)
        {
            return;
        }

        await RunAsync(token => _editor.AssociateAsync(batchId, product.Id, token), null);
        await BatchPickedAsync();
    }

    private async Task BatchPickedAsync()
    {
        if (_rendering)
        {
            return;
        }

        var load = ++_membersLoad;
        Render();
        _membersList.Items.Clear();
        if (PickedBatch is not { } batchId || _console.Batches.FirstOrDefault(b => b.Id == batchId) is not { } batch)
        {
            _detailsLabel.Text = "Select a Batch in the list.";
            return;
        }

        _detailsLabel.Text = $"Batch {batch.Code}: reading its Products...";
        await GuardedAsync(async token =>
        {
            var members = await _api.GetBatchProductsAsync(batchId, token);
            if (load != _membersLoad || IsDisposed)
            {
                return;
            }

            if (!members.IsConfirmed)
            {
                _detailsLabel.Text = $"Batch {batch.Code}: its Products could not be read. {members.Message}";
                return;
            }

            foreach (var product in members.Value!.Items)
            {
                _membersList.Items.Add(new ListViewItem([product.Code, product.Name]));
            }

            _detailsLabel.Text =
                $"Batch {batch.Code}, created {batch.CreatedAt?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC."
                + $" {members.Value.Items.Count} associated Product(s). A Batch can hold several Products."
                + " The association is a record; it does not restrict scanning.";
        });
    }

    private void BuildLayout()
    {
        const int groupWidth = 360;

        var members = new GroupBox { Text = "Products associated with the selected Batch", Width = groupWidth, Height = 170 };
        members.Controls.Add(_membersList);
        var right = new FlowLayoutPanel
        {
            Dock = DockStyle.Right, Width = groupWidth + 30, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, AutoScroll = true, Padding = new Padding(6, 4, 0, 4),
        };
        right.Controls.Add(Group(
            "Create Batch (in the selected Factory)", groupWidth, ("Batch code", _batchCodeBox), ("", Row(_createBatchButton))));
        right.Controls.Add(Group(
            "Selected Batch", groupWidth, ("", _detailsLabel), ("", Row(_useButton)),
            ("", NewText("\"Use on Console\" selects the Batch there. It does not lock it and does not start production.", groupWidth - 30))));
        right.Controls.Add(members);
        right.Controls.Add(Group(
            "Associate a Product with the selected Batch", groupWidth, ("Product", _productBox), ("", Row(_associateButton))));

        var top = new FlowLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(6, 4, 6, 2),
        };
        top.Controls.AddRange([_factoryLabel, _consoleLabel, _feedbackLabel]);

        var batches = new GroupBox { Text = "Batches of the selected Factory", Dock = DockStyle.Fill };
        batches.Controls.Add(_batchesList);
        var centre = new Panel { Dock = DockStyle.Fill };
        centre.Controls.Add(batches);
        centre.Controls.Add(top);

        Controls.Add(centre);
        Controls.Add(right);

        if (!_enabled)
        {
            _feedbackLabel.Text = "Fake scanning is not enabled in this configuration.";
        }
    }
}

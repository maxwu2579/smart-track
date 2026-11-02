using SmartTrack.Client.Ui;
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

    public BatchesView(
        FakeScanApiClient api, ProductionConsole console, ConfigurationEditor editor, IOptions<ClientOptions> options)
    {
        _api = api;
        _console = console;
        _editor = editor;
        _enabled = options.Value.BusinessApiEnabled;
        _batchesList = NewList(("Code", 200), ("Created (UTC)", 170));
        _membersList = NewList(("Product code", 130), ("Product name", 200));

        SuspendLayout();
        BuildLayout();
        UseDesignScale();
        ResumeLayout(false);

        _createBatchButton.Click += async (_, _) => await RunAsync(
            token => _editor.CreateBatchAsync(_batchCodeBox.Text, token), () => _batchCodeBox.Text = "");
        _useButton.Click += (_, _) => UseOnConsole();
        _batchesList.SelectedIndexChanged += async (_, _) => await BatchPickedAsync();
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
            _factoryLabel.ForeColor = factory is null ? Theme.BadText : Theme.Ink;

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
                    ])
                    {
                        Tag = batch.Id,
                        Selected = batch.Id == picked,
                    });
                }

                _batchesList.EndUpdate();
            }

            _createBatchButton.Enabled = _batchCodeBox.Enabled = _enabled && factory is not null && !_busy;
            _useButton.Enabled = _enabled && PickedBatch is not null && _console.CanChangeBatch;
        }
        finally
        {
            _rendering = false;
        }
    }

    private void Show(ConsoleResult result)
    {
        _feedbackLabel.ForeColor = result.Ok ? Theme.GoodText : Theme.BadText;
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
        // Selected: the Console opens, where the Batch is locked and production started.
        Show(result.Ok ? ConsoleResult.Done() : result);
        Render();
        if (result.Ok)
        {
            OpenConsoleRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Raised after "Use on Console" selected the Batch there.</summary>
    public event EventHandler? OpenConsoleRequested;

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
                + $" {members.Value.Items.Count} associated Product(s).";
        });
    }

    private void BuildLayout()
    {
        // R2.1 Batches: the Batches on the left; the selected Batch with its Products, the association and the
        // create form on the right. The controls, their states and their actions are the ones above.
        var batches = new Card("Batches of the selected Factory");
        batches.SetBody(_batchesList);

        var right = new PageColumn();
        var selected = right.Add(new Section("Selected Batch"));
        selected.Add(_detailsLabel);
        _membersList.Dock = DockStyle.None;
        _membersList.Height = 150;
        // Associated when production starts with the Console's Product; listed here, not edited.
        selected.Add(PageKit.Caption("Products in this Batch"));
        selected.Add(_membersList);
        ((DarkButton)_useButton).Kind = ButtonKind.Primary;
        selected.Add(PageKit.Buttons(_useButton));
        var create = right.Add(new Section("Create Batch (in the selected Factory)"));
        create.Add(PageKit.Field("Batch code", _batchCodeBox));
        create.Add(PageKit.Buttons(_createBatchButton));
        right.Finish();

        var messages = new MessageStack();
        _consoleLabel.ForeColor = Theme.InfoText;
        messages.Add(_consoleLabel);
        messages.Add(PageKit.HideWhenEmpty(_feedbackLabel));

        Controls.Add(new PageSplit(batches, right, 420));
        Controls.Add(messages);
        Controls.Add(new PageHeader("Batches", _factoryLabel));
        BackColor = Theme.Bg;

        if (!_enabled)
        {
            _feedbackLabel.Text = "No backend business connection is configured (no station credential).";
        }
    }
}

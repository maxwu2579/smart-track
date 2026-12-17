using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Options;
using SmartTrack.Client.Ui;
using SmartTrack.ClientCore.Configuration;
using SmartTrack.ClientCore.Production;
using SmartTrack.ClientCore.Scanning;

namespace SmartTrack.Client;

/// <summary>
/// Settings › Image archive: where the camera pictures are kept with their scans, which ones, and for how long (by age
/// and by size). Opening a result (Live results or History) shows its picture from here. Display only: nothing here
/// affects a scan, a decision or a Reject.
/// </summary>
public sealed class ImageArchiveSettingsView : OperatorView
{
    private const string CustomChoice = "Custom (days)...";
    private const string NeverChoice = "Never (size limit only)";

    private readonly ImageArchive _archive;
    private readonly string _previewFolder;
    private readonly CheckBox _enabled = new()
    {
        AutoSize = true, ForeColor = Theme.Ink, Font = Theme.Body(10.5f, FontStyle.Bold), Margin = new Padding(0, 6, 0, 2),
        Text = "Save camera pictures", UseMnemonic = false,
    };
    private readonly TextBox _folder = NewBox();
    private readonly Button _browse = NewButton("Choose folder");
    private readonly Button _open = NewButton("Open folder");
    private readonly ComboBox _scope = NewCombo();
    private readonly ComboBox _retention = NewCombo();
    private readonly TextBox _customDays = NewBox();
    private readonly CheckBox _limitOn = new()
    {
        AutoSize = true, ForeColor = Theme.Ink, Font = Theme.Body(10.5f), Margin = new Padding(0, 6, 0, 2),
        Text = "Limit the archive size", UseMnemonic = false,
    };
    private readonly TextBox _limitGb = NewBox();
    private readonly Button _save = NewButton("Save");
    private readonly Button _discard = NewButton("Discard changes");
    private readonly Button _cleanNow = NewButton("Clean up now");
    private readonly Button _refresh = NewButton("Refresh");
    private readonly Label _result = NewText("", 600, bold: true);
    private readonly Label _usage = NewText("", 600);
    private readonly Label _source = NewText("", 600);
    private int _usageRequest;

    public ImageArchiveSettingsView(ImageArchive archive, IOptions<CameraOptions>? cameraOptions = null)
    {
        _archive = archive;
        _previewFolder = cameraOptions?.Value.ImagePreview.Folder ?? "";
        _scope.Items.AddRange(["All pictures", "RED and NO_READ only"]);
        _retention.Items.AddRange([
            .. ImageArchiveSettings.RetentionChoices.Select(days => (object)Days(days)), CustomChoice, NeverChoice]);
        _customDays.MaxLength = 4;
        _limitGb.MaxLength = 6;
        _folder.MaxLength = 240;

        SuspendLayout();
        BuildLayout();
        UseDesignScale();
        ResumeLayout(false);

        _retention.SelectedIndexChanged += (_, _) => _customDays.Enabled = Equals(_retention.SelectedItem, CustomChoice);
        _limitOn.CheckedChanged += (_, _) => _limitGb.Enabled = _limitOn.Checked;
        _browse.Click += (_, _) => ChooseFolder();
        _open.Click += (_, _) => OpenFolder();
        _save.Click += (_, _) => Save();
        _discard.Click += (_, _) => { Show(_archive.Settings); _result.Text = ""; };
        _cleanNow.Click += async (_, _) => await CleanNowAsync();
        _refresh.Click += (_, _) => RefreshUsage();
        Show(_archive.Settings);
        RenderNow();
    }

    private static string Days(int days) => days == 1 ? "1 day" : $"{days} days";

    protected override void RenderNow()
    {
        _source.Text = _previewFolder.Length == 0
            ? "No camera pictures arrive: the image preview folder is not set (Settings › Camera › Image preview). "
              + "The archive keeps pictures once the camera sends them."
            : $"Camera pictures arrive in {_previewFolder} (a mailbox: Smart Track removes each picture once read). "
              + "The archive keeps its own copy, named by date, result, barcode and scan.";
        if (_archive.LoadProblem is { } problem && _result.Text.Length == 0)
        {
            _result.ForeColor = Theme.WarnText;
            _result.Text = problem;
        }

        RefreshUsage();
    }

    private void Show(ImageArchiveSettings settings)
    {
        _enabled.Checked = settings.Enabled;
        _folder.Text = settings.Folder;
        _scope.SelectedIndex = settings.Scope == ImageArchiveScope.RejectsOnly ? 1 : 0;
        if (settings.RetentionDays is not { } days)
        {
            _retention.SelectedItem = NeverChoice;
            _customDays.Text = "";
        }
        else if (ImageArchiveSettings.RetentionChoices.Contains(days))
        {
            _retention.SelectedItem = Days(days);
            _customDays.Text = "";
        }
        else
        {
            _retention.SelectedItem = CustomChoice;
            _customDays.Text = days.ToString(CultureInfo.InvariantCulture);
        }

        _customDays.Enabled = Equals(_retention.SelectedItem, CustomChoice);
        _limitOn.Checked = settings.MaxGigabytes is not null;
        _limitGb.Text = (settings.MaxGigabytes ?? ImageArchiveSettings.DefaultMaxGigabytes).ToString(CultureInfo.InvariantCulture);
        _limitGb.Enabled = _limitOn.Checked;
    }

    /// <summary>The settings in the form, or why they cannot be used.</summary>
    private (ImageArchiveSettings? Settings, string? Problem) Read()
    {
        int? days;
        if (Equals(_retention.SelectedItem, NeverChoice))
        {
            days = null;
        }
        else if (Equals(_retention.SelectedItem, CustomChoice))
        {
            if (!int.TryParse(_customDays.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var custom))
            {
                return (null, "Type the number of days to keep pictures (a whole number).");
            }

            days = custom;
        }
        else
        {
            days = ImageArchiveSettings.RetentionChoices.FirstOrDefault(d => Equals(_retention.SelectedItem, Days(d)));
            if (days == 0)
            {
                return (null, "Choose how long pictures are kept.");
            }
        }

        int? gigabytes = null;
        if (_limitOn.Checked)
        {
            if (!int.TryParse(_limitGb.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var gb))
            {
                return (null, "Type the size limit in GB (a whole number).");
            }

            gigabytes = gb;
        }

        if (days is null && gigabytes is null)
        {
            return (null, "Choose a time limit, a size limit or both: otherwise the pictures fill the disk.");
        }

        var settings = new ImageArchiveSettings(
            _enabled.Checked, _folder.Text.Trim(), _scope.SelectedIndex == 1 ? ImageArchiveScope.RejectsOnly : ImageArchiveScope.All,
            days, gigabytes);
        return settings.Problem() is { } problem ? (null, problem) : (settings, null);
    }

    private void Save()
    {
        var (settings, problem) = Read();
        if (settings is null)
        {
            ShowResult(problem!, Tone.Bad);
            return;
        }

        if (_archive.Save(settings) is { } failed)
        {
            ShowResult(failed, Tone.Bad);
            return;
        }

        Show(_archive.Settings);
        ShowResult("Saved. It applies now; pictures outside the limits are removed in the background.", Tone.Good);
        RefreshUsage();
    }

    private async Task CleanNowAsync()
    {
        _cleanNow.Enabled = false;
        try
        {
            var removed = await Task.Run(_archive.Cleanup);
            ShowResult(removed == 0 ? "Nothing to remove: every picture is within the limits." : $"{removed} picture(s) removed.", Tone.Good);
        }
        finally
        {
            _cleanNow.Enabled = true;
        }

        RefreshUsage();
    }

    private void ShowResult(string text, Tone tone)
    {
        _result.ForeColor = Theme.Tone(tone).Fore;
        _result.Text = text;
    }

    private void RefreshUsage()
    {
        var request = ++_usageRequest;
        var folder = _archive.Settings.Folder;
        _usage.Text = "Counting the pictures...";
        _ = Task.Run(() => (Usage: _archive.Usage(), Free: FreeSpace(folder))).ContinueWith(task =>
        {
            if (task.IsCompletedSuccessfully)
            {
                OnUi(() =>
                {
                    if (request == _usageRequest)
                    {
                        _usage.Text = Describe(folder, task.Result.Usage, task.Result.Free);
                    }
                });
            }
        }, TaskScheduler.Default);
    }

    private static string Describe(string folder, ImageArchiveUsage usage, long? free)
    {
        var lines = new List<string> { $"Folder: {folder}" };
        lines.Add(usage.Problem ?? $"{usage.Files:N0} picture(s), {SizeText(usage.Bytes)}"
                  + (usage.Oldest is { } oldest ? $", oldest from {oldest:yyyy-MM-dd}" : ""));
        if (free is { } bytes)
        {
            lines.Add($"Free space on the drive: {SizeText(bytes)}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static long? FreeSpace(string folder)
    {
        try
        {
            return Path.GetPathRoot(Path.GetFullPath(folder)) is { Length: > 0 } root && new DriveInfo(root) is { IsReady: true } drive
                ? drive.AvailableFreeSpace
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string SizeText(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        _ => $"{bytes / 1024.0:0} KB",
    };

    private void ChooseFolder()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Folder for the archived camera pictures (for example on drive D:)",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };
        if (_folder.Text.Trim() is { Length: > 0 } current && Directory.Exists(current))
        {
            dialog.SelectedPath = current;
        }

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        var chosen = dialog.SelectedPath;
        // A drive's root is never used as is: the archive gets its own folder there (cleanup stays inside it).
        if (string.Equals(chosen.TrimEnd('\\'), Path.GetPathRoot(chosen)?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            chosen = Path.Combine(chosen, ImageArchiveSettings.FolderName);
        }

        _folder.Text = chosen;
        ShowResult("Folder chosen. Press Save to use it.", Tone.Info);
    }

    private void OpenFolder()
    {
        var folder = _archive.Settings.Folder;
        try
        {
            Directory.CreateDirectory(folder);
            using var _ = Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                                              or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ShowResult($"The folder {folder} cannot be opened: {exception.Message}", Tone.Bad);
        }
    }

    private void BuildLayout()
    {
        var left = new PageColumn();
        var archive = left.Add(new Section("Image archive"));
        archive.Add(PageKit.Note("Double-click a result in the Console or in History to see its picture. "
                                 + "Pictures are kept here with their scans and removed automatically."));
        archive.Add(_enabled);
        archive.Add(PageKit.Field("Save pictures in", _folder));
        archive.Add(PageKit.Buttons(_browse, _open));
        archive.Add(PageKit.Field("Pictures to keep", _scope));

        var cleanup = left.Add(new Section("Automatic cleanup"));
        cleanup.Add(PageKit.Pair(PageKit.Field("Delete after", _retention), PageKit.Field("Custom days", _customDays)));
        cleanup.Add(_limitOn);
        cleanup.Add(PageKit.Field("Size limit (GB)", _limitGb));
        cleanup.Add(PageKit.Note("Above the size limit, the oldest pictures are removed first. A picture is about 30-100 KB (a BMP about 900 KB). At 3 bottles a second, a full day of all pictures is a few GB; "
                                 + "RED and NO_READ only is far less."));
        ((DarkButton)_save).Kind = ButtonKind.Primary;
        cleanup.Add(PageKit.Buttons(_save, _discard));
        cleanup.Add(PageKit.HideWhenEmpty(_result));
        left.Finish();

        var right = new PageColumn();
        var usage = right.Add(new Section("In the archive now"));
        usage.Add(_usage);
        usage.Add(PageKit.Buttons(_refresh, _cleanNow));
        var source = right.Add(new Section("Where the pictures come from"));
        source.Add(_source);
        right.Finish();

        Controls.Add(new PageSplit(left, right, even: true));
        Controls.Add(new PageHeader("Image archive", new Label { AutoSize = true, Text = "" }));
        BackColor = Theme.Bg;
    }
}

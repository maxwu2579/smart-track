using SmartTrack.Client.Ui;

namespace SmartTrack.Client;

/// <summary>
/// Settings: Camera, PLC, Fixed Fields and Diagnostics under one top-bar page, chosen with a row of tabs. Layout only:
/// every section is the existing view, created once and only shown or hidden.
/// </summary>
internal sealed class SettingsView : UserControl
{
    private readonly FlowLayoutPanel _tabs = new()
    {
        Dock = DockStyle.Top, AutoSize = true, WrapContents = true, BackColor = Theme.Bg, Padding = new Padding(12, 6, 12, 0),
    };

    private readonly Panel _body = new() { Dock = DockStyle.Fill, BackColor = Theme.Bg };
    private readonly Dictionary<string, (Control View, DarkButton Tab)> _sections = [];

    public SettingsView()
    {
        BackColor = Theme.Bg;
        ForeColor = Theme.Ink;
        Controls.Add(_body);
        PageKit.FitHiddenPages(_body);
        Controls.Add(_tabs);
        _tabs.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Line);
            e.Graphics.DrawLine(pen, 0, _tabs.Height - 1, _tabs.Width, _tabs.Height - 1);
        };
    }

    /// <summary>The section shown now.</summary>
    public string Current { get; private set; } = "";

    private readonly HashSet<string> _visibleTabs = [];
    public IEnumerable<string> Keys => _sections.Keys;
    public event EventHandler<string>? PageRequested;

    public bool Has(string key) => _sections.ContainsKey(key);

    public void Add(string key, string title, Control view)
    {
        view.Dock = DockStyle.Fill;
        view.Visible = false;
        _body.Controls.Add(view);
        var tab = new DarkButton(title, ButtonKind.Nav, 10f)
        {
            AutoSize = true, Margin = new Padding(0, 0, 4, 0), Padding = new Padding(16, 0, 16, 0), TouchHeight = 48, UseMnemonic = false,
            AccessibleName = $"Settings: {title}",
        };
        tab.Click += (_, _) =>
        {
            // The tab shows the choice at once: opening a section can take a moment, and a tab that went back to the
            // old section meanwhile read as a click that did nothing.
            Mark(key);
            _tabs.Update();
            PageRequested?.Invoke(this, key);
        };
        _tabs.Controls.Add(tab);
        _sections[key] = (view, tab);
        _visibleTabs.Add(key);
        if (Current.Length == 0)
        {
            Show(key);
        }
    }

    /// <summary>Shows or hides a section's tab (a SUPER-only section for other roles); a hidden current section gives way to the first.</summary>
    public void SetTabVisible(string key, bool visible)
    {
        if (!_sections.TryGetValue(key, out var section))
        {
            return;
        }

        section.Tab.Visible = visible;
        if (visible) _visibleTabs.Add(key); else _visibleTabs.Remove(key);
        if (visible && Current.Length == 0) Show(key);
        if (!visible && Current == key)
        {
            var next = _sections.Keys.FirstOrDefault(_visibleTabs.Contains);
            Current = "";
            foreach (var value in _sections.Values) value.View.Visible = false;
            if (next is not null) Show(next);
        }
    }

    /// <summary>Highlights the tab of <paramref name="key"/> only; the shown section does not change.</summary>
    public void Mark(string key)
    {
        foreach (var (name, (_, tab)) in _sections)
        {
            tab.Selected = name == key;
        }
    }

    public void Show(string key)
    {
        if (!_sections.ContainsKey(key) || !_visibleTabs.Contains(key))
        {
            return;
        }

        Current = key;
        foreach (var (name, (view, tab)) in _sections)
        {
            view.Visible = name == key;
            tab.Selected = name == key;
        }
    }
}

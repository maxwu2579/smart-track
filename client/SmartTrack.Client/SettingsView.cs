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
        Controls.Add(_tabs);
        _tabs.Paint += (_, e) =>
        {
            using var pen = new Pen(Theme.Line);
            e.Graphics.DrawLine(pen, 0, _tabs.Height - 1, _tabs.Width, _tabs.Height - 1);
        };
    }

    /// <summary>The section shown now.</summary>
    public string Current { get; private set; } = "";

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
        tab.Click += (_, _) => Show(key);
        _tabs.Controls.Add(tab);
        _sections[key] = (view, tab);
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
        if (!visible && Current == key)
        {
            Show(_sections.First(s => s.Value.Tab.Visible).Key);
        }
    }

    public void Show(string key)
    {
        if (!_sections.ContainsKey(key))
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

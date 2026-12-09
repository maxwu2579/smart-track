using Microsoft.Extensions.DependencyInjection;

namespace SmartTrack.Client.Ui;

/// <summary>
/// Builds a page from the container when it is wanted, not when the window opens. Registered for every page type
/// (Program.BuildHost), so the window's constructor takes a factory where it used to take the page itself.
/// </summary>
public sealed class PageFactory<T>(IServiceProvider services) where T : Control
{
    public T Create() => services.GetRequiredService<T>();
}

/// <summary>A page place that can be made ready ahead of its first opening.</summary>
internal interface IPreparablePage
{
    bool Prepared { get; }

    void Prepare();
}

/// <summary>
/// The place of a page that is built the first time it is shown. Building every page took most of the start
/// (about 8 s of 11 on the development computer); the window now opens with the pages it shows first, and the others
/// are built when they are opened. A page built later catches up with ClientCore when it is shown, as every page
/// already does after missing changes while hidden (OperatorView.RenderNow).
/// </summary>
internal sealed class DeferredPage<T> : Panel, IPreparablePage where T : Control
{
    private readonly Func<T> _create;
    private readonly Action<T>? _built;
    private T? _page;
    private bool _prepared;

    public DeferredPage(Func<T> create, Action<T>? built = null)
    {
        _create = create;
        _built = built;
        Dock = DockStyle.Fill;
        Margin = new Padding(0);
        BackColor = Theme.Bg;
    }

    /// <summary>The page if it has been built; null before it was first shown.</summary>
    public T? Built => _page;

    /// <summary>The page, built now if it was not yet.</summary>
    public T Page => _page ?? Build();

    public bool Prepared => _prepared || IsDisposed;

    /// <summary>
    /// Builds the page while it is hidden and creates its windows (MainForm does this while the window is idle after it
    /// opened), so opening it the first time only lays it out and paints it: about 0.5 s instead of up to 3 s on the
    /// 4K development screen. A page that has its windows renders its changes while hidden, as every page did once it
    /// had been opened.
    /// </summary>
    public void Prepare()
    {
        if (Prepared)
        {
            return;
        }

        _ = Page;
        CreateHandles(this);
        _prepared = true;
    }

    private static void CreateHandles(Control control)
    {
        _ = control.Handle;
        foreach (Control child in control.Controls)
        {
            CreateHandles(child);
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        // Only when really on screen: while the window is being put together, a section made current in a Settings page
        // that has no parent yet reads as visible.
        if (Visible && _page is null && !IsDisposed && FindForm() is { Visible: true })
        {
            Build();
        }
    }

    private T Build()
    {
        var page = _create();
        _page = page;
        page.Dock = DockStyle.Fill;
        // Added hidden, then shown: the page's own VisibleChanged runs with its window created, as when a built page
        // is shown, so pages that read their data when shown (and catch up in RenderNow) do so now.
        page.Visible = false;
        Controls.Add(page);
        // Built while hidden (Prepare): at the size it will be shown at, not the 150 px a new control has.
        PageKit.FitView(this);
        _built?.Invoke(page);
        page.Visible = true;
        return page;
    }
}

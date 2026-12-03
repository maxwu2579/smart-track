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

/// <summary>
/// The place of a page that is built the first time it is shown. Building every page took most of the start
/// (about 8 s of 11 on the development computer); the window now opens with the pages it shows first, and the others
/// are built when they are opened. A page built later catches up with ClientCore when it is shown, as every page
/// already does after missing changes while hidden (OperatorView.RenderNow).
/// </summary>
internal sealed class DeferredPage<T> : Panel where T : Control
{
    private readonly Func<T> _create;
    private readonly Action<T>? _built;
    private T? _page;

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
        _built?.Invoke(page);
        page.Visible = true;
        return page;
    }
}

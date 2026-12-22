namespace SmartTrack.Client.Ui;

/// <summary>Keep the row identity in view and page wide tables without altering their data or selection.</summary>
internal sealed class ColumnPages
{
    private readonly ListView _list;
    private readonly DarkButton _next = new("Columns", ButtonKind.Neutral, 9f)
        { AutoSize = true, TouchHeight = 44, Dock = DockStyle.Top, Visible = false };
    private readonly int[] _order;
    private readonly Dictionary<string, int> _preferred = [];
    private int _page;
    private bool _fitting;

    private ColumnPages(ListView list, int[] first)
    {
        _list = list;
        _order = first;
        list.Tag = this;
        _next.Click += (_, _) => { _page++; Fit(); };
        list.ColumnWidthChanged += (_, e) =>
        {
            if (_fitting || !list.IsHandleCreated || e.ColumnIndex < 0 || e.ColumnIndex >= list.Columns.Count) return;
            var column = list.Columns[e.ColumnIndex];
            if (column.Width == 0 || !list.Visible) return;
            _preferred[column.Text] = column.Width;
            list.BeginInvoke(Fit);
        };
    }

    public static Control Wrap(ListView list, params int[] first)
    {
        var pages = new ColumnPages(list, first);
        var panel = new Panel { Dock = DockStyle.Fill, BackColor = Theme.Panel };
        panel.Controls.Add(list);
        panel.Controls.Add(pages._next);
        return panel;
    }

    public void Fit()
    {
        // A newly added page may make the vertical scroll bar appear after EndUpdate.
        var width = _list.Width - Math.Max(SystemInformation.VerticalScrollBarWidth, PageKit.Px(_list, 20)) - 4;
        var count = _list.Columns.Count;
        if (_fitting || !_list.IsHandleCreated || count < 2 || width < 100) return;
        _fitting = true;
        try
        {
            var order = _order.Where(i => i > 0 && i < count)
                .Concat(Enumerable.Range(1, count - 1).Except(_order));
            var widths = _list.Columns.Cast<ColumnHeader>().Select(c =>
                Math.Max(PageKit.Px(_list, 104), TextRenderer.MeasureText(c.Text, Theme.Head(8.5f, FontStyle.Bold)).Width + 18)).ToArray();
            // The history table starts with a timestamp. Product code and version need less space.
            if (_order.Length > 0 && count > 12)
            {
                widths[0] = widths[1] = PageKit.Px(_list, 188);
                widths[5] = PageKit.Px(_list, 148);
                widths[11] = PageKit.Px(_list, 185);
                widths[12] = PageKit.Px(_list, 236);
            }
            for (int i = 0; i < count; i++)
                if (_preferred.TryGetValue(_list.Columns[i].Text, out int preferred))
                    widths[i] = Math.Max(widths[i], preferred);
            widths[0] = Math.Min(widths[0], width / 2);
            var groups = new List<List<int>> { new() { 0 } };
            int used = widths[0];
            foreach (var i in order)
            {
                widths[i] = Math.Min(width - widths[0], widths[i]);
                if (used + widths[i] > width)
                {
                    groups.Add([0]);
                    used = widths[0];
                }
                groups[^1].Add(i);
                used += widths[i];
            }

            _page %= groups.Count;
            _next.Visible = groups.Count > 1;
            _next.Text = $"Columns {_page + 1}/{groups.Count}  ·  Next →";
            var current = groups[_page];
            var extra = width - current.Sum(i => widths[i]);
            for (var i = 0; i < count; i++)
            {
                int target = current.Contains(i) ? widths[i] + extra / current.Count : 0;
                if (_list.Columns[i].Width != target) _list.Columns[i].Width = target;
            }
        }
        finally { _fitting = false; }
    }
}

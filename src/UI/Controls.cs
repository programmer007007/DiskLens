namespace DiskLens;

public sealed class BufferedListView : ListView
{
    public BufferedListView()
    {
        DoubleBuffered = true;
        View = View.Details;
        FullRowSelect = true;
        HideSelection = false;
        MultiSelect = false;
        VirtualMode = true;
    }
}

/// <summary>Displays a rendered treemap bitmap, hit-tests clicks and draws selection / extension highlights.</summary>
public sealed class TreemapPanel : Control
{
    Bitmap? _bmp;
    List<MapHit> _hits = new();
    RectangleF? _sel;
    int _highlightExt = -1;
    readonly System.Windows.Forms.Timer _debounce = new() { Interval = 200 };
    public string Placeholder = "Select a drive or folder to scan (File > Open)";

    public event Action<DirNode, int>? ItemClicked;
    public event Action<DirNode, int>? ItemDoubleClicked;
    public event Action<string>? Hover;
    public event Action? NeedsRender;

    public TreemapPanel()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Color.FromArgb(32, 32, 32);
        _debounce.Tick += (_, _) => { _debounce.Stop(); NeedsRender?.Invoke(); };
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (Width > 0 && Height > 0) { _debounce.Stop(); _debounce.Start(); }
    }

    public void SetImage(Bitmap? bmp, List<MapHit> hits)
    {
        _bmp?.Dispose();
        _bmp = bmp; _hits = hits; _sel = null;
        Invalidate();
    }

    public Bitmap? Image => _bmp;

    public void Select(DirNode? dir, int file)
    {
        _sel = null;
        if (dir != null)
            foreach (ref readonly var h in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_hits))
                if (h.Dir == dir && h.File == file) { _sel = new RectangleF(h.X, h.Y, h.W, h.H); break; }
        Invalidate();
    }

    public void HighlightExt(int ext) { _highlightExt = ext; Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        if (_bmp == null)
        {
            g.Clear(BackColor);
            TextRenderer.DrawText(g, Placeholder, Font, ClientRectangle, Color.Gainsboro, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return;
        }
        g.DrawImageUnscaled(_bmp, 0, 0);
        if (_highlightExt > 0)
        {
            using var pen = new Pen(Color.White, 1);
            int drawn = 0;
            foreach (ref readonly var h in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_hits))
                if (h.Ext == _highlightExt && h.W >= 2 && h.H >= 2 && drawn++ < 50000)
                    g.DrawRectangle(pen, h.X, h.Y, h.W - 1, h.H - 1);
        }
        if (_sel is RectangleF r)
        {
            using var pen = new Pen(Color.White, 2) { Alignment = System.Drawing.Drawing2D.PenAlignment.Inset };
            g.DrawRectangle(pen, r.X, r.Y, Math.Max(2, r.Width), Math.Max(2, r.Height));
            using var pen2 = new Pen(Color.Black, 1) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dot };
            g.DrawRectangle(pen2, r.X, r.Y, Math.Max(2, r.Width), Math.Max(2, r.Height));
        }
    }

    MapHit? HitTest(Point p)
    {
        for (int i = _hits.Count - 1; i >= 0; i--)
            if (_hits[i].Contains(p.X, p.Y)) return _hits[i];
        return null;
    }

    Point _lastHover;
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (e.Location == _lastHover) return;
        _lastHover = e.Location;
        if (HitTest(e.Location) is MapHit h)
            Hover?.Invoke(h.File >= 0 ? $"{h.Dir.FilePath(h.File)}   {Fmt.Size(h.Dir.Files[h.File].Size)}" : $"{h.Dir.FullPath}   {Fmt.Size(h.Dir.Size)}");
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (HitTest(e.Location) is MapHit h) ItemClicked?.Invoke(h.Dir, h.File);
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (HitTest(e.Location) is MapHit h) ItemDoubleClicked?.Invoke(h.Dir, h.File);
    }
}

/// <summary>Small helpers for building dialogs in code.</summary>
public static class Ui
{
    public static Button Btn(string text, DialogResult r = DialogResult.None, EventHandler? click = null)
    {
        var b = new Button { Text = text, DialogResult = r, AutoSize = true, MinimumSize = new Size(90, 28), Margin = new Padding(6, 3, 0, 3) };
        if (click != null) b.Click += click;
        return b;
    }

    public static FlowLayoutPanel ButtonRow(params Control[] buttons)
    {
        var p = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(8) };
        p.Controls.AddRange(buttons);
        return p;
    }

    public static Label Lbl(string text, bool bold = false) =>
        new() { Text = text, AutoSize = true, Margin = new Padding(3, 8, 3, 3), Font = bold ? new Font(SystemFonts.MessageBoxFont!, FontStyle.Bold) : SystemFonts.MessageBoxFont };

    public static Color SafetyColor(string s) => s.ToLowerInvariant() switch
    {
        "safe" => Color.FromArgb(0, 140, 60),
        "caution" => Color.FromArgb(200, 120, 0),
        "unsafe" => Color.FromArgb(200, 30, 30),
        _ => SystemColors.ControlText,
    };
}

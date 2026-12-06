using System.Diagnostics;
using Microsoft.VisualBasic.FileIO;

namespace DiskLens;

public readonly record struct Row(DirNode Dir, int FileIndex, int Depth)
{
    public bool IsFile => FileIndex >= 0;
}

public sealed class MainForm : Form
{
    readonly AppSettings _settings = AppSettings.Load();
    DirNode? _root, _mapRoot;
    List<string> _lastPaths = new();
    readonly List<Row> _rows = new();
    List<ExtStat> _extStats = new();
    int[] _extColors = [];
    readonly Dictionary<int, string> _typeNames = new();
    readonly Dictionary<string, AiVerdict> _verdicts = new(StringComparer.OrdinalIgnoreCase);
    CancellationTokenSource? _scanCts, _renderCts;
    ScanProgress? _progress;
    readonly Stopwatch _scanWatch = new();
    int _sortCol = 3;
    bool _sortDesc = true;
    int _selIndex = -1;                       // focused row
    readonly HashSet<int> _selected = new();  // all selected rows (multi-select for delete)
    ChatForm? _chat;

    readonly BufferedListView _tree = new();
    readonly BufferedListView _ext = new();
    readonly TreemapPanel _map = new() { Dock = DockStyle.Fill };
    readonly SplitContainer _splitMain = new() { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
    readonly SplitContainer _splitTop = new() { Dock = DockStyle.Fill };
    readonly ToolStripStatusLabel _status = new() { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    readonly ToolStripStatusLabel _totals = new();
    readonly ToolStripProgressBar _bar = new() { Style = ProgressBarStyle.Marquee, Visible = false, Width = 120 };
    readonly System.Windows.Forms.Timer _progressTimer = new() { Interval = 250 };
    readonly ContextMenuStrip _itemMenu = new();
    readonly string[] _startArgs;

    static readonly Color[] DepthColors =
    [
        Color.FromArgb(60, 60, 200), Color.FromArgb(160, 50, 50), Color.FromArgb(40, 140, 60), Color.FromArgb(140, 140, 40),
        Color.FromArgb(140, 60, 140), Color.FromArgb(40, 130, 140), Color.FromArgb(200, 120, 40), Color.FromArgb(100, 100, 100),
    ];

    public MainForm(string[] args)
    {
        _startArgs = args;
        Text = "DiskLens";
        Size = new Size(1500, 950);
        StartPosition = FormStartPosition.CenterScreen;
        Font = SystemFonts.MessageBoxFont;
        KeyPreview = true;
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application; } catch { Icon = SystemIcons.Application; }
        ScanCache.CustomDir = _settings.CacheDir;

        BuildMenus();
        BuildTree();
        BuildExtList();

        _splitTop.Panel1.Controls.Add(_tree);
        _splitTop.Panel2.Controls.Add(_ext);
        _splitMain.Panel1.Controls.Add(_splitTop);
        _splitMain.Panel2.Controls.Add(_map);
        Controls.Add(_splitMain);
        var ss = new StatusStrip();
        ss.Items.AddRange([_status, _bar, _totals]);
        Controls.Add(ss);
        Controls.SetChildIndex(_splitMain, 0);

        _map.NeedsRender += RenderMap;
        _map.ItemClicked += (d, f) => SelectNode(d, f);
        _map.ItemDoubleClicked += (d, f) => { SelectNode(d, f); if (f < 0) ZoomTo(d); };
        _map.Hover += s => _status.Text = s;
        _map.ContextMenuStrip = _itemMenu;

        _progressTimer.Tick += (_, _) => UpdateProgress();
        Load += (_, _) =>
        {
            _splitMain.SplitterDistance = (int)(ClientSize.Height * 0.62);
            _splitTop.SplitterDistance = (int)(ClientSize.Width * 0.7);
        };
        Shown += (_, _) =>
        {
            if (_startArgs.Length > 0) OpenPaths(_startArgs.ToList(), useCache: true);
            else if (_settings.UseScanCache && ScanCache.Last() is ScanCache.Info last) LoadCached(last);
            else OpenScan();
        };
        FormClosing += (_, _) =>
        {
            _scanCts?.Cancel(); _renderCts?.Cancel(); _refreshCts?.Cancel();
            if (_cacheDirty && _root != null) { try { ScanCache.Save(_root, _lastPaths); } catch { } } // flush pending changes (deletes)
        };
        _cacheTimer.Tick += (_, _) => { _cacheTimer.Stop(); SaveCacheAsync(); };
        UpdateTitle();
    }

    // ================================================================== menus / toolbar

    void BuildMenus()
    {
        var menu = new MenuStrip();
        ToolStripMenuItem M(string text, Action? a = null, Keys keys = Keys.None)
        {
            var i = new ToolStripMenuItem(text);
            if (a != null) i.Click += (_, _) => a();
            if (keys != Keys.None) i.ShortcutKeys = keys;
            return i;
        }

        var file = M("&File");
        file.DropDownItems.AddRange([
            M("&Open / Select drives…", OpenScan, Keys.Control | Keys.O),
            M("&Refresh scan (keeps showing results meanwhile)", RefreshAll, Keys.Control | Keys.F5),
            M("Full &rescan (clear view)", () => { if (_lastPaths.Count > 0) StartScan(_lastPaths); }),
            ReopenMenuItem(),
            M("Scan cache &folder…", ChooseCacheDir),
            M("Clear scan &cache", () => { ScanCache.DeleteAll(); _cachedAt = null; UpdateTitle(); _status.Text = "Scan cache cleared (" + ScanCache.Dir + ")"; }),
            M("&Stop scan", () => _scanCts?.Cancel()),
            new ToolStripSeparator(),
            M("&Export…", ExportCmd, Keys.Control | Keys.E),
            new ToolStripSeparator(),
            M("Restart as &administrator (scan protected folders)", RestartAsAdmin),
            M("E&xit", Close),
        ]);
        var edit = M("&Edit");
        edit.DropDownItems.AddRange([
            M("&Copy path", () => WithSel((d, f) => Clipboard.SetText(PathOf(d, f))), Keys.Control | Keys.C),
        ]);
        var clean = M("&Clean Up");
        clean.DropDownItems.AddRange([
            M("Open in &Explorer", () => WithSel(OpenInExplorer)),
            M("&Open", () => WithSel(OpenShell)),
            M("Open &terminal here", () => WithSel(OpenTerminal)),
            new ToolStripSeparator(),
            M("&Check usage (is it in use?)", () => WithSel(CheckUsage), Keys.Control | Keys.U),
            M("Explain with &AI", () => WithSel(Explain), Keys.Control | Keys.I),
            M("AI: classify &subfolders", () => WithSel((d, f) => ClassifyChildren(d)), Keys.Control | Keys.Shift | Keys.I),
            new ToolStripSeparator(),
            M("Rescan &folder", () => WithSel((d, f) => RescanNode(d)), Keys.F5),
            new ToolStripSeparator(),
            M("&Delete (to Recycle Bin)…", () => DeleteSelected(false)),
            M("Delete &permanently…", () => DeleteSelected(true)),
        ]);
        var map = M("&Treemap");
        map.DropDownItems.AddRange([
            M("Zoom &in to selection", () => WithSel((d, f) => ZoomTo(d)), Keys.Control | Keys.Add),
            M("Zoom &out", ZoomOut, Keys.Control | Keys.Subtract),
            M("&Reset zoom", () => { if (_root != null) ZoomToRoot(); }),
            M("&Show / hide treemap", () => _splitMain.Panel2Collapsed = !_splitMain.Panel2Collapsed, Keys.F9),
            M("Save treemap &image…", () => ExportQuick(ExportFormat.TreemapPng)),
        ]);
        var options = M("&Options");
        options.DropDownItems.AddRange([M("&AI settings (Claude, OpenRouter, DeepSeek, OpenAI, Ollama…)", OpenSettings)]);
        clean.DropDownItems.Insert(6, M("&Chat with your scan (AI)", OpenChat, Keys.Control | Keys.K));
        var help = M("&Help");
        help.DropDownItems.AddRange([M("&About", () => MessageBox.Show(this,
            "DiskLens 1.0\n\nFast disk usage analyser with treemap, export, usage detection and AI explanations.\n\n" +
            "Keys: Enter/→/← expand-collapse · F5 rescan folder · Del recycle · Shift+Del permanent · Ctrl+I explain · Ctrl+U usage",
            "About DiskLens"))]);
        menu.Items.AddRange([file, edit, clean, map, options, help]);

        var tb = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, ImageScalingSize = new Size(16, 16) };
        ToolStripButton B(string text, Action a, string tip)
        {
            var b = new ToolStripButton(text) { ToolTipText = tip, DisplayStyle = ToolStripItemDisplayStyle.Text };
            b.Click += (_, _) => a();
            return b;
        }
        tb.Items.AddRange([
            B("📂 Open", OpenScan, "Select drives or a folder"),
            B("⟳ Refresh", RefreshAll, "Rescan in the background; the current results stay visible until the new scan is ready"),
            B("■ Stop", () => _scanCts?.Cancel(), "Stop the running scan"),
            new ToolStripSeparator(),
            B("↑ Up", () => WithSel((d, f) => { if (f >= 0) SelectNode(d, -1); else if (d.Parent != null) SelectNode(d.Parent, -1); }), "Select parent"),
            B("🔍+ Zoom", () => WithSel((d, f) => ZoomTo(d)), "Zoom treemap to selection"),
            B("🔍− Zoom out", ZoomOut, "Zoom treemap out"),
            new ToolStripSeparator(),
            B("✨ Explain (AI)", () => WithSel(Explain), "What is this and is it in use? (Ctrl+I)"),
            B("✨ Classify subfolders", () => WithSel((d, f) => ClassifyChildren(d)), "AI verdict for every subfolder"),
            B("🔎 Usage", () => WithSel(CheckUsage), "Is any application using this? (Ctrl+U)"),
            new ToolStripSeparator(),
            B("📁 Explorer", () => WithSel(OpenInExplorer), "Show in Explorer"),
            B("🗑 Delete…", () => DeleteSelected(false), "Delete with typed confirmation"),
            new ToolStripSeparator(),
            B("⤓ Export…", ExportCmd, "Export tree / CSV / JSON / HTML / PNG"),
            B("💬 Chat", OpenChat, "Chat with your scan – read-only, the AI cannot delete anything (Ctrl+K)"),
            B("⚙ AI settings", OpenSettings, "AI provider, model, API key"),
        ]);

        // context menu for tree rows / treemap
        _itemMenu.Items.AddRange([
            M("Explain with AI", () => WithSel(Explain)),
            M("AI: classify subfolders", () => WithSel((d, f) => ClassifyChildren(d))),
            M("Check usage", () => WithSel(CheckUsage)),
            new ToolStripSeparator(),
            M("Open in Explorer", () => WithSel(OpenInExplorer)),
            M("Open", () => WithSel(OpenShell)),
            M("Open terminal here", () => WithSel(OpenTerminal)),
            M("Copy path", () => WithSel((d, f) => Clipboard.SetText(PathOf(d, f)))),
            new ToolStripSeparator(),
            M("Zoom treemap here", () => WithSel((d, f) => ZoomTo(d))),
            M("Rescan folder", () => WithSel((d, f) => RescanNode(d))),
            new ToolStripSeparator(),
            M("Delete (to Recycle Bin)…", () => DeleteSelected(false)),
            M("Delete permanently…", () => DeleteSelected(true)),
        ]);

        Controls.Add(tb);
        Controls.Add(menu);
        MainMenuStrip = menu;
    }

    // ================================================================== tree list

    void BuildTree()
    {
        _tree.Dock = DockStyle.Fill;
        _tree.MultiSelect = true;
        _tree.OwnerDraw = true;
        (string, int, HorizontalAlignment)[] cols =
        [
            ("Name", 380, HorizontalAlignment.Left), ("Subtree %", 150, HorizontalAlignment.Left), ("%", 60, HorizontalAlignment.Right),
            ("Size", 90, HorizontalAlignment.Right), ("Items", 90, HorizontalAlignment.Right), ("Files", 90, HorizontalAlignment.Right),
            ("Subdirs", 80, HorizontalAlignment.Right), ("Last Change", 125, HorizontalAlignment.Left), ("Attr", 50, HorizontalAlignment.Left),
        ];
        foreach (var (n, w, a) in cols) _tree.Columns.Add(n, w, a);
        _tree.Columns[3].Text = "▼ Size";

        _tree.RetrieveVirtualItem += (_, e) =>
        {
            var it = new ListViewItem(e.ItemIndex < _rows.Count ? RowName(_rows[e.ItemIndex]) : "");
            for (int i = 1; i < 9; i++) it.SubItems.Add("");
            e.Item = it;
        };
        _tree.DrawColumnHeader += (_, e) => e.DrawDefault = true;
        _tree.DrawItem += (_, _) => { };
        _tree.DrawSubItem += DrawTreeCell;
        _tree.SelectedIndexChanged += (_, _) => OnTreeSelection();
        _tree.VirtualItemsSelectionRangeChanged += (_, _) => OnTreeSelection();
        _tree.MouseDown += TreeMouseDown;
        _tree.DoubleClick += (_, _) => { if (_selIndex >= 0) Toggle(_selIndex); };
        _tree.KeyDown += TreeKeyDown;
        _tree.ColumnClick += (_, e) => SortBy(e.Column);
        _tree.ContextMenuStrip = _itemMenu;
        _tree.GotFocus += (_, _) => _tree.Invalidate();
        _tree.LostFocus += (_, _) => _tree.Invalidate();
    }

    static string RowName(Row r)
    {
        if (r.IsFile) return r.Dir.Files[r.FileIndex].Name;
        var d = r.Dir;
        string n = d.IsScanRoot || d.IsVirtual ? d.FullPath : d.Name;
        if ((d.Flags & NodeFlags.Reparse) != 0) n += "  ⇢ (link, not followed)";
        if ((d.Flags & NodeFlags.Denied) != 0) n += "  (access denied)";
        return n;
    }

    long RowSize(Row r) => r.IsFile ? r.Dir.Files[r.FileIndex].Size : r.Dir.Size;

    long ParentSize(Row r)
    {
        if (r.IsFile) return r.Dir.Size;
        return r.Dir.Parent?.Size ?? r.Dir.Size;
    }

    string Cell(Row r, int col)
    {
        long ps = ParentSize(r);
        double pct = ps > 0 ? (double)RowSize(r) / ps : 0;
        if (r.IsFile)
        {
            ref var f = ref r.Dir.Files[r.FileIndex];
            return col switch
            {
                0 => f.Name, 2 => pct.ToString("P1"), 3 => Fmt.Size(f.Size),
                7 => Fmt.Date(f.LastWrite), 8 => Fmt.Attr(f.Attributes), _ => "",
            };
        }
        var d = r.Dir;
        return col switch
        {
            0 => RowName(r), 2 => pct.ToString("P1"), 3 => Fmt.Size(d.Size), 4 => Fmt.Num(d.Items),
            5 => Fmt.Num(d.FileCount), 6 => Fmt.Num(d.DirCount), 7 => Fmt.Date(d.LastWrite), 8 => Fmt.Attr(d.Attributes), _ => "",
        };
    }

    void DrawTreeCell(object? sender, DrawListViewSubItemEventArgs e)
    {
        if (e.ItemIndex < 0 || e.ItemIndex >= _rows.Count) return;
        var r = _rows[e.ItemIndex];
        var g = e.Graphics;
        var b = e.Bounds;
        bool sel = _selected.Contains(e.ItemIndex);
        Color back = sel ? (_tree.Focused ? SystemColors.Highlight : Color.FromArgb(204, 228, 247)) : SystemColors.Window;
        Color fore = sel && _tree.Focused ? SystemColors.HighlightText : r.IsFile ? Color.FromArgb(70, 70, 70) : SystemColors.WindowText;
        using (var bb = new SolidBrush(back)) g.FillRectangle(bb, b);

        if (e.ColumnIndex == 0)
        {
            int x = b.X + 4 + r.Depth * 16;
            int mid = b.Y + b.Height / 2;
            if (!r.IsFile && r.Dir.HasChildren)
            {
                var box = new Rectangle(x, mid - 5, 10, 10);
                g.FillRectangle(Brushes.White, box);
                g.DrawRectangle(Pens.Gray, box);
                g.DrawLine(Pens.Black, x + 2, mid, x + 8, mid);
                if (!r.Dir.Expanded) g.DrawLine(Pens.Black, x + 5, mid - 3, x + 5, mid + 3);
            }
            x += 14;
            Color ic = r.IsFile ? FileColor(r) : (r.Dir.Flags & NodeFlags.Reparse) != 0 ? Color.LightSeaGreen : r.Dir.IsVirtual || r.Dir.IsScanRoot ? Color.SteelBlue : Color.FromArgb(240, 200, 80);
            using (var ib = new SolidBrush(ic)) g.FillRectangle(ib, x, mid - 5, 12, 10);
            g.DrawRectangle(Pens.DimGray, x, mid - 5, 12, 10);
            x += 18;
            TextRenderer.DrawText(g, RowName(r), _tree.Font, new Rectangle(x, b.Y, Math.Max(0, b.Right - x), b.Height), fore,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            return;
        }
        if (e.ColumnIndex == 1)
        {
            long ps = ParentSize(r);
            double pct = ps > 0 ? (double)RowSize(r) / ps : 0;
            var rc = Rectangle.Inflate(b, -4, -4);
            int indent = Math.Min(r.Depth * 6, rc.Width / 2);
            rc = new Rectangle(rc.X + indent, rc.Y, rc.Width - indent, rc.Height);
            g.FillRectangle(Brushes.Gainsboro, rc);
            using var fb = new SolidBrush(DepthColors[r.Depth % DepthColors.Length]);
            g.FillRectangle(fb, rc.X, rc.Y, (int)(rc.Width * pct), rc.Height);
            return;
        }
        var align = _tree.Columns[e.ColumnIndex].TextAlign == HorizontalAlignment.Right ? TextFormatFlags.Right : TextFormatFlags.Left;
        TextRenderer.DrawText(g, Cell(r, e.ColumnIndex), _tree.Font, Rectangle.Inflate(b, -4, 0), fore,
            align | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
    }

    Color FileColor(Row r)
    {
        int ext = r.Dir.Files[r.FileIndex].Ext;
        return ext < _extColors.Length && _extColors[ext] != 0 ? Color.FromArgb(_extColors[ext]) : Color.WhiteSmoke;
    }

    void TreeMouseDown(object? sender, MouseEventArgs e)
    {
        var hit = _tree.HitTest(e.Location);
        if (hit.Item == null) return;
        int idx = hit.Item.Index;
        if (idx < 0 || idx >= _rows.Count) return;
        var r = _rows[idx];
        var rowRect = _tree.GetItemRect(idx);
        int gx = rowRect.X + 4 + r.Depth * 16;
        if (e.Button == MouseButtons.Left && e.X >= gx - 2 && e.X <= gx + 12 && !r.IsFile) Toggle(idx);
    }

    void TreeKeyDown(object? sender, KeyEventArgs e)
    {
        if (_selIndex < 0 || _selIndex >= _rows.Count) return;
        var r = _rows[_selIndex];
        switch (e.KeyCode)
        {
            case Keys.Right when !r.IsFile && !r.Dir.Expanded && r.Dir.HasChildren: Toggle(_selIndex); e.Handled = true; break;
            case Keys.Left when !r.IsFile && r.Dir.Expanded: Toggle(_selIndex); e.Handled = true; break;
            case Keys.Left:
                if (r.IsFile) SelectNode(r.Dir, -1); else if (r.Dir.Parent != null) SelectNode(r.Dir.Parent, -1);
                e.Handled = true; break;
            case Keys.Enter: Toggle(_selIndex); e.Handled = true; break;
            case Keys.Delete: DeleteSelected(e.Shift); e.Handled = true; break;
        }
    }

    void OnTreeSelection()
    {
        _selected.Clear();
        foreach (int i in _tree.SelectedIndices) _selected.Add(i);
        int focused = _tree.FocusedItem?.Index ?? -1;
        _selIndex = _selected.Contains(focused) ? focused : _selected.Count > 0 ? _selected.Min() : -1;
        _tree.Invalidate();
        if (_selIndex >= 0 && _selIndex < _rows.Count)
        {
            var r = _rows[_selIndex];
            _map.Select(r.Dir, r.FileIndex);
            if (_selected.Count > 1)
            {
                long total = _selected.Where(i => i < _rows.Count).Sum(i => RowSize(_rows[i]));
                _status.Text = $"{_selected.Count} items selected · {Fmt.Size(total)}";
            }
            else _status.Text = PathOf(r.Dir, r.FileIndex);
        }
    }

    // ---- row building / sorting

    int Compare(Row a, Row b)
    {
        int c;
        switch (_sortCol)
        {
            case 0: c = string.Compare(RowName(a), RowName(b), StringComparison.OrdinalIgnoreCase); return _sortDesc ? -c : c;
            case 4: c = (a.IsFile ? 0 : a.Dir.Items).CompareTo(b.IsFile ? 0 : b.Dir.Items); break;
            case 5: c = (a.IsFile ? 0 : a.Dir.FileCount).CompareTo(b.IsFile ? 0 : b.Dir.FileCount); break;
            case 6: c = (a.IsFile ? 0 : a.Dir.DirCount).CompareTo(b.IsFile ? 0 : b.Dir.DirCount); break;
            case 7: c = (a.IsFile ? a.Dir.Files[a.FileIndex].LastWrite : a.Dir.LastWrite).CompareTo(b.IsFile ? b.Dir.Files[b.FileIndex].LastWrite : b.Dir.LastWrite); break;
            default: c = RowSize(a).CompareTo(RowSize(b)); break;
        }
        if (_sortDesc) c = -c;
        return c != 0 ? c : string.Compare(RowName(a), RowName(b), StringComparison.OrdinalIgnoreCase);
    }

    void AppendChildren(DirNode d, int depth, List<Row> output)
    {
        var kids = new List<Row>(d.Dirs.Length + d.Files.Length);
        foreach (var c in d.Dirs) kids.Add(new Row(c, -1, depth));
        for (int i = 0; i < d.Files.Length; i++) kids.Add(new Row(d, i, depth));
        if (!(_sortCol is 1 or 2 or 3 && _sortDesc && d.Files.Length == 0)) kids.Sort(Compare);
        foreach (var k in kids)
        {
            output.Add(k);
            if (!k.IsFile && k.Dir.Expanded && k.Dir.HasChildren) AppendChildren(k.Dir, depth + 1, output);
        }
    }

    void BuildRows()
    {
        (DirNode? d, string? f) keep = (null, null);
        if (_selIndex >= 0 && _selIndex < _rows.Count)
        {
            var s = _rows[_selIndex];
            keep = (s.Dir, s.IsFile ? s.Dir.Files[s.FileIndex].Name : null);
        }
        _rows.Clear();
        if (_root != null)
        {
            _rows.Add(new Row(_root, -1, 0));
            if (_root.Expanded) AppendChildren(_root, 1, _rows);
        }
        _tree.SelectedIndices.Clear();
        _selected.Clear();
        _tree.VirtualListSize = _rows.Count;
        _selIndex = -1;
        if (keep.d != null)
        {
            int idx = _rows.FindIndex(r => r.Dir == keep.d && (keep.f == null ? !r.IsFile : r.IsFile && r.Dir.Files[r.FileIndex].Name == keep.f));
            if (idx >= 0) SelectIndex(idx);
        }
        _tree.Invalidate();
    }

    void Toggle(int idx)
    {
        var r = _rows[idx];
        if (r.IsFile || !r.Dir.HasChildren) return;
        if (r.Dir.Expanded)
        {
            int end = idx + 1;
            while (end < _rows.Count && _rows[end].Depth > r.Depth) end++;
            _rows.RemoveRange(idx + 1, end - idx - 1);
            r.Dir.Expanded = false;
        }
        else
        {
            r.Dir.Expanded = true;
            var add = new List<Row>();
            AppendChildren(r.Dir, r.Depth + 1, add);
            _rows.InsertRange(idx + 1, add);
        }
        // Row indices below idx shifted, so the native multi-selection is no longer valid: keep just this row.
        _tree.SelectedIndices.Clear();
        _tree.VirtualListSize = _rows.Count;
        SelectIndex(idx);
        _selected.Clear(); _selected.Add(idx);
        _tree.Invalidate();
    }

    void SortBy(int col)
    {
        if (col == 1 || col == 2) col = 3;
        if (_sortCol == col) _sortDesc = !_sortDesc; else { _sortCol = col; _sortDesc = col != 0; }
        for (int i = 0; i < _tree.Columns.Count; i++)
            _tree.Columns[i].Text = _tree.Columns[i].Text.TrimStart('▼', '▲', ' ');
        _tree.Columns[_sortCol].Text = (_sortDesc ? "▼ " : "▲ ") + _tree.Columns[_sortCol].Text;
        BuildRows();
    }

    void SelectIndex(int idx)
    {
        _tree.SelectedIndices.Clear();
        _tree.SelectedIndices.Add(idx);
        _tree.FocusedItem = _tree.Items[idx];
        _tree.EnsureVisible(idx);
        _selIndex = idx;
        _selected.Clear(); _selected.Add(idx);
    }

    public void SelectNode(DirNode dir, int file)
    {
        if (_root == null) return;
        for (var p = file >= 0 ? dir : dir.Parent; p != null; p = p.Parent) p.Expanded = true;
        BuildRows();
        int idx = _rows.FindIndex(r => r.Dir == dir && r.FileIndex == file);
        if (idx >= 0) { SelectIndex(idx); OnTreeSelection(); }
    }

    bool TryGetSel(out DirNode dir, out int file)
    {
        if (_selIndex >= 0 && _selIndex < _rows.Count) { dir = _rows[_selIndex].Dir; file = _rows[_selIndex].FileIndex; return true; }
        dir = null!; file = -1; return false;
    }

    void WithSel(Action<DirNode, int> a)
    {
        if (TryGetSel(out var d, out var f)) a(d, f);
        else MessageBox.Show(this, "Select a folder or file first.", "DiskLens");
    }

    static string PathOf(DirNode d, int f) => f >= 0 ? d.FilePath(f) : d.FullPath;

    // ================================================================== extension list

    void BuildExtList()
    {
        _ext.Dock = DockStyle.Fill;
        _ext.OwnerDraw = true;
        foreach (var (n, w, a) in new[] { ("Extension", 80, HorizontalAlignment.Left), ("Color", 45, HorizontalAlignment.Left), ("Description", 170, HorizontalAlignment.Left),
                     ("Bytes", 80, HorizontalAlignment.Right), ("% Bytes", 60, HorizontalAlignment.Right), ("Files", 75, HorizontalAlignment.Right) })
            _ext.Columns.Add(n, w, a);
        _ext.RetrieveVirtualItem += (_, e) =>
        {
            var s = _extStats[e.ItemIndex];
            string ext = s.Ext == 0 ? "(none)" : "." + ExtRegistry.Name(s.Ext);
            if (!_typeNames.TryGetValue(s.Ext, out var desc)) _typeNames[s.Ext] = desc = Native.TypeName(ExtRegistry.Name(s.Ext));
            double pct = _root?.Size > 0 ? (double)s.Bytes / _root.Size : 0;
            e.Item = new ListViewItem([ext, "", desc, Fmt.Size(s.Bytes), pct.ToString("P1"), Fmt.Num(s.Files)]);
        };
        _ext.DrawColumnHeader += (_, e) => e.DrawDefault = true;
        _ext.DrawItem += (_, _) => { };
        _ext.DrawSubItem += (_, e) =>
        {
            if (e.ColumnIndex != 1) { e.DrawDefault = true; return; }
            e.DrawBackground();
            var s = _extStats[e.ItemIndex];
            var c = s.Ext < _extColors.Length && _extColors[s.Ext] != 0 ? Color.FromArgb(_extColors[s.Ext]) : Color.FromArgb(154, 154, 154);
            using var br = new System.Drawing.Drawing2D.LinearGradientBrush(Rectangle.Inflate(e.Bounds, -3, -3), ControlPaint.Light(c), c, 90f);
            e.Graphics.FillRectangle(br, Rectangle.Inflate(e.Bounds, -3, -3));
        };
        _ext.SelectedIndexChanged += (_, _) =>
        {
            int i = _ext.SelectedIndices.Count > 0 ? _ext.SelectedIndices[0] : -1;
            _map.HighlightExt(i >= 0 && i < _extStats.Count ? _extStats[i].Ext : -1);
        };
    }

    void RefreshExtensions()
    {
        if (_root == null) { _extStats = new(); _ext.VirtualListSize = 0; return; }
        _extStats = Aggregator.ExtensionStats(_root);
        _extColors = new int[ExtRegistry.Count + 1];
        int p = 0;
        foreach (var s in _extStats)
        {
            if (s.Ext == 0) continue;
            if (p >= TreemapRenderer.Palette.Length) break;
            _extColors[s.Ext] = TreemapRenderer.Palette[p++];
        }
        _ext.VirtualListSize = _extStats.Count;
        _ext.Invalidate();
    }

    // ================================================================== scanning

    void OpenScan()
    {
        using var dlg = new DriveSelectDialog(_settings);
        if (dlg.ShowDialog(this) == DialogResult.OK) OpenPaths(dlg.SelectedPaths, dlg.UseCache);
    }

    // ---------------------------------------------------------------- scan cache

    void ChooseCacheDir()
    {
        string old = ScanCache.Dir;
        using var dlg = new FolderBrowserDialog { Description = $"Folder for saved scans (currently {old}). Pick a drive with free space.", SelectedPath = old };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        string target = dlg.SelectedPath;
        try
        {
            Directory.CreateDirectory(target);
            foreach (var f in Directory.GetFiles(old))
                File.Move(f, Path.Combine(target, Path.GetFileName(f)), true);
        }
        catch (Exception ex) { MessageBox.Show(this, "Could not move existing cache files: " + ex.Message, "Scan cache"); }
        _settings.CacheDir = target; _settings.Save();
        ScanCache.CustomDir = target; ScanCache.Reset();
        _status.Text = "Scan cache folder: " + ScanCache.Dir;
    }

    ToolStripMenuItem ReopenMenuItem()
    {
        var item = new ToolStripMenuItem("Use scan &cache (reopen last scan instantly)") { CheckOnClick = true, Checked = _settings.UseScanCache };
        item.CheckedChanged += (_, _) => { _settings.UseScanCache = item.Checked; _settings.Save(); };
        return item;
    }

    DateTime? _cachedAt;                 // set while showing a scan loaded from the cache
    bool _cacheDirty;
    CancellationTokenSource? _refreshCts;
    readonly System.Windows.Forms.Timer _cacheTimer = new() { Interval = 4000 };

    /// <summary>Cached result if one exists (instant), otherwise a real scan.</summary>
    void OpenPaths(List<string> paths, bool useCache)
    {
        if (useCache && _settings.UseScanCache)
        {
            var file = ScanCache.FileFor(paths);
            if (File.Exists(file) && ScanCache.Peek(file) is ScanCache.Info info) { LoadCached(info); return; }
        }
        StartScan(paths);
    }

    void LoadCached(ScanCache.Info info)
    {
        _scanCts?.Cancel(); _refreshCts?.Cancel();
        _status.Text = $"Loading cached scan of {string.Join(", ", info.Roots)} ({Fmt.Size(info.Bytes)}, {Fmt.Num(info.Files)} files)…";
        _bar.Visible = true;
        _map.Placeholder = "Loading cached scan…"; _map.Invalidate();
        var sw = Stopwatch.StartNew();
        Task.Run(() => ScanCache.Load(info.File)).ContinueWith(t => BeginInvoke(() =>
        {
            _bar.Visible = false;
            if (t.Exception != null || t.Result == null)
            {
                _status.Text = "Cache unreadable – scanning instead.";
                try { File.Delete(info.File); } catch { }
                StartScan(info.Roots);
                return;
            }
            _lastPaths = info.Roots.ToList();
            _verdicts.Clear();
            _cachedAt = info.SavedUtc;
            SetRoot(t.Result);
            var age = DateTime.UtcNow - info.SavedUtc;
            _status.Text = $"Loaded cached scan from {AgeText(age)} in {sw.Elapsed.TotalSeconds:0.0}s. Press Ctrl+F5 / Refresh to update.";
            if (_settings.CacheRefreshHours > 0 && age.TotalHours >= _settings.CacheRefreshHours) RefreshAll();
        }));
    }

    static string AgeText(TimeSpan a) =>
        a.TotalMinutes < 1 ? "just now" : a.TotalHours < 1 ? $"{(int)a.TotalMinutes} min ago" : a.TotalDays < 1 ? $"{(int)a.TotalHours} h ago" : $"{(int)a.TotalDays} days ago";

    /// <summary>Rescan in the background while the old result stays usable; swap in when done, keeping expansion/selection/zoom.</summary>
    void RefreshAll()
    {
        if (_lastPaths.Count == 0) { OpenScan(); return; }
        if (_root == null) { StartScan(_lastPaths); return; }
        _refreshCts?.Cancel();
        var cts = _refreshCts = new CancellationTokenSource();
        var paths = _lastPaths.ToList();
        var progress = _progress = new ScanProgress();
        _scanWatch.Restart();
        _bar.Visible = true;
        _refreshing = true;
        _progressTimer.Start();
        Task.Run(() => Scanner.Scan(paths, progress, cts.Token), cts.Token).ContinueWith(t => BeginInvoke(() =>
        {
            if (cts != _refreshCts) return;
            _refreshing = false;
            _progressTimer.Stop();
            _bar.Visible = false;
            if (t.IsCanceled || t.IsFaulted) { _status.Text = "Background refresh stopped."; return; }
            SwapRoot(t.Result);
            _cachedAt = null;
            _status.Text = $"Refreshed: {Fmt.Num(progress.Files)} files, {Fmt.Size(t.Result.Size)} in {_scanWatch.Elapsed.TotalSeconds:0.0}s";
            SaveCacheAsync();
        }));
    }

    bool _refreshing;

    void SwapRoot(DirNode fresh)
    {
        var expanded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in _rows) if (!r.IsFile && r.Dir.Expanded) expanded.Add(r.Dir.FullPath);
        string? selPath = null; bool selIsFile = false;
        if (TryGetSel(out var sd, out var sf)) { selPath = PathOf(sd, sf); selIsFile = sf >= 0; }
        string? mapPath = _mapRoot != null && _mapRoot != _root ? _mapRoot.FullPath : null;

        ApplyExpanded(fresh, expanded);
        _root = fresh;
        _mapRoot = mapPath != null ? FindDir(fresh, mapPath) ?? fresh : fresh;
        _selIndex = -1; _selected.Clear();
        RefreshExtensions();
        BuildRows();
        if (selPath != null)
        {
            var dir = FindDir(fresh, selIsFile ? Path.GetDirectoryName(selPath)! : selPath);
            int fi = -1;
            if (dir != null && selIsFile) fi = Array.FindIndex(dir.Files, f => string.Equals(f.Name, Path.GetFileName(selPath), StringComparison.OrdinalIgnoreCase));
            if (dir != null && (!selIsFile || fi >= 0)) SelectNode(dir, fi);
        }
        UpdateTitle();
        RenderMap();
    }

    static void ApplyExpanded(DirNode n, HashSet<string> expanded)
    {
        if (n.IsVirtual || expanded.Contains(n.FullPath))
        {
            n.Expanded = true;
            foreach (var c in n.Dirs) ApplyExpanded(c, expanded);
        }
    }

    static DirNode? FindDir(DirNode top, string path)
    {
        path = path.TrimEnd('\\');
        var n = top;
        while (true)
        {
            if (!n.IsVirtual && string.Equals(n.FullPath.TrimEnd('\\'), path, StringComparison.OrdinalIgnoreCase)) return n;
            DirNode? next = null;
            foreach (var c in n.Dirs)
            {
                var cp = c.FullPath.TrimEnd('\\');
                if (string.Equals(cp, path, StringComparison.OrdinalIgnoreCase) || path.StartsWith(cp + "\\", StringComparison.OrdinalIgnoreCase)) { next = c; break; }
            }
            if (next == null) return null;
            n = next;
        }
    }

    /// <summary>Saves the current tree to the cache off the UI thread.</summary>
    void SaveCacheAsync()
    {
        if (!_settings.UseScanCache || _root == null || _lastPaths.Count == 0) return;
        var root = _root; var paths = _lastPaths.ToList();
        _cacheDirty = false;
        Task.Run(() =>
        {
            try { ScanCache.Save(root, paths); }
            catch (Exception ex) { BeginInvoke(() => _status.Text = "Could not save scan cache: " + ex.Message); }
        });
    }

    /// <summary>After deletes/rescans: save a few seconds later (coalesces bursts).</summary>
    void MarkCacheDirty()
    {
        _cacheDirty = true;
        _cacheTimer.Stop(); _cacheTimer.Start();
    }

    void StartScan(List<string> paths)
    {
        _scanCts?.Cancel();
        _renderCts?.Cancel();
        _refreshCts?.Cancel(); _refreshing = false;
        var cts = _scanCts = new CancellationTokenSource();
        _lastPaths = paths.ToList();
        _cachedAt = null;
        if (paths.Count == 1 && !paths[0].EndsWith(":\\"))
        {
            _settings.Recent.RemoveAll(r => string.Equals(r, paths[0], StringComparison.OrdinalIgnoreCase));
            _settings.Recent.Insert(0, paths[0]);
            if (_settings.Recent.Count > 15) _settings.Recent.RemoveRange(15, _settings.Recent.Count - 15);
            _settings.Save();
        }

        _root = _mapRoot = null;
        _rows.Clear(); _tree.VirtualListSize = 0; _selIndex = -1;
        _extStats = new(); _ext.VirtualListSize = 0;
        _verdicts.Clear();
        _map.SetImage(null, new());
        _map.Placeholder = "Scanning…";
        _progress = new ScanProgress();
        _scanWatch.Restart();
        _bar.Visible = true;
        _progressTimer.Start();
        UpdateTitle();

        var progress = _progress;
        Task.Run(() => Scanner.Scan(paths, progress, cts.Token), cts.Token).ContinueWith(t =>
        {
            BeginInvoke(() =>
            {
                if (cts != _scanCts) return; // superseded
                _progressTimer.Stop();
                _bar.Visible = false;
                _scanWatch.Stop();
                if (t.IsCanceled || t.Exception?.InnerException is OperationCanceledException)
                {
                    _status.Text = "Scan stopped.";
                    _map.Placeholder = "Scan stopped. File > Open to start again.";
                    _map.Invalidate();
                    return;
                }
                if (t.Exception != null) { MessageBox.Show(this, t.Exception.InnerException?.Message, "Scan failed"); return; }
                SetRoot(t.Result);
                SaveCacheAsync();
                _status.Text = $"Scanned {Fmt.Num(progress.Files)} files in {Fmt.Num(progress.Dirs)} folders, {Fmt.Size(t.Result.Size)} in {_scanWatch.Elapsed.TotalSeconds:0.0}s" +
                               (progress.Errors > 0 ? $" · {Fmt.Num(progress.Errors)} folders not readable{(IsAdmin() ? "" : " (File > Restart as administrator)")}" : "");
            });
        });
    }

    void UpdateProgress()
    {
        if (_progress == null) return;
        var p = _progress;
        double secs = Math.Max(0.1, _scanWatch.Elapsed.TotalSeconds);
        _status.Text = $"{(_refreshing ? "Refreshing in background (current results stay usable)" : "Scanning")}… {Fmt.Num(p.Files)} files · {Fmt.Num(p.Dirs)} folders · {Fmt.Size(p.Bytes)} · {p.Files / secs:N0} files/s · {_scanWatch.Elapsed:mm\\:ss} · {p.Current}";
    }

    void SetRoot(DirNode root)
    {
        _root = root;
        _mapRoot = root;
        root.Expanded = true;
        if (root.IsVirtual) foreach (var d in root.Dirs) d.Expanded = true;
        RefreshExtensions();
        BuildRows();
        if (_rows.Count > 0) { SelectIndex(0); OnTreeSelection(); }
        UpdateTitle();
        RenderMap();
        _tree.Focus();
    }

    void RescanNode(DirNode d)
    {
        if (d.IsVirtual) { StartScan(_lastPaths); return; }
        if (d.Parent == null) { StartScan(_lastPaths); return; }
        string path = d.FullPath;
        _status.Text = "Rescanning " + path + " …";
        _bar.Visible = true;
        var progress = new ScanProgress();
        Task.Run(() => Scanner.Scan([path], progress, CancellationToken.None)).ContinueWith(t => BeginInvoke(() =>
        {
            _bar.Visible = false;
            if (t.Exception != null) { _status.Text = "Rescan failed: " + t.Exception.InnerException?.Message; return; }
            Graft(d, t.Result);
            _status.Text = $"Rescanned {path}: {Fmt.Size(t.Result.Size)}";
        }));
    }

    void Graft(DirNode old, DirNode fresh)
    {
        var parent = old.Parent;
        if (parent == null) return;
        fresh.Name = old.Name;
        fresh.Flags = (fresh.Flags & ~NodeFlags.ScanRoot) | (old.Flags & NodeFlags.ScanRoot);
        if (old.IsScanRoot) fresh.Name = old.Name;
        fresh.Parent = parent;
        fresh.Expanded = old.Expanded;
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in _rows) if (!r.IsFile && r.Dir.Expanded) keep.Add(r.Dir.FullPath);
        fresh.Attributes = old.Attributes;
        fresh.OwnLastWrite = old.OwnLastWrite;
        int i = Array.IndexOf(parent.Dirs, old);
        if (i >= 0) parent.Dirs[i] = fresh;
        if (fresh.Expanded) foreach (var c in fresh.Dirs) ApplyExpanded(c, keep);
        Aggregator.RecomputeAncestors(parent);
        if (_mapRoot == old) _mapRoot = fresh;
        AfterTreeChanged(fresh, -1);
    }

    void AfterTreeChanged(DirNode? select, int file)
    {
        MarkCacheDirty();
        RefreshExtensions();
        BuildRows();
        if (select != null) SelectNode(select, file);
        UpdateTitle();
        RenderMap();
    }

    // ================================================================== treemap

    void RenderMap()
    {
        _renderCts?.Cancel();
        if (_mapRoot == null || _map.Width < 4 || _map.Height < 4 || _splitMain.Panel2Collapsed) return;
        var cts = _renderCts = new CancellationTokenSource();
        var root = _mapRoot; int w = _map.ClientSize.Width, h = _map.ClientSize.Height;
        var colors = (int[])_extColors.Clone();
        Task.Run(() => new TreemapRenderer(colors).Render(root, w, h, cts.Token), cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled || t.IsFaulted) return;
            BeginInvoke(() =>
            {
                if (cts != _renderCts || IsDisposed) { t.Result.bmp.Dispose(); return; }
                _map.SetImage(t.Result.bmp, t.Result.hits);
                if (TryGetSel(out var d, out var f)) _map.Select(d, f);
            });
        });
    }

    void ZoomTo(DirNode d)
    {
        if (!d.HasChildren) d = d.Parent ?? d;
        _mapRoot = d;
        UpdateTitle();
        RenderMap();
    }

    void ZoomOut()
    {
        if (_mapRoot?.Parent != null) { _mapRoot = _mapRoot.Parent; UpdateTitle(); RenderMap(); }
    }

    void ZoomToRoot() { _mapRoot = _root; UpdateTitle(); RenderMap(); }

    void UpdateTitle()
    {
        Text = _root == null ? "DiskLens" : $"{_root.FullPath}{(_cachedAt is DateTime c ? $" (cached {AgeText(DateTime.UtcNow - c)})" : "")} – DiskLens{(IsAdmin() ? " (Administrator)" : "")}";
        _totals.Text = _root == null ? "" : $"{Fmt.Size(_root.Size)} · {Fmt.Num(_root.FileCount)} files" +
                                           (_mapRoot != null && _mapRoot != _root ? $" · treemap: {_mapRoot.Name}" : "");
    }

    // ================================================================== commands

    void OpenInExplorer(DirNode d, int f)
    {
        string p = PathOf(d, f);
        if (d.IsVirtual) return;
        Process.Start("explorer.exe", $"/select,\"{p}\"");
    }

    void OpenShell(DirNode d, int f)
    {
        if (d.IsVirtual) return;
        try { Process.Start(new ProcessStartInfo(PathOf(d, f)) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Open"); }
    }

    void OpenTerminal(DirNode d, int f)
    {
        if (d.IsVirtual) return;
        Process.Start(new ProcessStartInfo("cmd.exe") { WorkingDirectory = d.FullPath, UseShellExecute = true });
    }

    void OpenChat()
    {
        if (_chat == null || _chat.IsDisposed)
        {
            // The chat only ever receives a text snapshot. No delegate that can modify files is handed to it.
            _chat = new ChatForm(_settings, () =>
            {
                var root = _root;
                if (root == null) return null;
                DirNode? d = null; int f = -1;
                if (TryGetSel(out var sd, out var sf)) { d = sd; f = sf; }
                return () => AiService.ScanSnapshot(root, d, f, _settings);
            });
        }
        _chat.Show(this);
        _chat.Activate();
    }

    void OpenSettings()
    {
        using var f = new SettingsForm(_settings);
        f.ShowDialog(this);
    }

    void CheckUsage(DirNode d, int f)
    {
        if (d.IsVirtual) return;
        string path = PathOf(d, f);
        var form = new AiResultForm("Usage – " + path);
        form.Add(path, true, null, 11f);
        form.Add("Checking processes, open files, services, installed programs…");
        form.Show(this);
        Task.Run(() => InspectUsage(d, f)).ContinueWith(t => BeginInvoke(() =>
        {
            if (form.IsDisposed) return;
            form.Clear();
            form.Add(path, true, null, 11f);
            var known = FolderKnowledge.Lookup(path);
            if (known != null) ShowKnown(form, known);
            if (t.Exception != null) { form.Add("Usage check failed: " + t.Exception.InnerException?.Message, false, Color.Firebrick); return; }
            var u = t.Result;
            form.Add(u.InUse ? "IN USE" : "No active use detected", true, u.InUse ? Color.Firebrick : Color.DarkGreen, 12f);
            form.Add(u.ToText());
        }));
    }

    static UsageReport InspectUsage(DirNode d, int f)
    {
        var snap = UsageSnapshot.Get();
        if (f >= 0) return snap.Inspect(d.FilePath(f), false, d.Files[f].LastWrite, [d.FilePath(f)]);
        return snap.Inspect(d.FullPath, true, d.LastWrite, UsageSnapshot.SampleFiles(d));
    }

    static void ShowKnown(AiResultForm form, KnownFolder k)
    {
        form.Add("Built-in knowledge", true, null, 11f);
        form.Add($"{k.What}  (owner: {k.Owner})");
        form.Add($"Typical safety: {k.Safety}", true, Ui.SafetyColor(k.Safety.ToString()));
        form.Add("How to clean: " + k.HowToClean);
        form.Add("");
    }

    void Explain(DirNode d, int f)
    {
        if (d.IsVirtual) return;
        string path = PathOf(d, f);
        var form = new AiResultForm("Explain – " + path);
        var cts = new CancellationTokenSource();
        form.FormClosed += (_, _) => cts.Cancel();
        form.Add(path, true, null, 11f);
        var known = FolderKnowledge.Lookup(path);
        if (known != null) ShowKnown(form, known);
        form.Add("Checking whether applications use it…", false, SystemColors.GrayText);
        form.Show(this);

        Task.Run(async () =>
        {
            var usage = InspectUsage(d, f);
            BeginInvoke(() =>
            {
                if (form.IsDisposed) return;
                form.Add("Usage check", true, null, 11f);
                form.Add(usage.InUse ? "IN USE" : "No active use detected", true, usage.InUse ? Color.Firebrick : Color.DarkGreen);
                form.Add(usage.ToText());
                form.Add("");
                if (!_settings.AiEnabled) form.Add("AI is off (Options > AI settings).", false, SystemColors.GrayText);
                else form.Add($"Asking {_settings.CurrentModelLabel}…", false, SystemColors.GrayText);
            });
            if (!_settings.AiEnabled) return;
            try
            {
                var ctx = AiService.DescribeItem(d, f, usage, _settings);
                var v = await AiService.ExplainAsync(_settings, ctx, path, cts.Token);
                BeginInvoke(() =>
                {
                    _verdicts[path] = v;
                    if (!form.IsDisposed)
                    {
                        form.Add(""); form.ShowVerdict(v);
                        form.Token = cts.Token;
                        form.EnableFollowUp(_settings, ctx, AiService.VerdictText(v));
                    }
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                BeginInvoke(() => { if (!form.IsDisposed) form.Add("AI request failed: " + ex.Message, false, Color.Firebrick); });
            }
        });
    }

    void ClassifyChildren(DirNode d)
    {
        if (!_settings.AiEnabled) { MessageBox.Show(this, "AI is off. Enable it in Options > AI settings.", "DiskLens"); return; }
        var kids = d.Dirs.Where(k => k.Size > 0).Take(_settings.MaxChildren).ToList();
        if (kids.Count == 0) { MessageBox.Show(this, "This folder has no subfolders.", "DiskLens"); return; }
        _status.Text = $"Asking AI about {kids.Count} subfolders of {d.FullPath} …";
        _bar.Visible = true;
        Task.Run(async () =>
        {
            var snap = UsageSnapshot.Get();
            return await AiService.ClassifyChildrenAsync(_settings, d, kids, snap, CancellationToken.None);
        }).ContinueWith(t => BeginInvoke(() =>
        {
            _bar.Visible = false;
            if (t.Exception != null) { _status.Text = "AI failed."; MessageBox.Show(this, t.Exception.InnerException?.Message, "AI request failed"); return; }
            _status.Text = "AI classification ready.";
            var form = new ChildVerdictsForm(d.FullPath, t.Result);
            form.Navigate += n => SelectNode(n, -1);
            form.Show(this);
        }));
    }

    // ================================================================== delete (human only – never reachable from AI code)

    List<Row> SelectedRows()
    {
        var list = new List<Row>();
        foreach (int i in _selected.OrderBy(i => i))
            if (i >= 0 && i < _rows.Count) list.Add(_rows[i]);
        return list;
    }

    void DeleteSelected(bool permanent)
    {
        var picks = SelectedRows().Where(r => r.IsFile || !r.Dir.IsVirtual).ToList();
        if (picks.Count == 0) { MessageBox.Show(this, "Select one or more folders/files first (Ctrl+click or Shift+click for several).", "Delete"); return; }

        // If a folder is selected, its selected descendants are covered by it.
        var dirSet = picks.Where(r => !r.IsFile).Select(r => r.Dir).ToHashSet();
        picks = picks.Where(r =>
        {
            for (var p = r.IsFile ? r.Dir : r.Dir.Parent; p != null; p = p.Parent)
                if (dirSet.Contains(p)) return false;
            return true;
        }).ToList();

        var blocked = new List<string>();
        picks = picks.Where(r =>
        {
            string p = PathOf(r.Dir, r.FileIndex);
            if (!FolderKnowledge.IsProtected(p, out var why)) return true;
            blocked.Add($"{p}\n   → {why}");
            return false;
        }).ToList();
        if (blocked.Count > 0)
            MessageBox.Show(this, "DiskLens will not delete these protected items:\n\n" + string.Join("\n", blocked) +
                (picks.Count > 0 ? "\n\nThey were removed from the selection." : ""), "Protected", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        if (picks.Count == 0) return;

        // Usage check for every item (open-file probe only when the batch is small).
        _status.Text = $"Checking whether {picks.Count} item(s) are in use…";
        UseWaitCursor = true;
        bool deep = picks.Count <= 15;
        var itemsTask = Task.Run(() => picks.Select(r =>
        {
            bool isDir = !r.IsFile;
            string p = PathOf(r.Dir, r.FileIndex);
            UsageReport? u = null;
            try
            {
                u = deep ? InspectUsage(r.Dir, r.FileIndex)
                         : UsageSnapshot.Get().Inspect(p, isDir, isDir ? r.Dir.LastWrite : r.Dir.Files[r.FileIndex].LastWrite, null);
            }
            catch { }
            string? verdict = null;
            if (_verdicts.TryGetValue(p, out var v)) verdict = $"AI: {v.SafeToDelete.ToUpperInvariant()} – {v.Summary}";
            else if (FolderKnowledge.Lookup(p) is KnownFolder k) verdict = $"Built-in: {k.Safety} – {k.What}";
            string usage = u == null ? "not checked" : u.InUse ? "IN USE: " + string.Join("; ", u.Evidence.Take(2)) : "no active use · last change " + u.LastActivity;
            return new DeleteItem(r.Dir, r.FileIndex, p, isDir, isDir ? r.Dir.Size : r.Dir.Files[r.FileIndex].Size,
                isDir ? r.Dir.Items : 1, usage, u?.InUse == true, verdict);
        }).ToList());
        while (!itemsTask.IsCompleted) { Application.DoEvents(); Thread.Sleep(20); }
        UseWaitCursor = false;
        _status.Text = "";
        if (itemsTask.Exception != null) { MessageBox.Show(this, itemsTask.Exception.InnerException?.Message, "Delete"); return; }
        var items = itemsTask.Result;

        using var dlg = new DeleteConfirmDialog(items, permanent);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        bool perm = dlg.Permanent;

        _bar.Visible = true;
        var failed = new List<(DeleteItem item, string error)>();
        var removed = new List<DeleteItem>();
        foreach (var it in items)
        {
            _status.Text = (perm ? "Deleting " : "Recycling ") + it.Path + " …";
            Application.DoEvents();
            Exception? error = null;
            try
            {
                if (perm)
                {
                    var task = Task.Run(() => DeletePermanently(it.Path, it.IsDir));
                    while (!task.IsCompleted) { Application.DoEvents(); Thread.Sleep(30); }
                    if (task.Exception != null) error = task.Exception.InnerException;
                }
                else if (it.IsDir) FileSystem.DeleteDirectory(it.Path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
                else FileSystem.DeleteFile(it.Path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin, UICancelOption.ThrowException);
            }
            catch (OperationCanceledException) { failed.Add((it, "cancelled")); continue; }
            catch (Exception ex) { error = ex; }
            bool gone = it.IsDir ? !Directory.Exists(it.Path) : !File.Exists(it.Path);
            if (gone) removed.Add(it); else failed.Add((it, error?.Message ?? "still exists"));
        }
        _bar.Visible = false;

        DirNode? focus = null;
        foreach (var it in removed) focus = RemoveFromModel(it) ?? focus;
        long freed = removed.Sum(i => i.Size);
        _status.Text = $"Deleted {removed.Count} item(s), {Fmt.Size(freed)}{(perm ? "" : " moved to the Recycle Bin")}" +
                       (failed.Count > 0 ? $" · {failed.Count} failed" : "");
        if (_root != null) AfterTreeChanged(focus, -1);

        if (failed.Count > 0)
        {
            MessageBox.Show(this, "These could not be (fully) deleted:\n\n" +
                string.Join("\n", failed.Take(20).Select(x => $"{x.item.Path}\n   {x.error}")) +
                "\n\nTheir folders will be rescanned.", "Delete", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            foreach (var x in failed.Where(x => x.error != "cancelled"))
                RescanNode(x.item.IsDir ? x.item.Dir : x.item.Dir);
        }
    }

    static void DeletePermanently(string path, bool isDir)
    {
        if (!isDir)
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
            return;
        }
        try { Directory.Delete(path, true); return; }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }
        // Clear read-only flags (never following junctions) and retry.
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var f in Directory.EnumerateFileSystemEntries(path, "*", opts))
            try { File.SetAttributes(f, File.GetAttributes(f) & ~(FileAttributes.ReadOnly | FileAttributes.System | FileAttributes.Hidden)); } catch { }
        Directory.Delete(path, true);
    }

    /// <summary>Removes a deleted item from the in-memory tree and fixes sizes up to the root. Returns the parent to select.</summary>
    DirNode? RemoveFromModel(DeleteItem it)
    {
        DirNode? parent;
        if (!it.IsDir)
        {
            parent = it.Dir;
            string name = Path.GetFileName(it.Path);
            parent.Files = parent.Files.Where(x => !string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
        else
        {
            var d = it.Dir;
            parent = d.Parent;
            if (parent == null)
            {
                _root = _mapRoot = null; _rows.Clear(); _tree.VirtualListSize = 0; _selected.Clear(); _selIndex = -1;
                _map.SetImage(null, new()); RefreshExtensions(); UpdateTitle();
                return null;
            }
            parent.Dirs = parent.Dirs.Where(x => x != d).ToArray();
            for (var p = _mapRoot; p != null; p = p.Parent) if (p == d) { _mapRoot = parent; break; }
        }
        Aggregator.RecomputeAncestors(parent);
        _selected.Clear();
        _selIndex = -1;
        return parent;
    }

    // ================================================================== export

    void ExportCmd()
    {
        if (_root == null) { MessageBox.Show(this, "Scan something first.", "Export"); return; }
        bool hasSel = TryGetSel(out var sd, out var sf) && sf < 0 && !sd.IsVirtual;
        using var dlg = new ExportDialog(hasSel);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var root = dlg.SelectedOnly && hasSel ? sd : _root;
        RunExport(dlg.Format, root, dlg.MaxDepth, dlg.MinBytes, dlg.IncludeFiles);
    }

    void ExportQuick(ExportFormat fmt)
    {
        if (_root == null) return;
        RunExport(fmt, _root, 6, 0, false);
    }

    void RunExport(ExportFormat fmt, DirNode root, int depth, long minBytes, bool files)
    {
        string baseName = string.Join("_", (root.IsVirtual ? "ThisPC" : Path.GetFileName(root.FullPath.TrimEnd('\\')) is { Length: > 0 } n ? n : root.FullPath[..1] + "_drive").Split(Path.GetInvalidFileNameChars()));
        using var save = new SaveFileDialog { Filter = ExportDialog.Filter(fmt), FileName = $"DiskLens_{baseName}_{DateTime.Now:yyyyMMdd_HHmm}" };
        if (save.ShowDialog(this) != DialogResult.OK) return;
        var bmp = _map.Image;
        try
        {
            UseWaitCursor = true;
            Exporter.Export(save.FileName, fmt, root, depth, minBytes, files, bmp);
            _status.Text = "Exported to " + save.FileName;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Export failed"); }
        finally { UseWaitCursor = false; }
    }

    // ================================================================== misc

    static bool IsAdmin()
    {
        using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
        return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    void RestartAsAdmin()
    {
        try
        {
            var args = string.Join(" ", _lastPaths.Select(p => "\"" + p.TrimEnd('\\') + (p.EndsWith(":\\") ? "\\\\" : "") + "\""));
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, args) { UseShellExecute = true, Verb = "runas" });
            Close();
        }
        catch (System.ComponentModel.Win32Exception) { /* user said no to UAC */ }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Shift | Keys.Delete) && _tree.Focused) { DeleteSelected(true); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }
}

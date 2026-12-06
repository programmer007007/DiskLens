namespace DiskLens;

/// <summary>"All local drives / Individual drives / A folder" picker.</summary>
public sealed class DriveSelectDialog : Form
{
    readonly RadioButton _all = new() { Text = "All local drives", AutoSize = true };
    readonly RadioButton _some = new() { Text = "Individual drives", AutoSize = true, Checked = true };
    readonly RadioButton _folder = new() { Text = "A folder", AutoSize = true };
    readonly ListView _list = new() { View = View.Details, CheckBoxes = true, FullRowSelect = true, Dock = DockStyle.Fill, OwnerDraw = true };
    readonly ComboBox _path = new() { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDown, AutoCompleteMode = AutoCompleteMode.SuggestAppend, AutoCompleteSource = AutoCompleteSource.FileSystemDirectories };
    readonly List<DriveInfo> _drives = new();

    public List<string> SelectedPaths { get; } = new();
    readonly CheckBox _useCache = new() { Text = "Use cached result if this was scanned before (instant; refresh any time with Ctrl+F5)", AutoSize = true, Checked = true };
    public bool UseCache => _useCache.Checked;

    static string LastScan(string root)
    {
        var c = ScanCache.Peek(ScanCache.FileFor([root]));
        return c == null ? "" : c.SavedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    }

    public DriveSelectDialog(AppSettings settings)
    {
        Text = "DiskLens – Select what to scan";
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(780, 520);
        MinimumSize = new Size(560, 380);
        Font = SystemFonts.MessageBoxFont;

        _list.Columns.Add("Name", 220);
        _list.Columns.Add("Total", 90, HorizontalAlignment.Right);
        _list.Columns.Add("Free", 90, HorizontalAlignment.Right);
        _list.Columns.Add("Used/Total", 150);
        _list.Columns.Add("Used %", 70, HorizontalAlignment.Right);
        _list.Columns.Add("Last scan (cached)", 130);
        _list.DrawColumnHeader += (_, e) => e.DrawDefault = true;
        _list.DrawItem += (_, e) => { };
        _list.DrawSubItem += DrawSub;
        _list.ItemChecked += (_, _) => _some.Checked = true;

        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady) continue;
                string label = string.IsNullOrEmpty(d.VolumeLabel) ? "" : d.VolumeLabel + " ";
                double used = d.TotalSize > 0 ? 1 - (double)d.TotalFreeSpace / d.TotalSize : 0;
                var it = new ListViewItem([$"{label}({d.Name.TrimEnd('\\')})", Fmt.Size(d.TotalSize), Fmt.Size(d.TotalFreeSpace), "", $"{used:P1}", LastScan(d.Name)]) { Tag = used };
                _list.Items.Add(it);
                _drives.Add(d);
            }
            catch { /* drive vanished / not accessible */ }
        }

        foreach (var r in settings.Recent) _path.Items.Add(r);
        if (settings.Recent.Count > 0) _path.Text = settings.Recent[0];

        var browse = Ui.Btn("...", click: (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { SelectedPath = _path.Text, ShowNewFolderButton = false };
            if (dlg.ShowDialog(this) == DialogResult.OK) { _path.Text = dlg.SelectedPath; _folder.Checked = true; }
        });
        browse.MinimumSize = new Size(40, 26);
        _path.TextChanged += (_, _) => { if (_path.Focused) _folder.Checked = true; };

        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 6, Padding = new Padding(10) };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.Controls.Add(_all, 0, 0);
        grid.Controls.Add(_some, 0, 1);
        grid.Controls.Add(_list, 0, 2); grid.SetColumnSpan(_list, 2);
        grid.Controls.Add(_folder, 0, 3);
        grid.Controls.Add(_path, 0, 4);
        grid.Controls.Add(browse, 1, 4);
        grid.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        grid.Controls.Add(_useCache, 0, 5); grid.SetColumnSpan(_useCache, 2);
        _useCache.Enabled = settings.UseScanCache;

        var ok = Ui.Btn("Scan", DialogResult.None, (_, _) => Accept());
        var cancel = Ui.Btn("Cancel", DialogResult.Cancel);
        Controls.Add(grid);
        Controls.Add(Ui.ButtonRow(cancel, ok));
        AcceptButton = ok; CancelButton = cancel;
    }

    void DrawSub(object? sender, DrawListViewSubItemEventArgs e)
    {
        if (e.ColumnIndex != 3) { e.DrawDefault = true; return; }
        e.DrawBackground();
        double used = e.Item!.Tag is double d ? d : 0;
        var r = Rectangle.Inflate(e.Bounds, -4, -4);
        using var back = new SolidBrush(Color.Gainsboro);
        e.Graphics.FillRectangle(back, r);
        using var fore = new SolidBrush(used > 0.9 ? Color.Firebrick : Color.FromArgb(30, 60, 200));
        e.Graphics.FillRectangle(fore, r.X, r.Y, (int)(r.Width * used), r.Height);
    }

    void Accept()
    {
        SelectedPaths.Clear();
        if (_all.Checked)
            SelectedPaths.AddRange(_drives.Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable).Select(d => d.Name));
        else if (_some.Checked)
            SelectedPaths.AddRange(_list.CheckedItems.Cast<ListViewItem>().Select(i => _drives[i.Index].Name));
        else
        {
            var p = _path.Text.Trim().Trim('"');
            if (!Directory.Exists(p)) { MessageBox.Show(this, "That folder does not exist.", Text); return; }
            SelectedPaths.Add(p);
        }
        if (SelectedPaths.Count == 0) { MessageBox.Show(this, "Tick at least one drive, or choose a folder.", Text); return; }
        DialogResult = DialogResult.OK;
    }
}

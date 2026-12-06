namespace DiskLens;

public sealed record DeleteItem(DirNode Dir, int File, string Path, bool IsDir, long Size, long Items, string Usage, bool InUse, string? Verdict);

/// <summary>
/// Human-only deletion gate. Lists every selected item with its usage check and AI/built-in verdict;
/// the Delete button stays disabled until the user TYPES the word DELETE (paste is blocked).
/// Permanent delete additionally requires ticking an acknowledgement. Nothing in the AI layer can open this.
/// </summary>
public sealed class DeleteConfirmDialog : Form
{
    public const string Word = "DELETE";
    readonly TextBox _typed = new() { Width = 200, ShortcutsEnabled = false, CharacterCasing = CharacterCasing.Upper, Font = new Font("Consolas", 12f) };
    readonly RadioButton _recycle = new() { Text = "Move to Recycle Bin (can be restored)", AutoSize = true, Checked = true };
    readonly RadioButton _permanent = new() { Text = "Delete permanently (cannot be undone)", AutoSize = true };
    readonly CheckBox _ack = new() { Text = "I understand permanently deleted data cannot be recovered", AutoSize = true, Enabled = false };
    readonly Button _ok;

    public bool Permanent => _permanent.Checked;

    public DeleteConfirmDialog(IReadOnlyList<DeleteItem> items, bool permanentDefault)
    {
        Text = items.Count == 1 ? "Confirm delete" : $"Confirm delete of {items.Count} items";
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(980, 620);
        MinimumSize = new Size(700, 480);
        Font = SystemFonts.MessageBoxFont;
        _permanent.Checked = permanentDefault; _recycle.Checked = !permanentDefault;

        long total = items.Sum(i => i.Size);
        int inUse = items.Count(i => i.InUse);
        var head = new Label
        {
            Dock = DockStyle.Top, AutoSize = false, Height = inUse > 0 ? 56 : 34, Padding = new Padding(10, 8, 10, 0),
            Font = new Font(Font, FontStyle.Bold),
            Text = $"You are about to delete {items.Count} item(s), {Fmt.Size(total)} in total." +
                   (inUse > 0 ? $"\n⚠ {inUse} of them appear to be IN USE by an application (see the Usage column)." : ""),
            ForeColor = inUse > 0 ? Color.Firebrick : SystemColors.ControlText,
        };

        var lv = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, GridLines = true, ShowItemToolTips = true };
        lv.Columns.Add("Path", 380); lv.Columns.Add("Size", 80, HorizontalAlignment.Right); lv.Columns.Add("Items", 70, HorizontalAlignment.Right);
        lv.Columns.Add("Usage", 200); lv.Columns.Add("Assessment", 220);
        foreach (var i in items)
        {
            var row = new ListViewItem([i.Path, Fmt.Size(i.Size), i.IsDir ? Fmt.Num(i.Items) : "1", i.Usage, i.Verdict ?? ""])
            { UseItemStyleForSubItems = false, ToolTipText = i.Verdict ?? i.Usage };
            if (i.InUse) row.SubItems[3].ForeColor = Color.Firebrick;
            lv.Items.Add(row);
        }

        var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.TopDown, AutoSize = true, Padding = new Padding(10), WrapContents = false };
        bottom.Controls.Add(_recycle);
        bottom.Controls.Add(_permanent);
        bottom.Controls.Add(_ack);
        bottom.Controls.Add(Ui.Lbl($"To confirm, type  {Word}  in the box:", true));
        bottom.Controls.Add(_typed);

        _ok = Ui.Btn("Delete", DialogResult.OK);
        _ok.Enabled = false;
        _ok.ForeColor = Color.Firebrick;
        var cancel = Ui.Btn("Cancel", DialogResult.Cancel);

        Controls.Add(lv);
        Controls.Add(head);
        Controls.Add(bottom);
        Controls.Add(Ui.ButtonRow(cancel, _ok));
        CancelButton = cancel;

        _typed.TextChanged += (_, _) => Check();
        _permanent.CheckedChanged += (_, _) => { _ack.Enabled = _permanent.Checked; if (!_permanent.Checked) _ack.Checked = false; Check(); };
        _ack.CheckedChanged += (_, _) => Check();
        _ack.Enabled = _permanent.Checked;
        Shown += (_, _) => _typed.Focus();
    }

    void Check()
    {
        bool match = _typed.Text.Trim() == Word;
        _typed.BackColor = _typed.Text.Length == 0 ? SystemColors.Window : match ? Color.FromArgb(220, 255, 220) : Color.FromArgb(255, 225, 225);
        _ok.Enabled = match && (!_permanent.Checked || _ack.Checked);
    }
}

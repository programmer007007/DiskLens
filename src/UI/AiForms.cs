namespace DiskLens;

/// <summary>Shows one AI (or offline) verdict about a folder/file plus the usage evidence.</summary>
public sealed class AiResultForm : Form
{
    readonly RichTextBox _box = new() { Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = SystemColors.Window, DetectUrls = false };
    readonly TableLayoutPanel _ask = new() { Dock = DockStyle.Bottom, Height = 84, ColumnCount = 2, Padding = new Padding(10, 4, 10, 4), Visible = false };
    readonly TextBox _question = new() { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Segoe UI", 10f),
        PlaceholderText = "Ask a follow-up about this item… e.g. \"which subfolder is safe to clear?\"  (Enter = send, Shift+Enter = new line)" };
    readonly Button _send = Ui.Btn("Ask");
    readonly List<(string role, string text)> _history = new();
    AppSettings? _settings;
    string _context = "";
    public CancellationToken Token = CancellationToken.None;

    public AiResultForm(string title)
    {
        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(760, 600);
        Font = SystemFonts.MessageBoxFont;
        _box.Font = new Font("Segoe UI", 10f);
        // Shown modeless (Show, not ShowDialog): DialogResult alone would not close it, so close explicitly.
        var close = Ui.Btn("Close", click: (_, _) => Close());
        var copy = Ui.Btn("Copy", click: (_, _) => Clipboard.SetText(_box.Text));
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) { e.Handled = true; Close(); } };
        _ask.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _ask.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        _ask.Controls.Add(_question, 0, 0);
        _ask.Controls.Add(_send, 1, 0);
        _send.Click += async (_, _) => await AskFollowUp();
        _question.KeyDown += async (_, e) => { if (e.KeyCode == Keys.Enter && !e.Shift) { e.SuppressKeyPress = true; await AskFollowUp(); } };
        Controls.Add(new Panel { Dock = DockStyle.Fill, Padding = new Padding(12), Controls = { _box } });
        Controls.Add(_ask);
        Controls.Add(Ui.ButtonRow(close, copy));
    }

    public void Add(string text, bool bold = false, Color? color = null, float size = 10f)
    {
        _box.SelectionStart = _box.TextLength;
        _box.SelectionFont = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular);
        _box.SelectionColor = color ?? SystemColors.WindowText;
        _box.AppendText(text + Environment.NewLine);
    }

    public void Clear() => _box.Clear();

    /// <summary>Turns on follow-up chat after the first answer. Context = the same metadata the verdict was based on.</summary>
    public void EnableFollowUp(AppSettings settings, string itemContext, string firstAnswer)
    {
        _settings = settings;
        _context = itemContext;
        _history.Clear();
        _history.Add(("user", "Assess this item."));
        _history.Add(("assistant", firstAnswer));
        _ask.Visible = true;
        Add("");
        Add("You can ask follow-up questions below. The AI is read-only and cannot delete anything.", false, SystemColors.GrayText, 9f);
        _question.Focus();
    }

    async Task AskFollowUp()
    {
        string q = _question.Text.Trim();
        if (q.Length == 0 || _settings == null || !_send.Enabled) return;
        _question.Clear();
        Add("");
        Add("You", true, Color.SteelBlue);
        Add(q);
        _history.Add(("user", q));
        _send.Enabled = false; UseWaitCursor = true;
        try
        {
            var reply = await AiService.FollowUpAsync(_settings, _context, _history, Token);
            _history.Add(("assistant", reply));
            Add("");
            Add(_settings.Current.Model, true, Color.DarkGreen);
            Add(reply.Trim());
        }
        catch (OperationCanceledException) { _history.RemoveAt(_history.Count - 1); }
        catch (Exception ex) { _history.RemoveAt(_history.Count - 1); Add("Error: " + ex.Message, false, Color.Firebrick); }
        finally
        {
            if (!IsDisposed) { _send.Enabled = true; UseWaitCursor = false; _question.Focus(); _box.SelectionStart = _box.TextLength; _box.ScrollToCaret(); }
        }
    }

    public void ShowVerdict(AiVerdict v)
    {
        Add("AI assessment", true, null, 12f);
        Add(v.Summary);
        Add("");
        if (v.Owner.Length > 0) Add("Owner: " + v.Owner + (v.Category.Length > 0 ? $"   ·   Category: {v.Category}" : ""), true);
        if (v.InUse.Length > 0) Add($"In use: {v.InUse}" + (v.InUseEvidence.Length > 0 ? $" — {v.InUseEvidence}" : ""), true,
            v.InUse is "yes" or "likely" ? Color.Firebrick : null);
        if (v.SafeToDelete.Length > 0) Add("Safe to delete: " + v.SafeToDelete.ToUpperInvariant(), true, Ui.SafetyColor(v.SafeToDelete), 11f);
        if (v.DeleteImpact.Length > 0) Add("If deleted: " + v.DeleteImpact);
        if (v.Recommendation.Length > 0) { Add(""); Add("Recommendation: " + v.Recommendation, true); }
        if (v.Confidence > 0) Add($"Confidence: {v.Confidence:P0}", false, SystemColors.GrayText);
    }
}

/// <summary>Grid of AI verdicts for all children of a folder.</summary>
public sealed class ChildVerdictsForm : Form
{
    public event Action<DirNode>? Navigate;

    public ChildVerdictsForm(string parentPath, List<AiChildVerdict> items)
    {
        Text = "AI: what are the folders in " + parentPath;
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(1200, 640);
        Font = SystemFonts.MessageBoxFont;
        var lv = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, GridLines = true };
        foreach (var (h, w) in new[] { ("Name", 170), ("Size", 80), ("What it is", 330), ("Owner", 140), ("In use", 70), ("Delete?", 70), ("How to reclaim", 300) })
            lv.Columns.Add(h, w);
        foreach (var it in items)
        {
            var row = new ListViewItem([it.Name, it.Node != null ? Fmt.Size(it.Node.Size) : "", it.Summary, it.Owner, it.InUse, it.SafeToDelete, it.Note])
            { Tag = it.Node, UseItemStyleForSubItems = false };
            row.SubItems[5].ForeColor = Ui.SafetyColor(it.SafeToDelete);
            row.SubItems[5].Font = new Font(Font, FontStyle.Bold);
            if (it.InUse is "yes" or "likely") row.SubItems[4].ForeColor = Color.Firebrick;
            lv.Items.Add(row);
        }
        lv.DoubleClick += (_, _) => { if (lv.SelectedItems.Count > 0 && lv.SelectedItems[0].Tag is DirNode n) Navigate?.Invoke(n); };
        var close = Ui.Btn("Close", click: (_, _) => Close());
        Controls.Add(lv);
        Controls.Add(Ui.ButtonRow(close));
        Controls.Add(new Label { Dock = DockStyle.Top, Text = "  Double-click a row to select it in the tree. AI output is advice – the delete command still asks for typed confirmation.", Height = 24, TextAlign = ContentAlignment.MiddleLeft });
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) { e.Handled = true; Close(); } };
    }
}

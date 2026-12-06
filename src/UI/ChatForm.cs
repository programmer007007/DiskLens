namespace DiskLens;

/// <summary>
/// "Chat with your scan". Each question is sent with a fresh read-only text snapshot of the scan
/// (and of whatever is selected in the tree right now). The model has no tools – it can only answer.
/// </summary>
public sealed class ChatForm : Form
{
    readonly AppSettings _settings;
    readonly Func<Func<string>?> _snapshot;
    readonly List<(string role, string text)> _history = new();
    readonly RichTextBox _log = new() { Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = SystemColors.Window };
    readonly TextBox _input = new() { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical, Font = new Font("Segoe UI", 10f) };
    readonly Button _send;
    readonly Label _model = new() { AutoSize = true, ForeColor = SystemColors.GrayText, Margin = new Padding(8, 7, 0, 0) };
    readonly ComboBox _modelPick = new() { Width = 340, MaxDropDownItems = 25, AutoCompleteMode = AutoCompleteMode.SuggestAppend, AutoCompleteSource = AutoCompleteSource.ListItems };
    CancellationTokenSource? _cts;

    public ChatForm(AppSettings settings, Func<Func<string>?> snapshot)
    {
        _settings = settings;
        _snapshot = snapshot;
        Text = "DiskLens – Chat with your scan";
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(820, 760);
        Font = SystemFonts.MessageBoxFont;
        _log.Font = new Font("Segoe UI", 10f);

        _send = Ui.Btn("Send", click: async (_, _) => await Send());
        var clear = Ui.Btn("New chat", click: (_, _) => { _history.Clear(); _log.Clear(); Intro(); });
        var stop = Ui.Btn("Stop", click: (_, _) => _cts?.Cancel());
        var inputRow = new TableLayoutPanel { Dock = DockStyle.Bottom, Height = 96, ColumnCount = 2, Padding = new Padding(8) };
        inputRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        inputRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.AddRange([_send, stop, clear]);
        inputRow.Controls.Add(_input, 0, 0);
        inputRow.Controls.Add(buttons, 1, 0);
        _input.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && !e.Shift) { e.SuppressKeyPress = true; await Send(); }
        };

        Controls.Add(new Panel { Dock = DockStyle.Fill, Padding = new Padding(10), Controls = { _log } });
        var top = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 34, Padding = new Padding(6, 4, 6, 0), WrapContents = false };
        top.Controls.Add(new Label { Text = "Model:", AutoSize = true, Margin = new Padding(0, 7, 4, 0) });
        top.Controls.Add(_modelPick);
        top.Controls.Add(_model);
        Controls.Add(top);
        _modelPick.SelectedIndexChanged += (_, _) => UseModel();
        _modelPick.Leave += (_, _) => UseModel();
        Controls.Add(inputRow);
        Shown += (_, _) => _input.Focus();
        Activated += (_, _) => RefreshModels();
        Intro();
    }

    void RefreshModels()
    {
        _model.Text = $"{_settings.Provider}  ·  read-only: the AI cannot delete or change files";
        if (!_settings.AiEnabled) { _modelPick.Enabled = false; _modelPick.Text = "AI off"; return; }
        _modelPick.Enabled = true;
        var cfg = _settings.Current;
        _modelPick.BeginUpdate();
        _modelPick.Items.Clear();
        _modelPick.Items.AddRange(cfg.Models.Cast<object>().ToArray());
        _modelPick.EndUpdate();
        _modelPick.Text = cfg.Model;
    }

    void UseModel()
    {
        if (!_settings.AiEnabled) return;
        var m = _modelPick.Text.Trim();
        if (m.Length == 0 || m == _settings.Current.Model) return;
        _settings.Current.Model = m;
        _settings.Save();
    }

    void Intro()
    {
        Append("DiskLens", "Ask anything about this scan, for example:\n" +
               "• What are the 10 biggest things I could safely clean up?\n" +
               "• What is .gradle / AppData\\Local\\Docker and is it in use?\n" +
               "• Which folders haven't changed in over a year?\n" +
               "Select a folder in the main window first to ask about it in detail. " +
               "I can only advise – deleting is done by you (select items, press Delete, type DELETE).", Color.DimGray);
    }

    void Append(string who, string text, Color color)
    {
        _log.SelectionStart = _log.TextLength;
        _log.SelectionFont = new Font("Segoe UI", 10f, FontStyle.Bold);
        _log.SelectionColor = color;
        _log.AppendText(who + Environment.NewLine);
        _log.SelectionFont = new Font("Segoe UI", 10f);
        _log.SelectionColor = SystemColors.WindowText;
        _log.AppendText(text.Trim() + Environment.NewLine + Environment.NewLine);
        _log.ScrollToCaret();
    }

    async Task Send()
    {
        string q = _input.Text.Trim();
        if (q.Length == 0 || !_send.Enabled) return;
        if (!_settings.AiEnabled) { Append("DiskLens", "AI is off. Choose a provider in Options > AI settings.", Color.Firebrick); return; }
        var snap = _snapshot();
        if (snap == null) { Append("DiskLens", "Scan a drive or folder first.", Color.Firebrick); return; }

        _input.Clear();
        Append("You", q, Color.SteelBlue);
        _history.Add(("user", q));
        _send.Enabled = false;
        UseWaitCursor = true;
        _cts = new CancellationTokenSource();
        try
        {
            string snapshot = await Task.Run(snap);
            var reply = await AiService.ChatAsync(_settings, snapshot, _history, _cts.Token);
            _history.Add(("assistant", reply));
            Append(_settings.Current.Model, reply, Color.DarkGreen);
        }
        catch (OperationCanceledException) { _history.RemoveAt(_history.Count - 1); Append("DiskLens", "Stopped.", Color.DimGray); }
        catch (Exception ex) { _history.RemoveAt(_history.Count - 1); Append("Error", ex.Message, Color.Firebrick); }
        finally { _send.Enabled = true; UseWaitCursor = false; _input.Focus(); }
    }
}

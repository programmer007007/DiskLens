namespace DiskLens;

public sealed class SettingsForm : Form
{
    readonly AppSettings _s;
    // edits are kept per provider until Save
    readonly Dictionary<string, (string url, string model, string? newKey, bool clearKey)> _edits = new();
    string? _shown;

    readonly ComboBox _provider = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 300 };
    readonly TextBox _url = new() { Width = 380 };
    readonly ComboBox _model = new() { Width = 380, MaxDropDownItems = 25, AutoCompleteMode = AutoCompleteMode.SuggestAppend, AutoCompleteSource = AutoCompleteSource.ListItems };
    readonly Button _loadModels = new() { Text = "Load models", AutoSize = true };
    readonly Label _modelInfo = new() { AutoSize = true, ForeColor = SystemColors.GrayText };
    CancellationTokenSource? _modelCts;
    readonly ComboBox _effort = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120 };
    readonly TextBox _key = new() { Width = 380, UseSystemPasswordChar = true };
    readonly LinkLabel _clearKey = new() { Text = "Remove stored key", AutoSize = true };
    readonly Label _keyNote = new() { AutoSize = true, MaximumSize = new Size(520, 0), ForeColor = SystemColors.GrayText };
    readonly CheckBox _names = new() { Text = "Send names of child files/folders (better answers)", AutoSize = true };
    readonly CheckBox _usage = new() { Text = "Send live usage evidence (processes, services, installed apps)", AutoSize = true };
    readonly NumericUpDown _max = new() { Minimum = 5, Maximum = 200, Width = 80 };
    readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(520, 0) };

    static readonly string[] ClaudeModels = ["claude-opus-5-5", "claude-sonnet-5-5", "claude-haiku-5-5", "claude-fable-5-2"];

    public SettingsForm(AppSettings s)
    {
        _s = s;
        Text = "AI Settings";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false;
        AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Font = SystemFonts.MessageBoxFont;

        _provider.Items.AddRange(s.Providers.Keys.Cast<object>().ToArray());
        _provider.Items.Add(AppSettings.Off);
        _effort.Items.AddRange(["low", "medium", "high"]);
        _effort.SelectedItem = s.Effort;
        if (_effort.SelectedIndex < 0) _effort.SelectedIndex = 1;
        _names.Checked = s.SendChildNames;
        _usage.Checked = s.IncludeUsageFacts;
        _max.Value = Math.Clamp(s.MaxChildren, 5, 200);

        var t = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Padding = new Padding(12), Dock = DockStyle.Fill };
        void Row(string label, Control c) { t.Controls.Add(Ui.Lbl(label)); t.Controls.Add(c); }
        Row("Provider", _provider);
        Row("Base URL", _url);
        Row("Model", new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0), Controls = { _model, _loadModels } });
        t.Controls.Add(new Label()); t.Controls.Add(_modelInfo);
        Row("Effort (Claude)", _effort);
        Row("API key", _key);
        t.Controls.Add(new Label()); t.Controls.Add(_clearKey);
        t.Controls.Add(new Label()); t.Controls.Add(_keyNote);
        t.Controls.Add(Ui.Lbl("Privacy", true)); t.Controls.Add(new Label());
        t.Controls.Add(new Label()); t.Controls.Add(_names);
        t.Controls.Add(new Label()); t.Controls.Add(_usage);
        Row("Max children sent", _max);
        t.Controls.Add(new Label()); t.Controls.Add(new Label
        {
            AutoSize = true, MaximumSize = new Size(520, 0), ForeColor = SystemColors.GrayText,
            Text = "Only metadata is sent: paths, names, sizes, dates and usage evidence. File contents are never read or sent.\n" +
                   "The AI is advisory only: it has no tools and cannot delete or change anything. Keys are encrypted with Windows DPAPI.",
        });
        t.Controls.Add(new Label()); t.Controls.Add(_status);

        _provider.SelectedIndexChanged += (_, _) => ShowProvider();
        _loadModels.Click += async (_, _) => await LoadModels(force: true);
        _key.Leave += async (_, _) => { if (_key.Text.Trim().Length > 10) await LoadModels(force: true); };
        _clearKey.LinkClicked += (_, _) =>
        {
            if (_shown == null) return;
            _edits[_shown] = (_url.Text, _model.Text, null, true);
            _key.Text = "";
            _key.PlaceholderText = "(will be removed on Save)";
        };

        var save = Ui.Btn("Save", DialogResult.OK, (_, _) => Apply());
        var cancel = Ui.Btn("Cancel", DialogResult.Cancel);
        var test = Ui.Btn("Test connection", click: async (_, _) => await Test());
        Controls.Add(t);
        Controls.Add(Ui.ButtonRow(cancel, save, test));
        AcceptButton = save; CancelButton = cancel;

        _provider.SelectedItem = s.Provider;
        if (_provider.SelectedIndex < 0) _provider.SelectedIndex = 0;
    }

    void StashCurrent()
    {
        if (_shown == null || _shown == AppSettings.Off) return;
        bool clear = _edits.TryGetValue(_shown, out var prev) && prev.clearKey && _key.Text.Length == 0;
        _edits[_shown] = (_url.Text.Trim(), _model.Text.Trim(), _key.Text.Length > 0 ? _key.Text : prev.newKey, clear);
    }

    void ShowProvider()
    {
        StashCurrent();
        _shown = (string)_provider.SelectedItem!;
        bool off = _shown == AppSettings.Off;
        _url.Enabled = _model.Enabled = _key.Enabled = _clearKey.Enabled = !off;
        _effort.Enabled = _shown == AppSettings.Claude;
        if (off) { _keyNote.Text = "AI features are disabled. Usage checks and built-in hints still work."; return; }

        var cfg = _s.Providers[_shown];
        var e = _edits.TryGetValue(_shown, out var ed) ? ed : (cfg.BaseUrl, cfg.Model, null, false);
        _url.Text = e.Item1;
        _url.ReadOnly = _shown == AppSettings.Claude;
        FillModels(cfg.Models, e.Item2);
        _modelInfo.Text = cfg.Models.Count > 0
            ? $"{cfg.Models.Count} models (fetched {cfg.ModelsFetchedUtc?.ToLocalTime():g}) – type to filter"
            : "Click 'Load models' (or paste a key) to fetch the list from the provider";
        bool canFetch = !cfg.NeedsKey || cfg.ApiKeyProtected != null || _shown == AppSettings.Claude;
        bool stale = cfg.Models.Count == 0 || cfg.ModelsFetchedUtc == null || (DateTime.UtcNow - cfg.ModelsFetchedUtc.Value).TotalHours > 24;
        if (canFetch && stale) _ = LoadModels(force: false);
        _key.Text = e.Item3 ?? "";
        bool stored = cfg.ApiKeyProtected != null && !e.Item4;
        _key.PlaceholderText = stored ? "(key stored, encrypted – type to replace)" : cfg.NeedsKey ? "paste API key" : "(not needed for a local server)";
        _keyNote.Text = _shown switch
        {
            AppSettings.Claude => "Blank key = use ANTHROPIC_API_KEY or `ant auth login`. Uses the official Anthropic SDK.",
            "OpenRouter" => "Key from openrouter.ai/keys. Model = any OpenRouter slug, e.g. deepseek/deepseek-chat, anthropic/…, google/…",
            "DeepSeek" => "Key from platform.deepseek.com. Models: deepseek-chat, deepseek-reasoner.",
            "Ollama (local)" => "Runs on this PC – nothing leaves the machine. Model = a name from `ollama list`.",
            "LM Studio (local)" => "Start the LM Studio server first. Model = the loaded model id.",
            _ => "Any server that implements the OpenAI /chat/completions API.",
        };
    }

    void FillModels(List<string> models, string current)
    {
        _model.BeginUpdate();
        _model.Items.Clear();
        var all = models.Count > 0 ? models : _shown == AppSettings.Claude ? ClaudeModels.ToList() : new List<string>();
        _model.Items.AddRange(all.Cast<object>().ToArray());
        _model.EndUpdate();
        _model.Text = current;
    }

    async Task LoadModels(bool force)
    {
        if (_shown == null || _shown == AppSettings.Off) return;
        string provider = _shown;
        var cfg = _s.Providers[provider];
        _modelCts?.Cancel();
        var cts = _modelCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _modelInfo.ForeColor = SystemColors.GrayText;
        _modelInfo.Text = "Loading models…";
        _loadModels.Enabled = false;
        try
        {
            // use the URL / key typed in this dialog even before Save
            var probe = new ProviderConfig { BaseUrl = _url.Text.Trim().Length > 0 ? _url.Text.Trim() : cfg.BaseUrl, ApiKeyProtected = cfg.ApiKeyProtected, NeedsKey = cfg.NeedsKey };
            string? typedKey = _key.Text.Trim().Length > 0 ? _key.Text.Trim() : _edits.TryGetValue(provider, out var ed) ? ed.newKey : null;
            var models = await AiService.ListModelsAsync(provider, probe, typedKey, cts.Token);
            if (cts != _modelCts || _shown != provider) return;
            cfg.Models = models;
            cfg.ModelsFetchedUtc = DateTime.UtcNow;
            _s.Save();
            string keep = _model.Text;
            if (string.IsNullOrWhiteSpace(keep) || (models.Count > 0 && !models.Contains(keep) && !force)) keep = models.Contains(cfg.Model) ? cfg.Model : keep;
            FillModels(models, keep);
            _modelInfo.Text = $"{models.Count} models loaded from {provider} – type to filter";
        }
        catch (Exception ex)
        {
            if (cts != _modelCts) return;
            _modelInfo.ForeColor = Color.Firebrick;
            _modelInfo.Text = "Could not load models: " + (ex is OperationCanceledException ? "timed out" : ex.Message);
        }
        finally { _loadModels.Enabled = true; }
    }

    void Apply()
    {
        StashCurrent();
        foreach (var (name, e) in _edits)
        {
            var cfg = _s.Providers[name];
            if (!string.IsNullOrWhiteSpace(e.url)) cfg.BaseUrl = e.url;
            if (!string.IsNullOrWhiteSpace(e.model)) cfg.Model = e.model;
            if (e.clearKey) cfg.ApiKeyProtected = null;
            if (!string.IsNullOrWhiteSpace(e.newKey)) cfg.ApiKeyProtected = AppSettings.Protect(e.newKey);
        }
        _edits.Clear();
        _key.Text = "";
        _s.Provider = (string)_provider.SelectedItem!;
        _s.Effort = (string)_effort.SelectedItem!;
        _s.SendChildNames = _names.Checked;
        _s.IncludeUsageFacts = _usage.Checked;
        _s.MaxChildren = (int)_max.Value;
        _s.Save();
        _shown = null;
        ShowProvider();
    }

    async Task Test()
    {
        Apply();
        _status.ForeColor = SystemColors.ControlText;
        _status.Text = $"Testing {_s.CurrentModelLabel}…";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var r = await AiService.TestAsync(_s, cts.Token);
            _status.ForeColor = Color.DarkGreen;
            _status.Text = "Connected. Model replied: " + (r.Length > 200 ? r[..200] : r).Trim();
        }
        catch (Exception ex)
        {
            _status.ForeColor = Color.Firebrick;
            _status.Text = "Failed: " + ex.Message;
        }
    }
}

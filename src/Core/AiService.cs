using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic;
using Anthropic.Models.Beta.Messages;

namespace DiskLens;

public sealed class AiVerdict
{
    public string Path = "";
    public string Summary = "", Owner = "", Category = "", InUse = "", InUseEvidence = "",
        SafeToDelete = "", DeleteImpact = "", Recommendation = "";
    public double Confidence;
    public string Raw = "";
}

public sealed class AiChildVerdict
{
    public string Name = "", Summary = "", Owner = "", Category = "", InUse = "", SafeToDelete = "", Note = "";
    public DirNode? Node;
}

/// <summary>
/// Sends folder METADATA (names, sizes, dates, usage evidence – never file contents) to the configured model.
/// Claude goes through the official Anthropic SDK; Ollama (local, private) through its native /api/chat.
/// </summary>
public static class AiService
{
    const string SingleSystem =
        "You are the storage analyst inside DiskLens, a Windows disk usage tool. You receive metadata about ONE folder or file " +
        "(never its contents): path, sizes, child entry names, extension mix, timestamps, and evidence gathered from the live " +
        "system about whether applications use it (running processes, open file handles, services, installed programs, startup " +
        "entries, PATH). Identify what it is and which application or tool created it, judge whether it is in active use, and " +
        "explain what happens if the user deletes it. Base 'in_use' only on the evidence and timestamps given; answer 'unknown' " +
        "rather than guessing when evidence is thin. Be concrete: name the application, say whether the data regenerates " +
        "(cache/build output) or is irreplaceable (user data, saves, keys, databases), and give the supported way to reclaim " +
        "the space when one exists (e.g. 'docker system prune', 'npm cache clean --force', uninstall via Settings > Apps). " +
        "Reply with ONLY a JSON object, no markdown, with keys: summary (1-3 sentences), owner (application/tool or 'unknown'), " +
        "category (cache | build-output | package-cache | app-data | app-install | user-data | system | temp | backup | media | " +
        "vm-image | logs | unknown), in_use ('yes' | 'likely' | 'no' | 'unknown'), in_use_evidence (short), safe_to_delete " +
        "('safe' | 'caution' | 'unsafe'), delete_impact (what breaks or is lost), recommendation (what the user should do), " +
        "confidence (number 0-1).";

    const string BatchSystem =
        "You are the storage analyst inside DiskLens, a Windows disk usage tool. You receive the parent folder path and a list of " +
        "its subfolders/files with sizes, last-change age, a few sample child names and live usage evidence. For EACH entry decide " +
        "what it is, which application owns it, whether it is in use (from the evidence and timestamps only; 'unknown' when thin) " +
        "and whether deleting it is safe. Reply with ONLY a JSON object, no markdown: {\"items\":[{\"name\":..., \"summary\": " +
        "(<=20 words), \"owner\":..., \"category\":..., \"in_use\": 'yes'|'likely'|'no'|'unknown', \"safe_to_delete\": " +
        "'safe'|'caution'|'unsafe', \"note\": (<=20 words: how to reclaim space properly)}]} with one item per entry, same names.";

    static readonly HashSet<string> FallbackModels = ["claude-fable-5-2", "claude-fable-5-1", "claude-opus-5-5", "claude-opus-5", "claude-sonnet-5-5"];
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    // ------------------------------------------------------------------ context building

    public static string DescribeItem(DirNode dir, int fileIndex, UsageReport? usage, AppSettings s)
    {
        var sb = new StringBuilder();
        var known = FolderKnowledge.Lookup(fileIndex < 0 ? dir.FullPath : dir.FilePath(fileIndex));
        if (fileIndex >= 0)
        {
            var f = dir.Files[fileIndex];
            sb.AppendLine($"Type: file");
            sb.AppendLine($"Path: {dir.FilePath(fileIndex)}");
            sb.AppendLine($"Size: {Fmt.Size(f.Size)}  Last modified: {Fmt.Date(f.LastWrite)} ({Fmt.Age(f.LastWrite)})  Attributes: {Fmt.Attr(f.Attributes)}");
            if (s.SendChildNames)
                sb.AppendLine("Sibling files: " + string.Join(", ", dir.Files.Take(20).Select(x => $"{x.Name} ({Fmt.Size(x.Size)})")));
        }
        else
        {
            sb.AppendLine("Type: folder");
            sb.AppendLine($"Path: {dir.FullPath}");
            sb.AppendLine($"Total size: {Fmt.Size(dir.Size)}  Files: {Fmt.Num(dir.FileCount)}  Subfolders: {Fmt.Num(dir.DirCount)}");
            sb.AppendLine($"Newest change inside: {Fmt.Date(dir.LastWrite)} ({Fmt.Age(dir.LastWrite)})  Attributes: {Fmt.Attr(dir.Attributes)}");
            if ((dir.Flags & NodeFlags.Reparse) != 0) sb.AppendLine("Note: this is a junction/symlink (target not scanned).");
            if (s.SendChildNames)
            {
                sb.AppendLine("Largest children:");
                foreach (var c in dir.Dirs.Take(s.MaxChildren))
                    sb.AppendLine($"  [dir]  {c.Name}  {Fmt.Size(c.Size)}  {Fmt.Num(c.FileCount)} files  changed {Fmt.Age(c.LastWrite)}");
                foreach (var f in dir.Files.Take(Math.Max(5, s.MaxChildren / 2)))
                    sb.AppendLine($"  [file] {f.Name}  {Fmt.Size(f.Size)}  changed {Fmt.Age(f.LastWrite)}");
            }
            var exts = Aggregator.ExtensionStats(dir).Take(10);
            sb.AppendLine("Extension mix: " + string.Join(", ", exts.Select(e => $".{(e.Ext == 0 ? "(none)" : ExtRegistry.Name(e.Ext))} {Fmt.Size(e.Bytes)}")));
        }
        if (known != null) sb.AppendLine($"Built-in hint: {known.What} (owner: {known.Owner}, typical safety: {known.Safety}, how to clean: {known.HowToClean})");
        if (usage != null && s.IncludeUsageFacts)
        {
            sb.AppendLine("Live usage evidence:");
            sb.AppendLine(usage.ToText());
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------ public API

    public static async Task<AiVerdict> ExplainAsync(AppSettings s, string context, string path, CancellationToken ct)
    {
        string text = await AskAsync(s, SingleSystem, context, ct);
        var v = new AiVerdict { Path = path, Raw = text };
        var o = ExtractJson(text) as JsonObject;
        if (o == null) { v.Summary = text; return v; }
        v.Summary = Str(o, "summary"); v.Owner = Str(o, "owner"); v.Category = Str(o, "category");
        v.InUse = Str(o, "in_use"); v.InUseEvidence = Str(o, "in_use_evidence"); v.SafeToDelete = Str(o, "safe_to_delete");
        v.DeleteImpact = Str(o, "delete_impact"); v.Recommendation = Str(o, "recommendation");
        double.TryParse(Str(o, "confidence"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v.Confidence);
        return v;
    }

    public static async Task<List<AiChildVerdict>> ClassifyChildrenAsync(AppSettings s, DirNode parent, IReadOnlyList<DirNode> kids, UsageSnapshot snap, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Parent folder: {parent.FullPath} ({Fmt.Size(parent.Size)})");
        sb.AppendLine("Entries:");
        foreach (var k in kids)
        {
            var usage = s.IncludeUsageFacts ? snap.Inspect(k.FullPath, true, k.LastWrite, null) : null;
            sb.Append($"- name: {k.Name} | size: {Fmt.Size(k.Size)} | files: {Fmt.Num(k.FileCount)} | last change: {Fmt.Age(k.LastWrite)}");
            if (s.SendChildNames)
                sb.Append(" | contains: " + string.Join(", ", k.Dirs.Take(6).Select(d => d.Name + "/").Concat(k.Files.Take(6).Select(f => f.Name))));
            var known = FolderKnowledge.Lookup(k.FullPath);
            if (known != null) sb.Append($" | hint: {known.What}");
            if (usage != null && (usage.Evidence.Count > 0 || usage.Hints.Count > 0))
                sb.Append(" | evidence: " + string.Join("; ", usage.Evidence.Concat(usage.Hints)));
            sb.AppendLine();
        }
        string text = await AskAsync(s, BatchSystem, sb.ToString(), ct);
        var list = new List<AiChildVerdict>();
        if (ExtractJson(text) is JsonObject o && o["items"] is JsonArray arr)
            foreach (var it in arr.OfType<JsonObject>())
            {
                var v = new AiChildVerdict
                {
                    Name = Str(it, "name"), Summary = Str(it, "summary"), Owner = Str(it, "owner"), Category = Str(it, "category"),
                    InUse = Str(it, "in_use"), SafeToDelete = Str(it, "safe_to_delete"), Note = Str(it, "note"),
                };
                v.Node = kids.FirstOrDefault(k => string.Equals(k.Name, v.Name, StringComparison.OrdinalIgnoreCase));
                list.Add(v);
            }
        else throw new InvalidOperationException("The model did not return the expected JSON:\n\n" + text);
        return list;
    }

    public static Task<string> TestAsync(AppSettings s, CancellationToken ct) =>
        AskAsync(s, "Reply with the single word OK.", [("user", "Connection test from DiskLens.")], ct);

    // ------------------------------------------------------------------ chat with the scan (READ-ONLY)

    /// <summary>
    /// The chat model gets a text snapshot of the scan and NOTHING else: no tools, no function calling,
    /// no callbacks into the app. It physically cannot delete, move or change anything.
    /// </summary>
    public const string ChatSystem =
        "You are the assistant inside DiskLens, a Windows disk usage analyser. Below is a READ-ONLY snapshot of the user's " +
        "scan (folder tree with sizes, largest files, extension statistics, the currently selected item and live usage " +
        "evidence). Answer questions about what is using space, what folders are, which application owns them, whether " +
        "they look in use, and what could be cleaned up and how. Quote sizes and full paths from the snapshot; if the " +
        "snapshot does not contain something, say so and suggest the user select that folder (the snapshot then includes " +
        "it in detail). You have no tools and cannot delete, move or modify anything. If the user asks you to delete " +
        "something, say that deletion is only done by them in DiskLens: select the items in the tree (Ctrl/Shift for " +
        "several), press Delete and type DELETE to confirm. Never claim you deleted anything. Be concise; use short lists.";

    const string FollowUpSystem =
        "You are the storage analyst inside DiskLens, a Windows disk usage tool. You already assessed ONE folder or file; its " +
        "metadata and live usage evidence are below (never file contents). Answer the user's follow-up questions about it in " +
        "plain prose (no JSON): what specific subfolders/files are, which app owns it, whether it is in use, what breaks if it " +
        "is removed, and the supported way to reclaim space (exact commands or Settings paths). Stay grounded in the metadata; " +
        "say when something cannot be known from it. You have no tools and cannot delete, move or modify anything. If asked to " +
        "delete, explain the user does that in DiskLens: select it, press Delete and type DELETE. Be concise.";

    /// <summary>Follow-up questions about an item after Explain. Read-only: plain text in, plain text out, no tools.</summary>
    public static Task<string> FollowUpAsync(AppSettings s, string itemContext, IReadOnlyList<(string role, string text)> history, CancellationToken ct) =>
        AskAsync(s, FollowUpSystem + "\n\n=== ITEM METADATA ===\n" + itemContext, history, ct);

    public static string VerdictText(AiVerdict v) =>
        $"{v.Summary}\nOwner: {v.Owner}. Category: {v.Category}. In use: {v.InUse} ({v.InUseEvidence}). " +
        $"Safe to delete: {v.SafeToDelete}. If deleted: {v.DeleteImpact}. Recommendation: {v.Recommendation}";

    public static Task<string> ChatAsync(AppSettings s, string snapshot, IReadOnlyList<(string role, string text)> history, CancellationToken ct) =>
        AskAsync(s, ChatSystem + "\n\n=== SCAN SNAPSHOT ===\n" + snapshot, history, ct);

    /// <summary>Compact, bounded text description of the scan for the chat model.</summary>
    public static string ScanSnapshot(DirNode root, DirNode? selDir, int selFile, AppSettings s)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Scan root: {root.FullPath}  total {Fmt.Size(root.Size)}, {Fmt.Num(root.FileCount)} files, {Fmt.Num(root.DirCount)} folders");
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.IsReady && d.DriveType == DriveType.Fixed)
                    sb.AppendLine($"Drive {d.Name} free {Fmt.Size(d.TotalFreeSpace)} of {Fmt.Size(d.TotalSize)}");
            }
            catch { }
        }

        sb.AppendLine();
        sb.AppendLine("Folder tree (size, files, last change); folders under 0.3% of the total are omitted:");
        long min = Math.Max(1, root.Size / 333);
        int lines = 0;
        void Walk(DirNode d, int depth)
        {
            if (lines > 350) return;
            sb.Append(new string(' ', depth * 2)).Append(d.IsScanRoot || d.IsVirtual ? d.FullPath : d.Name)
              .Append($"  {Fmt.Size(d.Size)}, {Fmt.Num(d.FileCount)} files, {Fmt.Age(d.LastWrite)}")
              .AppendLine((d.Flags & NodeFlags.Reparse) != 0 ? " (link)" : "");
            lines++;
            if (depth >= 5) return;
            foreach (var c in d.Dirs) if (c.Size >= min) Walk(c, depth + 1);
        }
        Walk(root, 0);

        sb.AppendLine();
        sb.AppendLine("40 largest files:");
        var heap = new PriorityQueue<(DirNode d, int i), long>();
        var stack = new Stack<DirNode>(); stack.Push(root);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            for (int i = 0; i < d.Files.Length && i < 40; i++) // files are sorted desc per folder
            {
                long sz = d.Files[i].Size;
                if (heap.Count < 40) heap.Enqueue((d, i), sz);
                else if (heap.TryPeek(out _, out long smallest) && sz > smallest) { heap.Dequeue(); heap.Enqueue((d, i), sz); }
                else break;
            }
            foreach (var c in d.Dirs) stack.Push(c);
        }
        var top = new List<(DirNode d, int i)>();
        while (heap.Count > 0) top.Add(heap.Dequeue());
        top.Reverse();
        foreach (var (d, i) in top) sb.AppendLine($"  {d.FilePath(i)}  {Fmt.Size(d.Files[i].Size)}  {Fmt.Age(d.Files[i].LastWrite)}");

        sb.AppendLine();
        sb.AppendLine("Extensions by bytes: " + string.Join(", ", Aggregator.ExtensionStats(root).Take(25)
            .Select(e => $".{(e.Ext == 0 ? "(none)" : ExtRegistry.Name(e.Ext))} {Fmt.Size(e.Bytes)} ({Fmt.Num(e.Files)} files)")));

        if (selDir != null && !selDir.IsVirtual)
        {
            sb.AppendLine();
            sb.AppendLine("=== Currently selected item ===");
            UsageReport? usage = null;
            if (s.IncludeUsageFacts)
                try
                {
                    var snap = UsageSnapshot.Get();
                    usage = selFile >= 0 ? snap.Inspect(selDir.FilePath(selFile), false, selDir.Files[selFile].LastWrite, null)
                                         : snap.Inspect(selDir.FullPath, true, selDir.LastWrite, null);
                }
                catch { }
            sb.Append(DescribeItem(selDir, selFile, usage, s));
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------ providers

    static Task<string> AskAsync(AppSettings s, string system, string user, CancellationToken ct) =>
        AskAsync(s, system, [("user", user)], ct);

    static async Task<string> AskAsync(AppSettings s, string system, IReadOnlyList<(string role, string text)> msgs, CancellationToken ct)
    {
        if (!s.AiEnabled) throw new InvalidOperationException("AI is turned off. Enable it in Options > AI settings.");
        return s.Provider == AppSettings.Claude
            ? await AskClaudeAsync(s, system, msgs, ct)
            : await AskOpenAiCompatibleAsync(s, system, msgs, ct);
    }

    static async Task<string> AskClaudeAsync(AppSettings s, string system, IReadOnlyList<(string role, string text)> msgs, CancellationToken ct)
    {
        var cfg = s.Current;
        string? key = AppSettings.Unprotect(cfg.ApiKeyProtected);
        // Blank key => SDK resolves ANTHROPIC_API_KEY / `ant auth login` profile itself.
        AnthropicClient client = string.IsNullOrEmpty(key) ? new() : new() { ApiKey = key };

        var effort = s.Effort switch { "low" => Effort.Low, "high" => Effort.High, _ => Effort.Medium };
        var messages = new List<BetaMessageParam>();
        foreach (var (role, text) in msgs)
        {
            if (role == "assistant") messages.Add(new BetaAssistantMessageParam { Content = text });
            else messages.Add(new BetaUserMessageParam { Content = text });
        }
        var p = new MessageCreateParams
        {
            Model = cfg.Model,
            MaxTokens = 16000,
            System = system,
            OutputConfig = new BetaOutputConfig { Effort = effort },
            Messages = messages,
        };
        if (FallbackModels.Contains(cfg.Model))
            p = p with { Betas = ["server-side-fallback-2026-07-01"], Fallbacks = new Default() };

        var msg = await client.Beta.Messages.Create(p, ct);
        var reply = string.Concat(msg.Content.Select(b => b.Value).OfType<BetaTextBlock>().Select(t => t.Text));
        if (msg.StopReason == "refusal")
            throw new InvalidOperationException("Claude declined this request." + (reply.Length > 0 ? "\n" + reply : ""));
        return reply;
    }

    /// <summary>OpenRouter, DeepSeek, OpenAI, Ollama, LM Studio and any other /chat/completions endpoint. No tools are ever sent.</summary>
    static async Task<string> AskOpenAiCompatibleAsync(AppSettings s, string system, IReadOnlyList<(string role, string text)> msgs, CancellationToken ct)
    {
        var cfg = s.Current;
        string? key = AppSettings.Unprotect(cfg.ApiKeyProtected);
        if (cfg.NeedsKey && string.IsNullOrEmpty(key))
            throw new InvalidOperationException($"No API key stored for {s.Provider}. Add it in Options > AI settings.");

        var all = new List<object> { new { role = "system", content = system } };
        all.AddRange(msgs.Select(m => (object)new { role = m.role == "assistant" ? "assistant" : "user", content = m.text }));
        var body = new { model = cfg.Model, messages = all, stream = false };

        using var req = new HttpRequestMessage(HttpMethod.Post, cfg.BaseUrl.TrimEnd('/') + "/chat/completions")
        {
            Content = JsonContent.Create(body),
        };
        if (!string.IsNullOrEmpty(key)) req.Headers.Authorization = new("Bearer", key);
        if (s.Provider == "OpenRouter") { req.Headers.Add("X-Title", "DiskLens"); }

        using var resp = await Http.SendAsync(req, ct);
        var json = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"{s.Provider} returned HTTP {(int)resp.StatusCode}: {Trim(json)}");
        var node = JsonNode.Parse(json);
        var content = node?["choices"]?[0]?["message"]?["content"];
        if (content == null) throw new InvalidOperationException($"{s.Provider} returned no message: {Trim(json)}");
        return content is JsonValue v && v.TryGetValue<string>(out var str) ? str : content.ToJsonString();
    }

    // ------------------------------------------------------------------ model discovery

    /// <summary>Lists the models the provider offers for this key. Claude: SDK Models API; others: GET {base}/models.</summary>
    public static async Task<List<string>> ListModelsAsync(string provider, ProviderConfig cfg, string? plainKeyOverride, CancellationToken ct)
    {
        string? key = !string.IsNullOrWhiteSpace(plainKeyOverride) ? plainKeyOverride.Trim() : AppSettings.Unprotect(cfg.ApiKeyProtected);
        var list = new List<string>();
        if (provider == AppSettings.Claude)
        {
            AnthropicClient client = string.IsNullOrEmpty(key) ? new() : new() { ApiKey = key };
            var page = await client.Models.List(new Anthropic.Models.Models.ModelListParams { Limit = 1000 }, ct);
            foreach (var m in page.Items) list.Add(m.ID);
            return list;
        }

        using var req = new HttpRequestMessage(HttpMethod.Get, cfg.BaseUrl.TrimEnd('/') + "/models");
        if (!string.IsNullOrEmpty(key)) req.Headers.Authorization = new("Bearer", key);
        using var resp = await Http.SendAsync(req, ct);
        var json = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"{provider} /models returned HTTP {(int)resp.StatusCode}: {Trim(json)}");
        var node = JsonNode.Parse(json);
        var arr = node?["data"] as JsonArray ?? node?["models"] as JsonArray ?? node as JsonArray;
        if (arr != null)
            foreach (var m in arr)
            {
                string? id = m?["id"]?.GetValue<string>() ?? m?["name"]?.GetValue<string>() ?? m?["model"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(id)) list.Add(id);
            }
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }

    static string Trim(string s) => s.Length > 600 ? s[..600] + "…" : s;

    // ------------------------------------------------------------------ helpers

    static JsonNode? ExtractJson(string text)
    {
        int a = text.IndexOf('{'), b = text.LastIndexOf('}');
        if (a < 0 || b <= a) return null;
        try { return JsonNode.Parse(text[a..(b + 1)]); } catch { return null; }
    }

    static string Str(JsonObject o, string k)
    {
        var n = o[k];
        if (n == null) return "";
        return n is JsonValue v && v.TryGetValue<string>(out var str) ? str : n.ToJsonString();
    }
}

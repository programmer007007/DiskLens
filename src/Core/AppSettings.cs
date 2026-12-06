using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DiskLens;

/// <summary>One AI provider. Everything except Claude speaks the OpenAI-compatible /chat/completions protocol.</summary>
public sealed class ProviderConfig
{
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    public string? ApiKeyProtected { get; set; }   // DPAPI (CurrentUser), base64
    public bool NeedsKey { get; set; } = true;
    public List<string> Models { get; set; } = new();          // last list fetched from the provider
    public DateTime? ModelsFetchedUtc { get; set; }
}

public sealed class AppSettings
{
    public const string Claude = "Claude (Anthropic)";
    public const string Off = "Off";

    public string Provider { get; set; } = Claude;
    public string Effort { get; set; } = "medium";              // Claude only: low | medium | high
    public Dictionary<string, ProviderConfig> Providers { get; set; } = Defaults();
    public bool SendChildNames { get; set; } = true;
    public bool IncludeUsageFacts { get; set; } = true;
    public int MaxChildren { get; set; } = 40;
    public List<string> Recent { get; set; } = new();
    public string? CacheDir { get; set; }                       // null = next to the exe if writable, else %LOCALAPPDATA%
    public bool UseScanCache { get; set; } = true;               // reopen the last scan instantly
    public int CacheRefreshHours { get; set; } = 12;            // refresh a cached scan in the background when older (0 = never)

    public static Dictionary<string, ProviderConfig> Defaults() => new()
    {
        [Claude] = new() { BaseUrl = "https://api.anthropic.com", Model = "claude-opus-5-5" },
        ["OpenRouter"] = new() { BaseUrl = "https://openrouter.ai/api/v1", Model = "deepseek/deepseek-chat" },
        ["DeepSeek"] = new() { BaseUrl = "https://api.deepseek.com/v1", Model = "deepseek-chat" },
        ["OpenAI"] = new() { BaseUrl = "https://api.openai.com/v1", Model = "gpt-4o-mini" },
        ["Ollama (local)"] = new() { BaseUrl = "http://localhost:11434/v1", Model = "llama3.1", NeedsKey = false },
        ["LM Studio (local)"] = new() { BaseUrl = "http://localhost:1234/v1", Model = "local-model", NeedsKey = false },
        ["Custom (OpenAI-compatible)"] = new() { BaseUrl = "https://example.com/v1", Model = "model-name" },
    };

    public ProviderConfig Current => Providers.TryGetValue(Provider, out var p) ? p : Providers[Claude];
    public bool AiEnabled => Provider != Off;
    public string CurrentModelLabel => AiEnabled ? $"{Provider} · {Current.Model}" : "AI off";

    static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DiskLens");
    static string FilePath => Path.Combine(Dir, "settings.json");
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        AppSettings s = new();
        try
        {
            if (File.Exists(FilePath))
                s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new();
        }
        catch { }
        // make sure newly added providers appear for old settings files
        foreach (var (k, v) in Defaults()) s.Providers.TryAdd(k, v);
        if (s.Provider != Off && !s.Providers.ContainsKey(s.Provider)) s.Provider = Claude;
        return s;
    }

    public void Save()
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
    }

    static readonly byte[] Entropy = "DiskLens.v1"u8.ToArray();

    public static string? Unprotect(string? blob)
    {
        if (string.IsNullOrEmpty(blob)) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(blob), Entropy, DataProtectionScope.CurrentUser)); }
        catch { return null; }
    }

    public static string? Protect(string? key) =>
        string.IsNullOrWhiteSpace(key) ? null
            : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key.Trim()), Entropy, DataProtectionScope.CurrentUser));
}

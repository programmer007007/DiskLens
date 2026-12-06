using System.Diagnostics;
using Microsoft.Win32;

namespace DiskLens;

public sealed class UsageReport
{
    public readonly List<string> Evidence = new();
    public readonly List<string> Hints = new();
    public bool InUse;           // strong evidence (running exe / open handle / service)
    public string LastActivity = "";

    public string ToText()
    {
        var lines = new List<string> { $"Last change inside: {LastActivity}" };
        if (Evidence.Count == 0) lines.Add("No running process, open file, service, startup entry or installed program points here.");
        lines.AddRange(Evidence.Select(e => "• " + e));
        lines.AddRange(Hints.Select(h => "◦ " + h));
        return string.Join(Environment.NewLine, lines);
    }
}

/// <summary>
/// Answers "is some application actually using this?" from live system state:
/// running processes, Restart-Manager open-file locks, services, installed programs,
/// Run/startup entries and PATH. One snapshot can be reused for many folders.
/// </summary>
public sealed class UsageSnapshot
{
    readonly List<(int Pid, string Name, string Path)> _procs = new();
    readonly List<(string Name, string Publisher, string Location)> _installed = new();
    readonly List<(string Name, string Image)> _services = new();
    readonly List<(string Name, string Command)> _startup = new();
    readonly string[] _pathDirs;

    UsageSnapshot()
    {
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                var path = Native.ProcessImagePath(p.Id);
                if (path != null) _procs.Add((p.Id, p.ProcessName, path.ToLowerInvariant()));
            }
        }

        foreach (var (hive, sub) in new[]
                 {
                     (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
                     (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
                     (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
                 })
        {
            using var key = hive.OpenSubKey(sub);
            if (key == null) continue;
            foreach (var n in key.GetSubKeyNames())
            {
                using var k = key.OpenSubKey(n);
                var name = k?.GetValue("DisplayName") as string;
                if (string.IsNullOrEmpty(name)) continue;
                string loc = k!.GetValue("InstallLocation") as string ?? "";
                if (loc.Length == 0) loc = ExeDir(k.GetValue("DisplayIcon") as string) ?? ExeDir(k.GetValue("UninstallString") as string) ?? "";
                _installed.Add((name, k.GetValue("Publisher") as string ?? "", loc.Trim().Trim('"').TrimEnd('\\').ToLowerInvariant()));
            }
        }

        using (var svc = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services"))
        {
            if (svc != null)
                foreach (var n in svc.GetSubKeyNames())
                {
                    using var k = svc.OpenSubKey(n);
                    if (k?.GetValue("ImagePath") is string img)
                    {
                        img = Environment.ExpandEnvironmentVariables(img).Replace(@"\SystemRoot\", Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\", StringComparison.OrdinalIgnoreCase);
                        _services.Add((k.GetValue("DisplayName") as string ?? n, img.ToLowerInvariant()));
                    }
                }
        }

        foreach (var (hive, sub) in new[]
                 {
                     (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"),
                     (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"),
                     (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run"),
                 })
        {
            using var key = hive.OpenSubKey(sub);
            if (key == null) continue;
            foreach (var n in key.GetValueNames())
                if (key.GetValue(n) is string cmd) _startup.Add((n, Environment.ExpandEnvironmentVariables(cmd).ToLowerInvariant()));
        }

        _pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Trim().TrimEnd('\\').ToLowerInvariant()).ToArray();
    }

    static string? ExeDir(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        if (s.StartsWith('"')) { int q = s.IndexOf('"', 1); if (q > 0) s = s[1..q]; }
        int comma = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (comma > 0) s = s[..(comma + 4)];
        try { return Path.GetDirectoryName(s); } catch { return null; }
    }

    static UsageSnapshot? _cached;
    static DateTime _cachedAt;

    /// <summary>Snapshots are reused for 30 s – processes change, but not that fast.</summary>
    public static UsageSnapshot Get()
    {
        if (_cached == null || (DateTime.UtcNow - _cachedAt).TotalSeconds > 30)
        {
            _cached = new UsageSnapshot();
            _cachedAt = DateTime.UtcNow;
        }
        return _cached;
    }

    /// <param name="sampleFiles">Files to probe for open handles (Restart Manager). Pass null for a fast check.</param>
    public UsageReport Inspect(string path, bool isDir, long lastWrite, IReadOnlyList<string>? sampleFiles)
    {
        var r = new UsageReport { LastActivity = Fmt.Age(lastWrite) + (lastWrite > 0 ? $" ({Fmt.Date(lastWrite)})" : "") };
        string p = path.TrimEnd('\\').ToLowerInvariant();
        string prefix = isDir ? p + "\\" : p;
        bool Under(string s) => isDir ? s.StartsWith(prefix) || s == p : s == p;

        foreach (var proc in _procs.Where(x => Under(x.Path)).Take(15))
        { r.Evidence.Add($"Running process: {proc.Name}.exe (pid {proc.Pid}) is launched from here"); r.InUse = true; }

        foreach (var s in _services.Where(x => x.Image.Contains(prefix) || (!isDir && x.Image.Contains(p))).Take(10))
        { r.Evidence.Add($"Windows service '{s.Name}' runs from here"); r.InUse = true; }

        foreach (var s in _startup.Where(x => x.Command.Contains(isDir ? prefix : p)).Take(10))
        { r.Evidence.Add($"Startup entry '{s.Name}' launches a program from here"); r.InUse = true; }

        if (isDir)
        {
            foreach (var a in _installed.Where(x => x.Location.Length > 3 && (x.Location == p || x.Location.StartsWith(prefix))).Take(10))
                r.Evidence.Add($"Installed program '{a.Name}' ({a.Publisher}) is installed {(a.Location == p ? "in this folder" : "inside this folder")} – uninstall it via Settings > Apps instead of deleting");
            foreach (var a in _installed.Where(x => x.Location.Length > 3 && p.StartsWith(x.Location + "\\")).Take(5))
                r.Evidence.Add($"This folder is inside the install location of '{a.Name}'");

            string name = Path.GetFileName(p);
            if (name.Length >= 4 && !name.StartsWith('.'))
                foreach (var a in _installed.Where(x => x.Name.Contains(name, StringComparison.OrdinalIgnoreCase) || x.Publisher.Contains(name, StringComparison.OrdinalIgnoreCase)).Take(5))
                    r.Hints.Add($"Name matches installed program '{a.Name}' ({a.Publisher}) – folder probably belongs to it");

            if (_pathDirs.Any(d => d == p || d.StartsWith(prefix)))
            { r.Evidence.Add("A directory on your PATH is here – command-line tools are run from it"); r.InUse = true; }
        }

        if (sampleFiles is { Count: > 0 })
        {
            try
            {
                var lockers = Native.ProcessesLocking(sampleFiles);
                foreach (var l in lockers.Distinct().Take(10)) { r.Evidence.Add($"File currently open by: {l}"); r.InUse = true; }
            }
            catch { /* Restart Manager unavailable */ }
        }

        if (lastWrite > 0 && (DateTime.UtcNow - DateTime.FromFileTimeUtc(lastWrite)).TotalDays < 3)
            r.Hints.Add("Something wrote here in the last 3 days – it is being actively used");
        return r;
    }

    /// <summary>Pick the largest and the most recently written files of a subtree for the open-handle probe.</summary>
    public static List<string> SampleFiles(DirNode d, int max = 300)
    {
        var all = new List<(long size, long lw, DirNode dir, int idx)>();
        var stack = new Stack<DirNode>(); stack.Push(d);
        int visited = 0;
        while (stack.Count > 0 && visited < 200_000)
        {
            var n = stack.Pop();
            for (int i = 0; i < n.Files.Length; i++, visited++) all.Add((n.Files[i].Size, n.Files[i].LastWrite, n, i));
            foreach (var c in n.Dirs) stack.Push(c);
        }
        var pick = all.OrderByDescending(x => x.lw).Take(max / 2)
            .Concat(all.OrderByDescending(x => x.size).Take(max / 2))
            .Distinct().Select(x => x.dir.FilePath(x.idx)).ToList();
        return pick;
    }
}

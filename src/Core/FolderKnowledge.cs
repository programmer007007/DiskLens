namespace DiskLens;

public enum Safety { Unknown, Safe, Caution, Unsafe }

public sealed record KnownFolder(string What, string Owner, string Category, Safety Safety, string HowToClean);

/// <summary>
/// Offline knowledge of common space hogs, so the app gives an instant answer before (or without) AI.
/// Matching is on the lower-cased full path.
/// </summary>
public static class FolderKnowledge
{
    static readonly (Func<string, string, bool> Match, KnownFolder Info)[] Rules =
    [
        (N("node_modules"), new("npm/pnpm/yarn dependencies of a JavaScript project", "Node.js package manager", "build-output", Safety.Safe, "Delete; restore with 'npm install' in the project")),
        (N("__pycache__"), new("Compiled Python bytecode", "Python", "cache", Safety.Safe, "Delete; regenerated automatically")),
        (N(".venv", "venv"), new("Python virtual environment", "Python", "build-output", Safety.Caution, "Delete only if you can recreate it (pip install -r requirements.txt)")),
        (N(".gradle"), new("Gradle caches, wrapper distributions and daemon logs", "Gradle / Android Studio", "package-cache", Safety.Safe, "Delete caches\\ and wrapper\\dists\\; Gradle re-downloads what it needs")),
        (N(".m2"), new("Maven local repository (downloaded Java libraries)", "Maven", "package-cache", Safety.Safe, "Delete repository\\; re-downloaded on next build")),
        (N(".nuget"), new("NuGet global packages folder", ".NET / NuGet", "package-cache", Safety.Safe, "'dotnet nuget locals all --clear'")),
        (N(".cargo"), new("Rust cargo registry, git checkouts and installed binaries", "Rust / cargo", "package-cache", Safety.Caution, "Delete registry\\ and git\\ (keep bin\\ if you use cargo-installed tools)")),
        (N(".rustup"), new("Rust toolchains", "rustup", "app-install", Safety.Caution, "'rustup toolchain uninstall <old>' instead of deleting")),
        (N("target"), new("Possibly a Rust/Maven build output directory", "cargo / Maven", "build-output", Safety.Caution, "If it sits next to Cargo.toml/pom.xml: 'cargo clean' / 'mvn clean'")),
        (N(".pnpm-store"), new("pnpm content-addressable package store", "pnpm", "package-cache", Safety.Safe, "'pnpm store prune'")),
        (N(".bun"), new("Bun runtime install and package cache", "Bun", "package-cache", Safety.Caution, "Delete install\\cache\\ only")),
        (N(".android"), new("Android SDK user data incl. emulator AVD disk images", "Android Studio", "vm-image", Safety.Caution, "Delete unused emulators in Android Studio > Device Manager")),
        (N(".ollama"), new("Downloaded Ollama LLM models", "Ollama", "app-data", Safety.Caution, "'ollama rm <model>' for models you no longer use")),
        (N(".minikube"), new("Minikube VM images and cluster state", "minikube", "vm-image", Safety.Caution, "'minikube delete'")),
        (N(".vscode", ".cursor", ".windsurf", ".trae"), new("Editor extensions and settings", "VS Code family editor", "app-data", Safety.Caution, "Uninstall unused extensions inside the editor")),
        (N(".codex"), new("OpenAI Codex CLI sessions/logs", "Codex CLI", "app-data", Safety.Caution, "Delete old sessions\\ if not needed")),
        (N(".jdks"), new("JDKs downloaded by IntelliJ/Android Studio", "JetBrains IDE", "app-install", Safety.Caution, "Remove unused JDKs from the IDE's SDK settings")),
        (N(".cache"), new("Generic per-user cache (pip, huggingface, uv, etc.)", "various CLI tools", "cache", Safety.Caution, "Look inside; huggingface hub models can be large")),
        (N(".docker"), new("Docker CLI config/contexts", "Docker", "app-data", Safety.Caution, "Use 'docker system prune' for images instead")),
        (N(".vs"), new("Visual Studio solution cache (IntelliSense DB, etc.)", "Visual Studio", "cache", Safety.Safe, "Delete with the solution closed")),
        (N("obj", "bin"), new("Possibly .NET build output", "MSBuild", "build-output", Safety.Caution, "If next to a .csproj: 'dotnet clean' or delete")),
        (N("$recycle.bin"), new("Recycle Bin contents", "Windows", "temp", Safety.Caution, "Empty the Recycle Bin from Explorer")),
        (N("system volume information"), new("System Restore points / shadow copies", "Windows", "system", Safety.Unsafe, "Use 'System Protection' settings or Disk Cleanup")),
        (N("winsxs"), new("Windows component store", "Windows", "system", Safety.Unsafe, "'Dism /Online /Cleanup-Image /StartComponentCleanup'")),
        (N("installer"), new("Windows Installer cache (needed to repair/uninstall apps)", "Windows Installer", "system", Safety.Unsafe, "Never delete manually")),
        (N("softwaredistribution"), new("Windows Update download cache", "Windows Update", "cache", Safety.Caution, "Disk Cleanup > Windows Update Cleanup")),
        (P(@"\appdata\local\temp"), new("User temp folder", "Windows / apps", "temp", Safety.Safe, "Delete contents not in use (Disk Cleanup > Temporary files)")),
        (P(@"\windows\temp"), new("System temp folder", "Windows", "temp", Safety.Safe, "Disk Cleanup > Temporary files")),
        (P(@"\appdata\local\crashdumps"), new("Application crash dumps", "Windows Error Reporting", "logs", Safety.Safe, "Delete")),
        (P(@"\appdata\local\docker"), new("Docker Desktop WSL disk images", "Docker Desktop", "vm-image", Safety.Caution, "'docker system prune -a' then compact the VHDX")),
        (P(@"\appdata\local\packages"), new("Microsoft Store / UWP app data", "Store apps", "app-data", Safety.Unsafe, "Reset or uninstall the app in Settings > Apps")),
        (P(@"\appdata\local\google\chrome\user data"), new("Chrome profile (history, cache, extensions)", "Google Chrome", "app-data", Safety.Caution, "Clear cache in Chrome settings; don't delete the profile")),
        (P(@"\appdata\local\microsoft\edge\user data"), new("Edge profile", "Microsoft Edge", "app-data", Safety.Caution, "Clear browsing data in Edge")),
        (P(@"\appdata\local\pip\cache"), new("pip download/wheel cache", "pip", "package-cache", Safety.Safe, "'pip cache purge'")),
        (P(@"\appdata\local\npm-cache"), new("npm cache", "npm", "package-cache", Safety.Safe, "'npm cache clean --force'")),
        (P(@"\appdata\roaming\npm-cache"), new("npm cache", "npm", "package-cache", Safety.Safe, "'npm cache clean --force'")),
        (P(@"\appdata\local\yarn\cache"), new("Yarn cache", "Yarn", "package-cache", Safety.Safe, "'yarn cache clean'")),
        (P(@"\go\pkg\mod"), new("Go module cache", "Go", "package-cache", Safety.Safe, "'go clean -modcache'")),
        (P(@"\_bazel_"), new("Bazel output base / cache", "Bazel", "build-output", Safety.Safe, "'bazel clean --expunge' in the workspace")),
        (P(@"\appdata\local\nvidia\dxcache"), new("NVIDIA shader cache", "NVIDIA driver", "cache", Safety.Safe, "Delete; regenerated")),
        (P(@"\appdata\local\jetbrains"), new("JetBrains IDE caches and indexes", "JetBrains IDEs", "cache", Safety.Caution, "Delete folders of IDE versions you no longer use")),
        (P(@"\appdata\local\android\sdk"), new("Android SDK (platforms, system images, emulator)", "Android Studio", "app-install", Safety.Caution, "Remove unused system images via SDK Manager")),
        (P(@"\appdata\local\programs"), new("Per-user installed applications", "various apps", "app-install", Safety.Unsafe, "Uninstall via Settings > Apps")),
    ];

    static Func<string, string, bool> N(params string[] names) => (_, name) => names.Contains(name);
    static Func<string, string, bool> P(string fragment) => (path, _) => path.EndsWith(fragment) || path.Contains(fragment + "\\") || (fragment.EndsWith('_') && path.Contains(fragment));

    public static KnownFolder? Lookup(string fullPath)
    {
        string p = fullPath.ToLowerInvariant().TrimEnd('\\');
        string name = Path.GetFileName(p);
        foreach (var (match, info) in Rules)
            if (match(p, name)) return info;
        return null;
    }

    static readonly string[] Blocked =
    [
        Environment.GetFolderPath(Environment.SpecialFolder.Windows),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ?? "",
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)) ?? "",
        Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
        AppContext.BaseDirectory,
    ];

    /// <summary>Paths DiskLens refuses to delete at all, regardless of confirmation.</summary>
    public static bool IsProtected(string path, out string why)
    {
        why = "";
        string full;
        try { full = Path.GetFullPath(path).TrimEnd('\\'); } catch { why = "Invalid path."; return true; }
        string root = (Path.GetPathRoot(full) ?? "").TrimEnd('\\');
        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) { why = "This is a drive root."; return true; }
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
        if (full.StartsWith(win + "\\", StringComparison.OrdinalIgnoreCase) && !full.Contains(@"\Temp", StringComparison.OrdinalIgnoreCase))
        { why = "Items inside the Windows folder must be cleaned with Disk Cleanup / DISM, not deleted."; return true; }
        foreach (var b in Blocked)
            if (b.Length > 0 && string.Equals(full, b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            { why = "This is a Windows system or profile folder."; return true; }
        string name = Path.GetFileName(full).ToLowerInvariant();
        if (name is "pagefile.sys" or "hiberfil.sys" or "swapfile.sys" or "system volume information" or "$recycle.bin" or "bootmgr")
        { why = "Managed by Windows (use System settings / Disk Cleanup)."; return true; }
        return false;
    }
}

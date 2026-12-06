namespace DiskLens;

static class Program
{
    /// <summary>Lets the installer/uninstaller detect a running copy (Inno Setup AppMutex).</summary>
    static Mutex? _running;

    [STAThread]
    static void Main(string[] args)
    {
        _running = new Mutex(false, "DiskLens.Running.7F3A");
        if (args.Length >= 3 && args[0] == "--selftest") { SelfTest(args[1], args[2]); return; }
        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
            MessageBox.Show(e.Exception.Message, "DiskLens error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        Application.Run(new MainForm(args));
    }

    /// <summary>Headless check: DiskLens.exe --selftest &lt;path&gt; &lt;outDir&gt; – scans, renders, exports, no network.</summary>
    static void SelfTest(string path, string outDir)
    {
        Directory.CreateDirectory(outDir);
        var log = new List<string>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var p = new ScanProgress();
        var root = Scanner.Scan([path], p, CancellationToken.None);
        log.Add($"scan {path}: {p.Files:N0} files, {p.Dirs:N0} dirs, {Fmt.Size(root.Size)} in {sw.Elapsed.TotalSeconds:0.00}s, errors {p.Errors}");
        log.Add($"aggregate check: root.FileCount={root.FileCount:N0} (progress {p.Files:N0}), root.Size={root.Size:N0} (progress {p.Bytes:N0})");

        sw.Restart();
        var stats = Aggregator.ExtensionStats(root);
        var colors = new int[ExtRegistry.Count + 1];
        int k = 0;
        foreach (var s in stats) { if (s.Ext == 0) continue; if (k >= TreemapRenderer.Palette.Length) break; colors[s.Ext] = TreemapRenderer.Palette[k++]; }
        log.Add($"ext stats: {stats.Count} extensions in {sw.ElapsedMilliseconds} ms; top: " + string.Join(", ", stats.Take(5).Select(s => "." + ExtRegistry.Name(s.Ext) + " " + Fmt.Size(s.Bytes))));

        sw.Restart();
        var (bmp, hits) = new TreemapRenderer(colors).Render(root, 1600, 500, CancellationToken.None);
        log.Add($"treemap 1600x500: {hits.Count:N0} rects in {sw.ElapsedMilliseconds} ms");
        Exporter.Export(Path.Combine(outDir, "treemap.png"), ExportFormat.TreemapPng, root, 0, 0, false, bmp);

        foreach (var (fmt, name) in new[] { (ExportFormat.TextTree, "tree.txt"), (ExportFormat.CsvFolders, "folders.csv"), (ExportFormat.Json, "tree.json"), (ExportFormat.Html, "report.html"), (ExportFormat.Extensions, "ext.csv") })
        {
            sw.Restart();
            Exporter.Export(Path.Combine(outDir, name), fmt, root, 3, 0, true, null);
            log.Add($"export {name}: {new FileInfo(Path.Combine(outDir, name)).Length:N0} bytes in {sw.ElapsedMilliseconds} ms");
        }

        sw.Restart();
        var snap = AiService.ScanSnapshot(root, root.Dirs.FirstOrDefault(), -1, new AppSettings());
        File.WriteAllText(Path.Combine(outDir, "ai_snapshot.txt"), snap);
        log.Add($"AI chat snapshot: {snap.Length:N0} chars in {sw.ElapsedMilliseconds} ms");

        sw.Restart();
        var u = UsageSnapshot.Get();
        var first = root.Dirs.FirstOrDefault();
        if (first != null)
        {
            var rep = u.Inspect(first.FullPath, true, first.LastWrite, UsageSnapshot.SampleFiles(first));
            log.Add($"usage check {first.FullPath} in {sw.ElapsedMilliseconds} ms: inUse={rep.InUse}\n{rep.ToText()}");
        }
        log.Add("protected C:\\Windows: " + FolderKnowledge.IsProtected(@"C:\Windows", out _) + ", C:\\: " + FolderKnowledge.IsProtected(@"C:\", out _) +
                ", node_modules hint: " + FolderKnowledge.Lookup(@"E:\x\node_modules")?.What);
        // scan cache round trip
        sw.Restart();
        ScanCache.Save(root, [path]);
        var cacheFile = ScanCache.FileFor([path]);
        log.Add($"cache save: {new FileInfo(cacheFile).Length / 1048576.0:0.0} MB in {sw.Elapsed.TotalSeconds:0.00}s -> {cacheFile}");
        sw.Restart();
        var loaded = ScanCache.Load(cacheFile)!;
        log.Add($"cache load: {sw.Elapsed.TotalSeconds:0.00}s; files {loaded.FileCount:N0} vs {root.FileCount:N0}, dirs {loaded.DirCount:N0} vs {root.DirCount:N0}, bytes match={loaded.Size == root.Size}, " +
                $"first child {loaded.Dirs.FirstOrDefault()?.FullPath} = {root.Dirs.FirstOrDefault()?.FullPath}, ext stats match={Aggregator.ExtensionStats(loaded).Count == stats.Count}");
        log.Add("ScanCache.Last(): " + ScanCache.Last()?.Roots.FirstOrDefault());

        // model discovery (OpenRouter list is public; Ollama is local)
        var defaults = AppSettings.Defaults();
        foreach (var prov in new[] { "OpenRouter", "Ollama (local)" })
        {
            try
            {
                var models = AiService.ListModelsAsync(prov, defaults[prov], null, CancellationToken.None).GetAwaiter().GetResult();
                log.Add($"{prov}: {models.Count} models, e.g. {string.Join(", ", models.Take(4))}");
            }
            catch (Exception ex) { log.Add($"{prov}: {ex.Message}"); }
        }
        File.WriteAllLines(Path.Combine(outDir, "selftest.log"), log);
    }
}

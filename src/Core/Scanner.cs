using System.Collections.Concurrent;

namespace DiskLens;

public sealed class ScanProgress
{
    public long Files, Dirs, Bytes, Errors;
    public volatile string Current = "";
}

/// <summary>
/// Multi-threaded directory scanner. Each worker pops a directory, enumerates it with
/// FindFirstFileEx(FindExInfoBasic, LARGE_FETCH) – the fastest documented Win32 enumeration –
/// and pushes the subdirectories back onto a shared LIFO stack (depth-first keeps the disk cache warm).
/// Junctions/symlinks are recorded but never followed, so nothing is counted twice.
/// </summary>
public static unsafe class Scanner
{
    public static DirNode Scan(IReadOnlyList<string> roots, ScanProgress progress, CancellationToken ct)
    {
        DirNode top;
        var work = new List<(DirNode, string)>();
        if (roots.Count == 1)
        {
            top = new DirNode(Normalize(roots[0]), null) { Flags = NodeFlags.ScanRoot };
            work.Add((top, top.Name));
        }
        else
        {
            top = new DirNode("This PC", null) { Flags = NodeFlags.Virtual };
            var kids = new DirNode[roots.Count];
            for (int i = 0; i < roots.Count; i++)
            {
                kids[i] = new DirNode(Normalize(roots[i]), top) { Flags = NodeFlags.ScanRoot };
                work.Add((kids[i], kids[i].Name));
            }
            top.Dirs = kids;
        }

        Run(work, progress, ct);
        ct.ThrowIfCancellationRequested();
        Aggregator.AggregateAll(top);
        return top;
    }

    public static string Normalize(string p)
    {
        p = p.Trim().Trim('"');
        if (p.Length == 2 && p[1] == ':') p += "\\";
        if (p.Length > 3) p = p.TrimEnd('\\');
        return p;
    }

    static void Run(List<(DirNode, string)> roots, ScanProgress progress, CancellationToken ct)
    {
        var stack = new ConcurrentStack<(DirNode node, string path)>(roots);
        long pending = roots.Count;
        using var done = new ManualResetEventSlim(false);
        using var available = new SemaphoreSlim(roots.Count);
        int threads = Math.Clamp(Environment.ProcessorCount * 2, 4, 48);

        void Worker()
        {
            var files = new List<FileEntry>(256);
            var dirs = new List<DirNode>(64);
            var paths = new List<(DirNode, string)>(64);
            try
            {
                while (true)
                {
                    available.Wait(ct);
                    if (done.IsSet) { available.Release(); return; }
                    if (!stack.TryPop(out var item)) continue;

                    EnumerateDir(item.node, item.path, files, dirs, paths, progress);

                    if (paths.Count > 0)
                    {
                        Interlocked.Add(ref pending, paths.Count);
                        stack.PushRange(paths.ToArray());
                        available.Release(paths.Count);
                    }
                    if (Interlocked.Decrement(ref pending) == 0)
                    {
                        done.Set();
                        available.Release(threads); // wake everyone so they exit
                        return;
                    }
                }
            }
            catch (OperationCanceledException) { }
        }

        var ts = new Thread[threads];
        for (int i = 0; i < threads; i++)
        {
            ts[i] = new Thread(Worker, 256 * 1024) { IsBackground = true, Name = "scan" + i, Priority = ThreadPriority.BelowNormal };
            ts[i].Start();
        }
        foreach (var t in ts) t.Join();
    }

    static void EnumerateDir(DirNode node, string path, List<FileEntry> files, List<DirNode> dirs,
        List<(DirNode, string)> paths, ScanProgress progress)
    {
        files.Clear(); dirs.Clear(); paths.Clear();
        progress.Current = path;
        string pattern = PathUtil.ToLong(PathUtil.Join(path, "*"));
        Native.WIN32_FIND_DATAW fd;
        IntPtr h;
        fixed (char* p = pattern)
            h = Native.FindFirstFileExW(p, Native.FindExInfoBasic, &fd, Native.FindExSearchNameMatch, IntPtr.Zero, Native.FIND_FIRST_EX_LARGE_FETCH);
        if (h == Native.INVALID_HANDLE_VALUE)
        {
            node.Flags |= NodeFlags.Denied;
            Interlocked.Increment(ref progress.Errors);
            return;
        }

        long bytes = 0, newest = 0;
        try
        {
            do
            {
                char* n = fd.cFileName;
                if (n[0] == '.' && (n[1] == '\0' || (n[1] == '.' && n[2] == '\0'))) continue;
                uint attr = fd.dwFileAttributes;
                string name = new string(n);
                if ((attr & Native.FILE_ATTRIBUTE_DIRECTORY) != 0)
                {
                    var child = new DirNode(name, node) { Attributes = attr, OwnLastWrite = fd.ftLastWriteTime };
                    if ((attr & Native.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                        child.Flags |= NodeFlags.Reparse;
                    else
                        paths.Add((child, PathUtil.Join(path, name)));
                    dirs.Add(child);
                }
                else
                {
                    long size = ((long)fd.nFileSizeHigh << 32) | fd.nFileSizeLow;
                    files.Add(new FileEntry
                    {
                        Name = name, Size = size, LastWrite = fd.ftLastWriteTime,
                        Attributes = attr, Ext = ExtRegistry.Get(name.AsSpan()),
                    });
                    bytes += size;
                    if (fd.ftLastWriteTime > newest) newest = fd.ftLastWriteTime;
                }
            } while (Native.FindNextFileW(h, &fd) != 0);
        }
        finally { Native.FindClose(h); }

        node.Files = files.Count == 0 ? [] : files.ToArray();
        node.Dirs = dirs.Count == 0 ? [] : dirs.ToArray();
        Interlocked.Add(ref progress.Files, files.Count);
        Interlocked.Add(ref progress.Dirs, dirs.Count);
        Interlocked.Add(ref progress.Bytes, bytes);
    }
}

/// <summary>Post-order size/count roll-up plus size-descending sort (done once, in parallel).</summary>
public static class Aggregator
{
    static readonly Comparison<FileEntry> FileBySize = (a, b) => b.Size.CompareTo(a.Size);
    static readonly Comparison<DirNode> DirBySize = (a, b) => b.Size.CompareTo(a.Size);

    public static void AggregateAll(DirNode top)
    {
        // Parallelise over the first two levels, then finish the top sequentially.
        var firstLevel = top.Dirs;
        var second = firstLevel.SelectMany(d => d.Dirs).ToArray();
        Parallel.ForEach(second, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, d => Aggregate(d));
        foreach (var d in firstLevel) Shallow(d);
        Shallow(top);
    }

    public static void Aggregate(DirNode d)
    {
        foreach (var c in d.Dirs) Aggregate(c);
        Shallow(d);
    }

    /// <summary>Recompute this node from its (already aggregated) children.</summary>
    public static void Shallow(DirNode d)
    {
        long size = 0, files = d.Files.Length, dirs = d.Dirs.Length, newest = d.OwnLastWrite;
        foreach (ref readonly var f in d.Files.AsSpan())
        {
            size += f.Size;
            if (f.LastWrite > newest) newest = f.LastWrite;
        }
        foreach (var c in d.Dirs)
        {
            size += c.Size; files += c.FileCount; dirs += c.DirCount;
            if (c.LastWrite > newest) newest = c.LastWrite;
        }
        d.Size = size; d.FileCount = files; d.DirCount = dirs; d.LastWrite = newest;
        if (d.Files.Length > 1) Array.Sort(d.Files, FileBySize);
        if (d.Dirs.Length > 1) Array.Sort(d.Dirs, DirBySize);
    }

    /// <summary>After a delete / rescan, walk up and fix every ancestor.</summary>
    public static void RecomputeAncestors(DirNode? d)
    {
        for (; d != null; d = d.Parent) Shallow(d);
    }

    public static List<ExtStat> ExtensionStats(DirNode top)
    {
        int n = ExtRegistry.Count + 1;
        var bytes = new long[n]; var count = new long[n];
        var stack = new Stack<DirNode>();
        stack.Push(top);
        while (stack.Count > 0)
        {
            var d = stack.Pop();
            foreach (ref readonly var f in d.Files.AsSpan())
            {
                if (f.Ext < n) { bytes[f.Ext] += f.Size; count[f.Ext]++; }
            }
            foreach (var c in d.Dirs) stack.Push(c);
        }
        var list = new List<ExtStat>();
        for (int i = 0; i < n; i++)
            if (count[i] > 0) list.Add(new ExtStat { Ext = i, Bytes = bytes[i], Files = count[i] });
        list.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
        return list;
    }
}

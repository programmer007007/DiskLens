using System.Collections.Concurrent;
using System.Text;

namespace DiskLens;

/// <summary>A file inside a directory. Struct + array per directory keeps 8M+ files cheap on memory.</summary>
public struct FileEntry
{
    public string Name;
    public long Size;
    public long LastWrite;   // FILETIME (UTC ticks since 1601)
    public int Ext;          // index into ExtRegistry
    public uint Attributes;
}

[Flags]
public enum NodeFlags : byte
{
    None = 0,
    Reparse = 1,      // junction / symlink - not followed (avoids double counting)
    Denied = 2,       // could not be enumerated
    Virtual = 4,      // synthetic "This PC" root holding several drives
    ScanRoot = 8,     // Name holds the full path
}

public sealed class DirNode
{
    public string Name;
    public DirNode? Parent;
    public DirNode[] Dirs = [];
    public FileEntry[] Files = [];
    public long Size;        // subtree bytes
    public long FileCount;   // subtree files
    public long DirCount;    // subtree directories
    public long LastWrite;   // newest FILETIME in subtree
    public long OwnLastWrite;
    public uint Attributes;
    public NodeFlags Flags;
    public bool Expanded;    // UI state

    public DirNode(string name, DirNode? parent) { Name = name; Parent = parent; }

    public bool IsVirtual => (Flags & NodeFlags.Virtual) != 0;
    public bool IsScanRoot => (Flags & NodeFlags.ScanRoot) != 0;
    public long Items => FileCount + DirCount;
    public bool HasChildren => Dirs.Length > 0 || Files.Length > 0;

    public string FullPath
    {
        get
        {
            if (IsVirtual) return Name;
            if (IsScanRoot || Parent == null || Parent.IsVirtual) return Name;
            var parts = new List<string>(16);
            DirNode? n = this;
            while (n != null && !n.IsScanRoot && n.Parent != null && !n.Parent.IsVirtual) { parts.Add(n.Name); n = n.Parent; }
            var sb = new StringBuilder(n!.Name.TrimEnd('\\'));
            for (int i = parts.Count - 1; i >= 0; i--) sb.Append('\\').Append(parts[i]);
            return sb.ToString();
        }
    }

    public string FilePath(int fileIndex) => PathUtil.Join(FullPath, Files[fileIndex].Name);

    public string DisplayName => IsScanRoot ? Name : Name;

    public int Depth { get { int d = 0; for (var p = Parent; p != null && !p.IsVirtual; p = p.Parent) d++; return d; } }
}

public static class PathUtil
{
    public static string Join(string dir, string name) => dir.EndsWith('\\') ? dir + name : dir + "\\" + name;

    /// <summary>Long-path form for Win32 APIs (\\?\C:\... or \\?\UNC\server\share).</summary>
    public static string ToLong(string path)
    {
        if (path.StartsWith(@"\\?\")) return path;
        if (path.StartsWith(@"\\")) return @"\\?\UNC\" + path[2..];
        return @"\\?\" + path;
    }
}

/// <summary>Interned, case-insensitive extension table shared by all scan threads (zero allocations on hits).</summary>
public static class ExtRegistry
{
    static readonly ConcurrentDictionary<string, int> Map = new(StringComparer.OrdinalIgnoreCase);
    static readonly ConcurrentDictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> Lookup;
    static readonly List<string> Names = new() { "" };
    static readonly object Gate = new();

    static ExtRegistry()
    {
        Map[""] = 0;
        Lookup = Map.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    public static int Count { get { lock (Gate) return Names.Count; } }
    public static string Name(int i) { lock (Gate) return i >= 0 && i < Names.Count ? Names[i] : ""; }

    /// <summary>Id for an already-isolated extension name (used when loading the scan cache).</summary>
    public static int Intern(string ext)
    {
        if (ext.Length == 0) return 0;
        if (Lookup.TryGetValue(ext.AsSpan(), out int id)) return id;
        lock (Gate)
        {
            if (Lookup.TryGetValue(ext.AsSpan(), out id)) return id;
            id = Names.Count;
            string s = ext.ToLowerInvariant();
            Names.Add(s);
            Map[s] = id;
            return id;
        }
    }

    public static int Get(ReadOnlySpan<char> fileName)
    {
        int dot = fileName.LastIndexOf('.');
        if (dot <= 0 || dot == fileName.Length - 1) return 0;
        var ext = fileName[(dot + 1)..];
        if (ext.Length > 16 || ext.Contains(' ')) return 0;
        if (Lookup.TryGetValue(ext, out int id)) return id;
        lock (Gate)
        {
            if (Lookup.TryGetValue(ext, out id)) return id;
            id = Names.Count;
            string s = ext.ToString().ToLowerInvariant();
            Names.Add(s);
            Map[s] = id;
            return id;
        }
    }
}

public sealed class ExtStat
{
    public int Ext;
    public long Bytes;
    public long Files;
    public int Color;   // ARGB; 0 = default gray
}

public static class Fmt
{
    public static string Size(long b)
    {
        if (b < 1024) return b + " B";
        double v = b; string[] u = ["KB", "MB", "GB", "TB", "PB"]; int i = -1;
        do { v /= 1024; i++; } while (v >= 1024 && i < u.Length - 1);
        return v.ToString(v >= 100 ? "0.0" : v >= 10 ? "0.0" : "0.00") + " " + u[i];
    }

    public static string Num(long n) => n.ToString("N0");

    public static string Date(long fileTime)
    {
        if (fileTime <= 0) return "";
        try { return DateTime.FromFileTimeUtc(fileTime).ToLocalTime().ToString("yyyy-MM-dd HH:mm"); }
        catch { return ""; }
    }

    public static string Attr(uint a)
    {
        var sb = new StringBuilder(5);
        if ((a & 0x1) != 0) sb.Append('R');
        if ((a & 0x2) != 0) sb.Append('H');
        if ((a & 0x4) != 0) sb.Append('S');
        if ((a & 0x20) != 0) sb.Append('A');
        if ((a & 0x800) != 0) sb.Append('C');
        if ((a & 0x400) != 0) sb.Append('L');
        if ((a & 0x400000) != 0 || (a & 0x1000) != 0) sb.Append('O'); // cloud / offline placeholder
        return sb.ToString();
    }

    public static string Age(long fileTime)
    {
        if (fileTime <= 0) return "unknown";
        var days = (DateTime.UtcNow - DateTime.FromFileTimeUtc(fileTime)).TotalDays;
        if (days < 1) return "today";
        if (days < 60) return $"{(int)days} days ago";
        if (days < 730) return $"{(int)(days / 30)} months ago";
        return $"{days / 365:0.#} years ago";
    }
}

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace DiskLens;

/// <summary>
/// Persists a finished scan so reopening DiskLens shows it instantly instead of rescanning.
///
/// Format (v2): header + extension-name table + the tree as one pre-order stream cut into 8 MB
/// Brotli chunks that are compressed/decompressed in parallel, so save and load take a fraction of the scan time.
/// Aggregates (sizes/counts) are not stored – they are recomputed on load, so the file can't go out of sync with itself.
/// </summary>
public static class ScanCache
{
    const uint Magic = 0x31434C44; // "DLC1"
    const int Version = 2;

    public sealed record Info(string File, DateTime SavedUtc, List<string> Roots, long Bytes, long Files);

    /// <summary>Cache lives next to the exe when that folder is writable (keeps C: free), else in %LOCALAPPDATA%.</summary>
    public static string Dir
    {
        get
        {
            if (_dir != null) return _dir;
            if (!string.IsNullOrWhiteSpace(CustomDir))
            {
                try { return _dir = Directory.CreateDirectory(CustomDir).FullName; } catch { /* fall through */ }
            }
            string local = Path.Combine(AppContext.BaseDirectory, "cache");
            try
            {
                Directory.CreateDirectory(local);
                string probe = Path.Combine(local, ".probe");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                return _dir = local;
            }
            catch
            {
                return _dir = Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiskLens", "cache")).FullName;
            }
        }
    }
    static string? _dir;

    /// <summary>User-chosen cache folder (Options); set before first use, or call Reset after changing.</summary>
    public static string? CustomDir;
    public static void Reset() => _dir = null;

    public static string KeyFor(IEnumerable<string> roots)
    {
        var norm = string.Join("|", roots.Select(r => Scanner.Normalize(r).ToLowerInvariant()).OrderBy(x => x));
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(norm)))[..16];
    }

    public static string FileFor(IEnumerable<string> roots) => Path.Combine(Dir, KeyFor(roots) + ".dlc");

    // ------------------------------------------------------------------ save

    public static void Save(DirNode top, IReadOnlyList<string> roots)
    {
        string file = FileFor(roots);
        string tmp = file + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
        {
            using (var hw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: true))
            {
                hw.Write(Magic); hw.Write(Version);
                hw.Write(DateTime.UtcNow.ToBinary());
                hw.Write(top.Size); hw.Write(top.FileCount);
                hw.Write(roots.Count); foreach (var r in roots) hw.Write(r);
                int extCount = ExtRegistry.Count;
                hw.Write(extCount);
                for (int i = 0; i < extCount; i++) hw.Write(ExtRegistry.Name(i));
            }
            // Tree body: one sequential pre-order stream, cut into 8 MB chunks compressed in parallel.
            using (var chunks = new ChunkWriter(fs))
            using (var w = new BinaryWriter(chunks, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(top.IsVirtual);
                var scanRoots = top.IsVirtual ? top.Dirs : [top];
                w.Write(scanRoots.Length);
                foreach (var sr in scanRoots) WriteTree(w, sr);
                w.Flush();
            }
        }
        File.Move(tmp, file, true);
        File.WriteAllText(Path.Combine(Dir, "last.txt"), string.Join("\n", roots));
    }

    static void WriteTree(BinaryWriter w, DirNode d)
    {
        w.Write(d.Name);
        w.Write(d.Attributes);
        w.Write((byte)(d.Flags & ~NodeFlags.Virtual));
        w.Write(d.OwnLastWrite);
        w.Write7BitEncodedInt(d.Files.Length);
        foreach (ref readonly var f in d.Files.AsSpan())
        {
            w.Write(f.Name); w.Write7BitEncodedInt64(f.Size); w.Write(f.LastWrite); w.Write(f.Attributes); w.Write7BitEncodedInt(f.Ext);
        }
        w.Write7BitEncodedInt(d.Dirs.Length);
        foreach (var c in d.Dirs) WriteTree(w, c);
    }

    // ------------------------------------------------------------------ load

    public static Info? Peek(string file)
    {
        try
        {
            using var fs = File.OpenRead(file);
            using var r = new BinaryReader(fs, Encoding.UTF8);
            if (r.ReadUInt32() != Magic || r.ReadInt32() != Version) return null;
            var saved = DateTime.FromBinary(r.ReadInt64());
            long bytes = r.ReadInt64(), files = r.ReadInt64();
            int n = r.ReadInt32();
            var roots = new List<string>();
            for (int i = 0; i < n; i++) roots.Add(r.ReadString());
            return new Info(file, saved, roots, bytes, files);
        }
        catch { return null; }
    }

    /// <summary>The most recently saved scan, if any.</summary>
    public static Info? Last()
    {
        try
        {
            string lastTxt = Path.Combine(Dir, "last.txt");
            if (!File.Exists(lastTxt)) return null;
            var roots = File.ReadAllText(lastTxt).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var f = FileFor(roots);
            return File.Exists(f) ? Peek(f) : null;
        }
        catch { return null; }
    }

    public static DirNode? Load(string file)
    {
        using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        int[] extMap;
        using (var r = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true))
        {
            if (r.ReadUInt32() != Magic || r.ReadInt32() != Version) return null;
            r.ReadInt64(); r.ReadInt64(); r.ReadInt64();
            int n = r.ReadInt32();
            for (int i = 0; i < n; i++) r.ReadString();
            int extCount = r.ReadInt32();
            extMap = new int[extCount];
            for (int i = 0; i < extCount; i++) extMap[i] = ExtRegistry.Intern(r.ReadString());
        }

        DirNode top;
        using (var chunks = new ChunkReader(fs))
        using (var r = new BinaryReader(new BufferedStream(chunks, 1 << 16), Encoding.UTF8))
        {
            bool isVirtual = r.ReadBoolean();
            int rootCount = r.ReadInt32();
            var roots = new DirNode[rootCount];
            top = isVirtual ? new DirNode("This PC", null) { Flags = NodeFlags.Virtual } : null!;
            for (int i = 0; i < rootCount; i++) roots[i] = ReadTree(r, isVirtual ? top : null, extMap);
            if (isVirtual) top.Dirs = roots; else top = roots[0];
        }
        Aggregator.AggregateAll(top);
        return top;
    }

    static DirNode ReadTree(BinaryReader r, DirNode? parent, int[] extMap)
    {
        var d = new DirNode(r.ReadString(), parent)
        {
            Attributes = r.ReadUInt32(),
            Flags = (NodeFlags)r.ReadByte(),
            OwnLastWrite = r.ReadInt64(),
        };
        int fc = r.Read7BitEncodedInt();
        if (fc > 0)
        {
            var files = new FileEntry[fc];
            for (int i = 0; i < fc; i++)
            {
                files[i].Name = r.ReadString();
                files[i].Size = r.Read7BitEncodedInt64();
                files[i].LastWrite = r.ReadInt64();
                files[i].Attributes = r.ReadUInt32();
                int e = r.Read7BitEncodedInt();
                files[i].Ext = e < extMap.Length ? extMap[e] : 0;
            }
            d.Files = files;
        }
        int dc = r.Read7BitEncodedInt();
        if (dc > 0)
        {
            var dirs = new DirNode[dc];
            for (int i = 0; i < dc; i++) dirs[i] = ReadTree(r, d, extMap);
            d.Dirs = dirs;
        }
        return d;
    }

    // ------------------------------------------------------------------ parallel chunked Brotli

    const int ChunkSize = 8 << 20;

    /// <summary>Buffers writes into 8 MB chunks and Brotli-compresses them on the thread pool, writing results in order.</summary>
    sealed class ChunkWriter(Stream output) : Stream
    {
        byte[] _buf = new byte[ChunkSize];
        int _pos;
        readonly Queue<Task<(byte[] data, int len, int raw)>> _pending = new();
        readonly int _max = Math.Max(2, Environment.ProcessorCount);
        readonly byte[] _hdr = new byte[8];

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> src)
        {
            while (src.Length > 0)
            {
                int n = Math.Min(src.Length, ChunkSize - _pos);
                src[..n].CopyTo(_buf.AsSpan(_pos));
                _pos += n; src = src[n..];
                if (_pos == ChunkSize) Cut();
            }
        }

        void Cut()
        {
            var b = _buf; int n = _pos;
            _pending.Enqueue(Task.Run(() =>
            {
                var dst = new byte[BrotliEncoder.GetMaxCompressedLength(n)];
                if (!BrotliEncoder.TryCompress(b.AsSpan(0, n), dst, out int written, 4, 22)) throw new IOException("compression failed");
                return (dst, written, n);
            }));
            _buf = new byte[ChunkSize]; _pos = 0;
            Drain(false);
        }

        void Drain(bool all)
        {
            while (_pending.Count > 0 && (all || _pending.Count > _max || _pending.Peek().IsCompleted))
            {
                var (data, len, raw) = _pending.Dequeue().Result;
                BitConverter.TryWriteBytes(_hdr, raw); BitConverter.TryWriteBytes(_hdr.AsSpan(4), len);
                output.Write(_hdr); output.Write(data, 0, len);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_pos > 0) Cut();
                Drain(true);
                output.Write(new byte[8]); // raw=0 terminator
            }
            base.Dispose(disposing);
        }

        public override void Flush() { }
        public override bool CanRead => false; public override bool CanSeek => false; public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] b, int o, int c) => throw new NotSupportedException();
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
    }

    /// <summary>Reads the chunk list and decompresses ahead in parallel while the parser consumes sequentially.</summary>
    sealed class ChunkReader : Stream
    {
        readonly List<(byte[] comp, int raw)> _chunks = new();
        readonly Task<byte[]>?[] _tasks;
        readonly int _window = Math.Max(2, Environment.ProcessorCount);
        int _index = -1;
        byte[] _cur = [];
        int _pos;

        public ChunkReader(Stream input)
        {
            var hdr = new byte[8];
            while (true)
            {
                input.ReadExactly(hdr);
                int raw = BitConverter.ToInt32(hdr, 0), len = BitConverter.ToInt32(hdr, 4);
                if (raw == 0) break;
                var comp = new byte[len];
                input.ReadExactly(comp);
                _chunks.Add((comp, raw));
            }
            _tasks = new Task<byte[]>?[_chunks.Count];
            for (int i = 0; i < Math.Min(_window, _chunks.Count); i++) Start(i);
        }

        void Start(int i)
        {
            if (i >= _chunks.Count || _tasks[i] != null) return;
            var (comp, raw) = _chunks[i];
            _tasks[i] = Task.Run(() =>
            {
                var dst = new byte[raw];
                if (!BrotliDecoder.TryDecompress(comp, dst, out int w) || w != raw) throw new InvalidDataException("corrupt cache chunk");
                return dst;
            });
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> dst)
        {
            while (_pos >= _cur.Length)
            {
                if (_index >= 0) { _tasks[_index] = null; _chunks[_index] = (Array.Empty<byte>(), 0); } // release memory
                _index++;
                if (_index >= _chunks.Count) return 0;
                Start(_index + _window - 1);
                _cur = _tasks[_index]!.Result;
                _pos = 0;
            }
            int n = Math.Min(dst.Length, _cur.Length - _pos);
            _cur.AsSpan(_pos, n).CopyTo(dst);
            _pos += n;
            return n;
        }

        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }

    public static void DeleteAll()
    {
        foreach (var f in Directory.EnumerateFiles(Dir)) try { File.Delete(f); } catch { }
    }
}

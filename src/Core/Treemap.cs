using System.Buffers;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace DiskLens;

public struct MapHit
{
    public float X, Y, W, H;
    public DirNode Dir;
    public int File;   // -1 = the directory itself
    public int Ext;
    public bool Contains(float px, float py) => px >= X && py >= Y && px < X + W && py < Y + H;
}

/// <summary>
/// Squarified treemap with van Wijk cushion shading, rendered straight into an int[] pixel buffer.
/// Work is bounded by the pixel count: items smaller than half a pixel are merged into one "rest" block,
/// so even a 8M-file drive renders in well under a second.
/// </summary>
public sealed class TreemapRenderer
{
    const double Height = 0.38, Scale = 0.91, Ambient = 0.15, Diffuse = 0.85, Bright = 1.25;
    static readonly double Lx, Ly, Lz;
    static TreemapRenderer()
    {
        double len = Math.Sqrt(1 + 1 + 100);
        Lx = -1 / len; Ly = -1 / len; Lz = 10 / len;
    }

    int[] _px = [];
    int _w, _h;
    readonly int[] _extColor;
    readonly List<MapHit> _hits = new(4096);
    CancellationToken _ct;
    int _counter;

    public TreemapRenderer(int[] extColorByIndex) { _extColor = extColorByIndex; }

    public (Bitmap bmp, List<MapHit> hits) Render(DirNode root, int w, int h, CancellationToken ct)
    {
        _w = Math.Max(1, w); _h = Math.Max(1, h); _ct = ct;
        _px = new int[_w * _h];
        Array.Fill(_px, unchecked((int)0xFF202020));
        var s = new double[4];
        if (root.Size > 0) RenderDir(root, 0, 0, _w, _h, s, Height, true);

        var bmp = new Bitmap(_w, _h, PixelFormat.Format32bppRgb);
        var data = bmp.LockBits(new Rectangle(0, 0, _w, _h), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        for (int y = 0; y < _h; y++)
            Marshal.Copy(_px, y * _w, data.Scan0 + y * data.Stride, _w);
        bmp.UnlockBits(data);
        return (bmp, _hits);
    }

    struct Item { public long Size; public int Kind; public int Index; } // Kind 0=dir,1=file,2=rest

    void RenderDir(DirNode d, double x, double y, double w, double h, double[] surface, double height, bool isRoot)
    {
        if ((++_counter & 1023) == 0) _ct.ThrowIfCancellationRequested();
        if (!isRoot) AddRidge(x, y, w, h, surface, height);
        _hits.Add(new MapHit { X = (float)x, Y = (float)y, W = (float)w, H = (float)h, Dir = d, File = -1, Ext = -1 });

        if (w < 3 && h < 3 || !d.HasChildren || d.Size <= 0)
        {
            Cushion(x, y, w, h, surface, 0xFF8C8C8C);
            return;
        }

        // Merge dirs and files (each already sorted by size desc) into one desc list, dropping sub-pixel tails.
        double area = w * h, scale = area / d.Size, minSize = 0.5 / scale;
        int max = d.Dirs.Length + d.Files.Length + 1;
        var items = ArrayPool<Item>.Shared.Rent(Math.Min(max, (int)Math.Min(int.MaxValue / 2, area * 2 + 2)));
        int n = 0, di = 0, fi = 0; long rest = 0;
        while (di < d.Dirs.Length || fi < d.Files.Length)
        {
            bool takeDir = fi >= d.Files.Length || (di < d.Dirs.Length && d.Dirs[di].Size >= d.Files[fi].Size);
            long sz = takeDir ? d.Dirs[di].Size : d.Files[fi].Size;
            if (sz < minSize || n >= items.Length - 1)
            {
                // everything after this is smaller: sum it up as one block
                for (; di < d.Dirs.Length; di++) rest += d.Dirs[di].Size;
                for (; fi < d.Files.Length; fi++) rest += d.Files[fi].Size;
                break;
            }
            items[n++] = takeDir ? new Item { Size = sz, Kind = 0, Index = di++ } : new Item { Size = sz, Kind = 1, Index = fi++ };
        }
        if (rest > 0) items[n++] = new Item { Size = rest, Kind = 2 };

        try { Squarify(d, items, n, x, y, w, h, surface, height); }
        finally { ArrayPool<Item>.Shared.Return(items); }
    }

    void Squarify(DirNode d, Item[] items, int n, double x, double y, double w, double h, double[] surface, double height)
    {
        double remaining = 0;
        for (int i = 0; i < n; i++) remaining += items[i].Size;
        int start = 0;
        double childHeight = height * Scale;
        while (start < n && w > 0.01 && h > 0.01 && remaining > 0)
        {
            double scale = w * h / remaining;
            bool vertical = w >= h;            // lay the row as a column on the left
            double side = vertical ? h : w;
            double rowSum = 0, worst = double.MaxValue;
            double maxA = items[start].Size * scale;
            int end = start;
            while (end < n)
            {
                double a = items[end].Size * scale;
                double sum = rowSum + a;
                double s2 = side * side, sum2 = sum * sum;
                double newWorst = Math.Max(s2 * maxA / sum2, sum2 / (s2 * a));
                if (end > start && newWorst > worst) break;
                rowSum = sum; worst = newWorst; end++;
            }
            double thick = rowSum / side;
            double pos = vertical ? y : x;
            for (int i = start; i < end; i++)
            {
                double len = items[i].Size * scale / thick;
                double cx, cy, cw, ch;
                if (vertical) { cx = x; cy = pos; cw = thick; ch = len; }
                else { cx = pos; cy = y; cw = len; ch = thick; }
                pos += len;
                var cs = (double[])surface.Clone();
                ref var it = ref items[i];
                if (it.Kind == 0)
                    RenderDir(d.Dirs[it.Index], cx, cy, cw, ch, cs, childHeight, false);
                else
                {
                    AddRidge(cx, cy, cw, ch, cs, childHeight);
                    if (it.Kind == 1)
                    {
                        ref var f = ref d.Files[it.Index];
                        uint col = (uint)(f.Ext < _extColor.Length && _extColor[f.Ext] != 0 ? _extColor[f.Ext] : unchecked((int)0xFF9A9A9A));
                        Cushion(cx, cy, cw, ch, cs, col);
                        if (cw * ch >= 1)
                            _hits.Add(new MapHit { X = (float)cx, Y = (float)cy, W = (float)cw, H = (float)ch, Dir = d, File = it.Index, Ext = f.Ext });
                    }
                    else Cushion(cx, cy, cw, ch, cs, 0xFF6E6E6E);
                }
            }
            remaining -= rowSum / scale;
            if (vertical) { x += thick; w -= thick; } else { y += thick; h -= thick; }
            start = end;
        }
    }

    static void AddRidge(double x, double y, double w, double h, double[] s, double height)
    {
        if (w <= 0 || h <= 0) return;
        double h4 = 4 * height;
        double wf = h4 / w; s[2] -= wf; s[0] += wf * (x + x + w);
        double hf = h4 / h; s[3] -= hf; s[1] += hf * (y + y + h);
    }

    void Cushion(double x, double y, double w, double h, double[] s, uint color)
    {
        int x0 = (int)Math.Round(x), y0 = (int)Math.Round(y);
        int x1 = (int)Math.Round(x + w), y1 = (int)Math.Round(y + h);
        if (x1 > _w) x1 = _w; if (y1 > _h) y1 = _h;
        if (x0 < 0) x0 = 0; if (y0 < 0) y0 = 0;
        if (x1 <= x0 || y1 <= y0) return;
        double cr = (color >> 16) & 0xFF, cg = (color >> 8) & 0xFF, cb = color & 0xFF;
        for (int iy = y0; iy < y1; iy++)
        {
            double ny = -(2 * s[3] * (iy + 0.5) + s[1]);
            int row = iy * _w;
            for (int ix = x0; ix < x1; ix++)
            {
                double nx = -(2 * s[2] * (ix + 0.5) + s[0]);
                double cosa = (nx * Lx + ny * Ly + Lz) / Math.Sqrt(nx * nx + ny * ny + 1.0);
                if (cosa > 1) cosa = 1;
                double p = Diffuse * cosa; if (p < 0) p = 0;
                p = (p + Ambient) * Bright;
                int r = (int)(cr * p), g = (int)(cg * p), b = (int)(cb * p);
                if (r > 255) r = 255; if (g > 255) g = 255; if (b > 255) b = 255;
                _px[row + ix] = unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
            }
        }
    }

    /// <summary>Palette used for the top extensions (by bytes), like WinDirStat.</summary>
    public static readonly int[] Palette =
    [
        unchecked((int)0xFF3C5AE6), unchecked((int)0xFFE63C3C), unchecked((int)0xFF3CE63C), unchecked((int)0xFF3CE6E6),
        unchecked((int)0xFFE63CE6), unchecked((int)0xFFE6E63C), unchecked((int)0xFF6464FF), unchecked((int)0xFFFF8C3C),
        unchecked((int)0xFF8CFF8C), unchecked((int)0xFFB43CB4), unchecked((int)0xFF3CB4B4), unchecked((int)0xFFB4B43C),
    ];
}

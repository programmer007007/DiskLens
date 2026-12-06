using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DiskLens;

public enum ExportFormat { TextTree, CsvFolders, CsvAll, Json, Html, Extensions, TreemapPng }

public sealed class ExportDialog : Form
{
    readonly ComboBox _fmt = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 330 };
    readonly RadioButton _whole = new() { Text = "Whole scan", AutoSize = true, Checked = true };
    readonly RadioButton _sel = new() { Text = "Selected folder only", AutoSize = true };
    readonly NumericUpDown _depth = new() { Minimum = 1, Maximum = 999, Value = 6, Width = 80 };
    readonly NumericUpDown _minMb = new() { Minimum = 0, Maximum = 10_000_000, Value = 0, Width = 100 };
    readonly CheckBox _files = new() { Text = "Include files", AutoSize = true };

    public ExportFormat Format => (ExportFormat)_fmt.SelectedIndex;
    public bool SelectedOnly => _sel.Checked;
    public int MaxDepth => (int)_depth.Value;
    public long MinBytes => (long)_minMb.Value * 1024 * 1024;
    public bool IncludeFiles => _files.Checked;

    public ExportDialog(bool hasSelection)
    {
        Text = "Export";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = MinimizeBox = false;
        AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Font = SystemFonts.MessageBoxFont;
        _fmt.Items.AddRange(["Text tree with sizes (.txt)", "CSV – folders (.csv)", "CSV – folders and files (.csv)", "JSON tree (.json)", "HTML report (.html)", "Extension statistics (.csv)", "Treemap image (.png)"]);
        _fmt.SelectedIndex = 0;
        _sel.Enabled = hasSelection;
        if (hasSelection) _sel.Checked = true;

        var t = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Padding = new Padding(12), Dock = DockStyle.Fill };
        t.Controls.Add(Ui.Lbl("Format")); t.Controls.Add(_fmt);
        t.Controls.Add(Ui.Lbl("Scope")); t.Controls.Add(new FlowLayoutPanel { AutoSize = true, Controls = { _whole, _sel } });
        t.Controls.Add(Ui.Lbl("Max depth")); t.Controls.Add(_depth);
        t.Controls.Add(Ui.Lbl("Skip items smaller than (MB)")); t.Controls.Add(_minMb);
        t.Controls.Add(new Label()); t.Controls.Add(_files);
        var ok = Ui.Btn("Export…", DialogResult.OK);
        var cancel = Ui.Btn("Cancel", DialogResult.Cancel);
        Controls.Add(t);
        Controls.Add(Ui.ButtonRow(cancel, ok));
        AcceptButton = ok; CancelButton = cancel;
    }

    public static string Filter(ExportFormat f) => f switch
    {
        ExportFormat.TextTree => "Text|*.txt",
        ExportFormat.Json => "JSON|*.json",
        ExportFormat.Html => "HTML|*.html",
        ExportFormat.TreemapPng => "PNG image|*.png",
        _ => "CSV|*.csv",
    };
}

public static class Exporter
{
    public static void Export(string file, ExportFormat fmt, DirNode root, int maxDepth, long minBytes, bool files, Bitmap? treemap)
    {
        if (fmt == ExportFormat.TreemapPng)
        {
            if (treemap == null) throw new InvalidOperationException("No treemap has been rendered yet.");
            treemap.Save(file, System.Drawing.Imaging.ImageFormat.Png);
            return;
        }
        using var w = new StreamWriter(file, false, new UTF8Encoding(true), 1 << 20);
        switch (fmt)
        {
            case ExportFormat.TextTree: TextTree(w, root, maxDepth, minBytes, files); break;
            case ExportFormat.CsvFolders: Csv(w, root, maxDepth, minBytes, false); break;
            case ExportFormat.CsvAll: Csv(w, root, maxDepth, minBytes, true); break;
            case ExportFormat.Json: Json(w, root, maxDepth, minBytes, files); break;
            case ExportFormat.Html: Html(w, root, maxDepth, minBytes, files); break;
            case ExportFormat.Extensions: Extensions(w, root); break;
        }
    }

    static string Label(DirNode d) => d.IsScanRoot || d.IsVirtual ? d.FullPath : d.Name;

    static void TextTree(StreamWriter w, DirNode root, int maxDepth, long minBytes, bool files)
    {
        w.WriteLine($"DiskLens export – {DateTime.Now:yyyy-MM-dd HH:mm}");
        w.WriteLine($"{Label(root)}  [{Fmt.Size(root.Size)}, {Fmt.Num(root.FileCount)} files, {Fmt.Num(root.DirCount)} folders]");
        void Walk(DirNode d, string indent, int depth)
        {
            if (depth >= maxDepth) return;
            var kids = new List<(string label, DirNode? dir)>();
            foreach (var c in d.Dirs) if (c.Size >= minBytes) kids.Add(($"{c.Name}/  [{Fmt.Size(c.Size)}, {Fmt.Num(c.FileCount)} files{((c.Flags & NodeFlags.Reparse) != 0 ? ", link" : "")}]", c));
            if (files) foreach (var f in d.Files) if (f.Size >= minBytes) kids.Add(($"{f.Name}  [{Fmt.Size(f.Size)}]", null));
            for (int i = 0; i < kids.Count; i++)
            {
                bool last = i == kids.Count - 1;
                w.Write(indent); w.Write(last ? "└── " : "├── "); w.WriteLine(kids[i].label);
                if (kids[i].dir is DirNode cd) Walk(cd, indent + (last ? "    " : "│   "), depth + 1);
            }
        }
        Walk(root, "", 0);
    }

    static string Q(string s) => s.Contains(',') || s.Contains('"') || s.Contains('\n') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    static void Csv(StreamWriter w, DirNode root, int maxDepth, long minBytes, bool files)
    {
        w.WriteLine("Type,Path,Name,Depth,Bytes,Size,Files,Subdirs,LastChange,Attributes");
        void Walk(DirNode d, string path, int depth)
        {
            w.WriteLine($"Dir,{Q(path)},{Q(d.Name)},{depth},{d.Size},{Fmt.Size(d.Size)},{d.FileCount},{d.DirCount},{Fmt.Date(d.LastWrite)},{Fmt.Attr(d.Attributes)}");
            if (depth >= maxDepth) return;
            if (files)
                foreach (var f in d.Files)
                    if (f.Size >= minBytes)
                        w.WriteLine($"File,{Q(PathUtil.Join(path, f.Name))},{Q(f.Name)},{depth + 1},{f.Size},{Fmt.Size(f.Size)},,,{Fmt.Date(f.LastWrite)},{Fmt.Attr(f.Attributes)}");
            foreach (var c in d.Dirs) if (c.Size >= minBytes) Walk(c, d.IsVirtual ? c.Name : PathUtil.Join(path, c.Name), depth + 1);
        }
        Walk(root, root.FullPath, 0);
    }

    static void Json(StreamWriter w, DirNode root, int maxDepth, long minBytes, bool files)
    {
        using var j = new Utf8JsonWriter(w.BaseStream, new JsonWriterOptions { Indented = true });
        void Walk(DirNode d, int depth)
        {
            j.WriteStartObject();
            j.WriteString("name", Label(d));
            j.WriteNumber("bytes", d.Size);
            j.WriteNumber("files", d.FileCount);
            j.WriteNumber("dirs", d.DirCount);
            j.WriteString("lastChange", Fmt.Date(d.LastWrite));
            if ((d.Flags & NodeFlags.Reparse) != 0) j.WriteBoolean("link", true);
            if (depth < maxDepth)
            {
                j.WriteStartArray("children");
                foreach (var c in d.Dirs) if (c.Size >= minBytes) Walk(c, depth + 1);
                if (files)
                    foreach (var f in d.Files)
                        if (f.Size >= minBytes)
                        {
                            j.WriteStartObject(); j.WriteString("name", f.Name); j.WriteNumber("bytes", f.Size);
                            j.WriteString("lastChange", Fmt.Date(f.LastWrite)); j.WriteEndObject();
                        }
                j.WriteEndArray();
            }
            j.WriteEndObject();
        }
        w.Flush();
        Walk(root, 0);
        j.Flush();
    }

    static void Html(StreamWriter w, DirNode root, int maxDepth, long minBytes, bool files)
    {
        static string E(string s) => System.Net.WebUtility.HtmlEncode(s);
        w.WriteLine("<!DOCTYPE html><html><head><meta charset='utf-8'><title>DiskLens – " + E(Label(root)) + "</title><style>");
        w.WriteLine("body{font:14px Segoe UI,sans-serif;margin:24px;color:#222}details{margin-left:18px}summary{cursor:pointer;white-space:nowrap}");
        w.WriteLine(".b{display:inline-block;height:10px;background:#3c5ae6;vertical-align:middle;margin-right:8px}.s{color:#555;margin-left:8px}.f{margin-left:36px;color:#444}");
        w.WriteLine("</style></head><body>");
        w.WriteLine($"<h2>{E(Label(root))}</h2><p>{Fmt.Size(root.Size)} · {Fmt.Num(root.FileCount)} files · {Fmt.Num(root.DirCount)} folders · exported {DateTime.Now:yyyy-MM-dd HH:mm}</p>");
        void Walk(DirNode d, int depth, long parentSize)
        {
            double pct = parentSize > 0 ? (double)d.Size / parentSize : 1;
            w.Write($"<details{(depth == 0 ? " open" : "")}><summary><span class='b' style='width:{(int)(pct * 120)}px'></span>{E(Label(d))}<span class='s'>{Fmt.Size(d.Size)} · {pct:P1} · {Fmt.Num(d.FileCount)} files</span></summary>");
            if (depth < maxDepth)
            {
                foreach (var c in d.Dirs) if (c.Size >= minBytes) Walk(c, depth + 1, d.Size);
                if (files) foreach (var f in d.Files) if (f.Size >= minBytes) w.Write($"<div class='f'>{E(f.Name)} <span class='s'>{Fmt.Size(f.Size)}</span></div>");
            }
            w.WriteLine("</details>");
        }
        Walk(root, 0, root.Size);
        w.WriteLine("</body></html>");
    }

    static void Extensions(StreamWriter w, DirNode root)
    {
        w.WriteLine("Extension,Description,Bytes,Size,PercentBytes,Files");
        var stats = Aggregator.ExtensionStats(root);
        foreach (var s in stats)
        {
            string ext = s.Ext == 0 ? "(none)" : "." + ExtRegistry.Name(s.Ext);
            double pct = root.Size > 0 ? 100.0 * s.Bytes / root.Size : 0;
            w.WriteLine($"{Q(ext)},{Q(Native.TypeName(ExtRegistry.Name(s.Ext)))},{s.Bytes},{Fmt.Size(s.Bytes)},{pct.ToString("0.00", CultureInfo.InvariantCulture)},{s.Files}");
        }
    }
}

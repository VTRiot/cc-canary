using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace CcCanary.Core.Decoys;

/// <summary>
/// Content of one decoy: a structure for its extension in which a person who opens it sees what it is, who put it there and when.
/// Files with an extension inside the decoy folders are at least 8 KB; the two kinds of plain notes (the description without an extension
/// and the top file) are just the text. Which viewers open each kind without complaint is not verified here (Office is never started).
/// </summary>
internal static class DecoyContent
{
    public const int MinSize = 8192;

    /// <summary>The one place that makes the bytes of a planned or recorded decoy file (placing and putting back both use it).</summary>
    public static byte[] Build(DecoyKind kind, string rel, DateTimeOffset placedAt)
    {
        string name = Path.GetFileName(rel);
        var lines = Lines(name, DateText(placedAt));
        if (kind is DecoyKind.HeadDesc or DecoyKind.TailDesc or DecoyKind.TopFile) return U(Text(lines));
        return Make(Path.GetExtension(name).TrimStart('.'), lines);
    }

    /// <summary>The date on the PC where the decoy is put, yyyy-MM-dd.</summary>
    public static string DateText(DateTimeOffset placedAt, TimeZoneInfo? zone = null) =>
        TimeZoneInfo.ConvertTime(placedAt, zone ?? TimeZoneInfo.Local).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static IReadOnlyList<string> Lines(string fileName, string date) => new[]
    {
        "This file was placed by CC Canary.",
        "CC Canary watches this folder for accidental bulk deletion. This file is a decoy (a canary). It holds no real data.",
        "Please leave it here. If a program deletes or changes it, CC Canary freezes that program and asks you what to do.",
        "Placed on: " + date + "    File: " + fileName,
        "To remove the decoys, open CC Canary and remove this folder from the guarded places.",
    };

    private static byte[] U(string s) => Encoding.UTF8.GetBytes(s);

    private static string Text(IReadOnlyList<string> lines) => string.Join("\r\n", lines) + "\r\n";

    /// <summary>White space only: it fills the size without putting anything else on the screen.</summary>
    private static string Blank()
    {
        var sb = new StringBuilder(MinSize + 100);
        while (sb.Length < MinSize) sb.Append(' ', 78).Append("\r\n");
        return sb.ToString();
    }

    private static byte[] Make(string ext, IReadOnlyList<string> lines)
    {
        switch (ext)
        {
            case "txt":
                return U(Text(lines) + Blank());
            case "md":
                return U(string.Join("\r\n\r\n", lines) + "\r\n" + Blank());
            case "csv":
            {
                var sb = new StringBuilder("notice\r\n");
                foreach (var l in lines) sb.Append('"').Append(l.Replace("\"", "\"\"")).Append("\"\r\n");
                while (sb.Length < MinSize) sb.Append("\r\n"); // empty lines: not records
                return U(sb.ToString());
            }
            case "json":
                return U(JsonSerializer.Serialize(new Dictionary<string, object> { ["notice"] = lines },
                    new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\r\n" + Blank());
            case "docx":
                return Docx(lines);
            case "xlsx":
                return Xlsx(lines);
            case "pptx":
                return Pptx(lines);
            case "zip":
                return Zip(("README.txt", U(Text(lines) + Blank())));
            case "pdf":
                return Pdf(lines);
            case "png":
                return Picture("notice.png");
            case "jpg":
                return Picture("notice.jpg");
            case "sqlite":
                return Sqlite(lines);
        }
        throw new ArgumentException("unknown extension " + ext, nameof(ext));
    }

    /// <summary>The pictures are made beforehand by tools/decoy-art/make_decoy_art.py. They carry no date and no name (they point to the description).</summary>
    private static byte[] Picture(string name)
    {
        using var s = typeof(DecoyContent).Assembly.GetManifestResourceStream("DecoyArt." + name)
            ?? throw new InvalidOperationException("missing picture: " + name);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    // ---- zip and Office Open XML ----

    private static byte[] Zip(params (string name, byte[] data)[] parts)
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            foreach (var (n, d) in parts)
            {
                var e = z.CreateEntry(n, CompressionLevel.NoCompression);
                using var s = e.Open();
                s.Write(d);
            }
        }
        return ms.ToArray();
    }

    private const string Xml = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>";
    private const string RelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string CtNs = "http://schemas.openxmlformats.org/package/2006/content-types";
    private const string OdRel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string MainA = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string MainP = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private const string Ooxml = "application/vnd.openxmlformats-officedocument.";

    private static string Esc(string s) => System.Security.SecurityElement.Escape(s)!;

    /// <summary>Every xml part is listed with its content type (a part without one makes Office offer a repair).</summary>
    private static (string, byte[]) Types(params (string part, string type)[] parts) => ("[Content_Types].xml",
        U(Xml + "<Types xmlns=\"" + CtNs + "\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/>"
            + string.Concat(parts.Select(p => "<Override PartName=\"" + p.part + "\" ContentType=\"" + Ooxml + p.type + "\"/>")) + "</Types>"));

    /// <summary>The relationships rId1, rId2, ... in the order given.</summary>
    private static (string, byte[]) Rels(string entry, params (string type, string target)[] rels) => (entry,
        U(Xml + "<Relationships xmlns=\"" + RelNs + "\">"
            + string.Concat(rels.Select((r, i) => "<Relationship Id=\"rId" + (i + 1) + "\" Type=\"" + OdRel + "/" + r.type + "\" Target=\"" + r.target + "\"/>"))
            + "</Relationships>"));

    private static byte[] Docx(IReadOnlyList<string> lines) => Zip(
        Types(("/word/document.xml", "wordprocessingml.document.main+xml")),
        Rels("_rels/.rels", ("officeDocument", "word/document.xml")),
        ("word/document.xml", U(Xml + "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>"
            + string.Concat(lines.Select(l => "<w:p><w:r><w:t xml:space=\"preserve\">" + Esc(l) + "</w:t></w:r></w:p>"))
            + "</w:body></w:document>" + Blank())));

    private static byte[] Xlsx(IReadOnlyList<string> lines)
    {
        const string ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        return Zip(
            Types(("/xl/workbook.xml", "spreadsheetml.sheet.main+xml"), ("/xl/worksheets/sheet1.xml", "spreadsheetml.worksheet+xml")),
            Rels("_rels/.rels", ("officeDocument", "xl/workbook.xml")),
            ("xl/workbook.xml", U(Xml + "<workbook xmlns=\"" + ns + "\" xmlns:r=\"" + OdRel + "\"><sheets><sheet name=\"Sheet1\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>")),
            Rels("xl/_rels/workbook.xml.rels", ("worksheet", "worksheets/sheet1.xml")),
            ("xl/worksheets/sheet1.xml", U(Xml + "<worksheet xmlns=\"" + ns + "\"><cols><col min=\"1\" max=\"1\" width=\"110\" customWidth=\"1\"/></cols><sheetData>"
                + string.Concat(lines.Select((l, i) => "<row r=\"" + (i + 1) + "\"><c r=\"A" + (i + 1) + "\" t=\"inlineStr\"><is><t>" + Esc(l) + "</t></is></c></row>"))
                + "</sheetData></worksheet>" + Blank())));
    }

    /// <summary>One slide with one text box, and the parts PowerPoint requires around it: a master, a layout and a theme.</summary>
    private static byte[] Pptx(IReadOnlyList<string> lines)
    {
        const string ns = " xmlns:a=\"" + MainA + "\" xmlns:r=\"" + OdRel + "\" xmlns:p=\"" + MainP + "\"";
        const string tree = "<p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr><p:grpSpPr/>";
        string box = "<p:sp><p:nvSpPr><p:cNvPr id=\"2\" name=\"Notice\"/><p:cNvSpPr txBox=\"1\"/><p:nvPr/></p:nvSpPr>"
            + "<p:spPr><a:xfrm><a:off x=\"609600\" y=\"609600\"/><a:ext cx=\"10972800\" cy=\"5638800\"/></a:xfrm><a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></p:spPr>"
            + "<p:txBody><a:bodyPr wrap=\"square\"/><a:lstStyle/>"
            + string.Concat(lines.Select(l => "<a:p><a:r><a:rPr lang=\"en-US\" sz=\"2000\"/><a:t>" + Esc(l) + "</a:t></a:r></a:p>"))
            + "</p:txBody></p:sp>";
        return Zip(
            Types(("/ppt/presentation.xml", "presentationml.presentation.main+xml"),
                ("/ppt/slideMasters/slideMaster1.xml", "presentationml.slideMaster+xml"),
                ("/ppt/slideLayouts/slideLayout1.xml", "presentationml.slideLayout+xml"),
                ("/ppt/slides/slide1.xml", "presentationml.slide+xml"),
                ("/ppt/theme/theme1.xml", "theme+xml")),
            Rels("_rels/.rels", ("officeDocument", "ppt/presentation.xml")),
            ("ppt/presentation.xml", U(Xml + "<p:presentation" + ns + "><p:sldMasterIdLst><p:sldMasterId id=\"2147483648\" r:id=\"rId1\"/></p:sldMasterIdLst>"
                + "<p:sldIdLst><p:sldId id=\"256\" r:id=\"rId2\"/></p:sldIdLst><p:sldSz cx=\"12192000\" cy=\"6858000\"/><p:notesSz cx=\"6858000\" cy=\"9144000\"/></p:presentation>" + Blank())),
            Rels("ppt/_rels/presentation.xml.rels", ("slideMaster", "slideMasters/slideMaster1.xml"), ("slide", "slides/slide1.xml"), ("theme", "theme/theme1.xml")),
            ("ppt/slideMasters/slideMaster1.xml", U(Xml + "<p:sldMaster" + ns + "><p:cSld><p:spTree>" + tree + "</p:spTree></p:cSld>"
                + "<p:clrMap bg1=\"lt1\" tx1=\"dk1\" bg2=\"lt2\" tx2=\"dk2\" accent1=\"accent1\" accent2=\"accent2\" accent3=\"accent3\" accent4=\"accent4\" accent5=\"accent5\" accent6=\"accent6\" hlink=\"hlink\" folHlink=\"folHlink\"/>"
                + "<p:sldLayoutIdLst><p:sldLayoutId id=\"2147483649\" r:id=\"rId1\"/></p:sldLayoutIdLst></p:sldMaster>")),
            Rels("ppt/slideMasters/_rels/slideMaster1.xml.rels", ("slideLayout", "../slideLayouts/slideLayout1.xml"), ("theme", "../theme/theme1.xml")),
            ("ppt/slideLayouts/slideLayout1.xml", U(Xml + "<p:sldLayout" + ns + " type=\"blank\"><p:cSld name=\"Blank\"><p:spTree>" + tree + "</p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sldLayout>")),
            Rels("ppt/slideLayouts/_rels/slideLayout1.xml.rels", ("slideMaster", "../slideMasters/slideMaster1.xml")),
            ("ppt/slides/slide1.xml", U(Xml + "<p:sld" + ns + "><p:cSld><p:spTree>" + tree + box + "</p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sld>")),
            Rels("ppt/slides/_rels/slide1.xml.rels", ("slideLayout", "../slideLayouts/slideLayout1.xml")),
            ("ppt/theme/theme1.xml", U(Theme())));
    }

    private static string Theme()
    {
        static string Color(string tag, string rgb) => "<a:" + tag + "><a:srgbClr val=\"" + rgb + "\"/></a:" + tag + ">";
        static string Font(string tag) => "<a:" + tag + "><a:latin typeface=\"Calibri\"/><a:ea typeface=\"\"/><a:cs typeface=\"\"/></a:" + tag + ">";
        static string Three(string s) => s + s + s;
        const string fill = "<a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill>";
        return Xml + "<a:theme xmlns:a=\"" + MainA + "\" name=\"Plain\"><a:themeElements><a:clrScheme name=\"Plain\">"
            + Color("dk1", "000000") + Color("lt1", "FFFFFF") + Color("dk2", "1F3A5F") + Color("lt2", "EEEEEE")
            + Color("accent1", "4472C4") + Color("accent2", "ED7D31") + Color("accent3", "A5A5A5") + Color("accent4", "FFC000")
            + Color("accent5", "5B9BD5") + Color("accent6", "70AD47") + Color("hlink", "0563C1") + Color("folHlink", "954F72")
            + "</a:clrScheme><a:fontScheme name=\"Plain\">" + Font("majorFont") + Font("minorFont") + "</a:fontScheme>"
            + "<a:fmtScheme name=\"Plain\"><a:fillStyleLst>" + Three(fill) + "</a:fillStyleLst><a:lnStyleLst>" + Three("<a:ln w=\"6350\">" + fill + "</a:ln>")
            + "</a:lnStyleLst><a:effectStyleLst>" + Three("<a:effectStyle><a:effectLst/></a:effectStyle>") + "</a:effectStyleLst><a:bgFillStyleLst>"
            + Three(fill) + "</a:bgFillStyleLst></a:fmtScheme></a:themeElements></a:theme>";
    }

    // ---- pdf ----

    private static IEnumerable<string> Wrap(string line, int width)
    {
        var sb = new StringBuilder();
        foreach (var word in line.Split(' '))
        {
            if (sb.Length > 0 && sb.Length + 1 + word.Length > width) { yield return sb.ToString(); sb.Clear(); sb.Append(word); }
            else { if (sb.Length > 0 || word.Length == 0) sb.Append(' '); sb.Append(word); }
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    /// <summary>A literal string shown with Helvetica. Helvetica has no full-width z (the first letter of the tail names): an ordinary z is shown (a stretched one looked like another sign).</summary>
    private static string Show(string s) =>
        "(" + s.Replace(DecoyPlan.FullWidthZ, 'z').Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)") + ") Tj";

    private static byte[] Pdf(IReadOnlyList<string> lines)
    {
        var text = new StringBuilder("BT /F1 12 Tf 17 TL 56 780 Td\n");
        foreach (var line in lines)
        {
            foreach (var part in Wrap(line, 78)) text.Append(Show(part)).Append(" T*\n");
            text.Append("T*\n");
        }
        text.Append("ET\n").Append(Blank());
        string content = text.ToString();

        var sb = new StringBuilder("%PDF-1.4\n");
        var offs = new List<int>();
        void Obj(string body) { offs.Add(sb.Length); sb.Append(offs.Count).Append(" 0 obj\n").Append(body).Append("\nendobj\n"); }
        Obj("<< /Type /Catalog /Pages 2 0 R >>");
        Obj("<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        Obj("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>");
        Obj("<< /Length " + content.Length + " >>\nstream\n" + content + "\nendstream");
        Obj("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        int x = sb.Length;
        sb.Append("xref\n0 6\n0000000000 65535 f \n");
        foreach (int o in offs) sb.Append(o.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        sb.Append("trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n").Append(x).Append("\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString()); // only ASCII is put in above, so offsets in characters are offsets in bytes
    }

    // ---- sqlite ----

    private const int Page = 4096;

    private static void Varint(List<byte> to, int v)
    {
        if (v >= 0x4000) throw new ArgumentOutOfRangeException(nameof(v));
        if (v >= 0x80) to.Add((byte)(0x80 | (v >> 7)));
        to.Add((byte)(v & 0x7F));
    }

    /// <summary>A record of texts and one-byte integers, as a table b-tree leaf cell.</summary>
    private static byte[] Cell(int rowid, params object[] values)
    {
        var types = new List<byte>(); var body = new List<byte>();
        foreach (var v in values)
        {
            if (v is string s) { var b = U(s); Varint(types, 13 + 2 * b.Length); body.AddRange(b); }
            else { types.Add(1); body.Add((byte)(int)v); }
        }
        var record = new List<byte> { (byte)(types.Count + 1) };
        record.AddRange(types); record.AddRange(body);
        var cell = new List<byte>();
        Varint(cell, record.Count); Varint(cell, rowid); cell.AddRange(record);
        return cell.ToArray();
    }

    private static void Short(byte[] b, int at, int v) { b[at] = (byte)(v >> 8); b[at + 1] = (byte)v; }

    /// <summary>Writes a leaf page whose b-tree header starts at pageStart + header (100 on the first page); cells are filled from the end.</summary>
    private static void Leaf(byte[] db, int pageStart, int header, IReadOnlyList<byte[]> cells)
    {
        int h = pageStart + header, content = Page;
        db[h] = 0x0D;
        Short(db, h + 3, cells.Count);
        for (int i = 0; i < cells.Count; i++)
        {
            content -= cells[i].Length;
            cells[i].CopyTo(db, pageStart + content);
            Short(db, h + 8 + 2 * i, content);
        }
        Short(db, h + 5, content);
    }

    /// <summary>Two pages: the schema, and the table notice(line TEXT) with one row per line.</summary>
    private static byte[] Sqlite(IReadOnlyList<string> lines)
    {
        var db = new byte[2 * Page];
        Encoding.ASCII.GetBytes("SQLite format 3").CopyTo(db, 0);
        Short(db, 16, Page);
        db[18] = 1; db[19] = 1; db[21] = 64; db[22] = 32; db[23] = 32;
        db[27] = 1;          // change counter
        db[31] = 2;          // pages
        db[43] = 1;          // schema cookie
        db[47] = 4;          // schema format
        db[59] = 1;          // UTF-8
        db[95] = 1;          // version-valid-for = change counter
        Leaf(db, 0, 100, new[] { Cell(1, "table", "notice", "notice", 2, "CREATE TABLE notice(line TEXT)") });
        Leaf(db, Page, 0, lines.Select((l, i) => Cell(i + 1, l)).ToList());
        return db;
    }
}

using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using CcCanary.Core.Decoys;

namespace CcCanary.Core.Tests.Decoys;

/// <summary>Every decoy a person can open shows what it is and when it was put there. No viewer and no Office program is started: the bytes are read back.</summary>
public class DecoyContentTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 25, 3, 0, 0, TimeSpan.Zero);
    private static string DayOf(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, TimeZoneInfo.Local).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    private static readonly string[] Fixed =
    {
        "This file was placed by CC Canary.",
        "CC Canary watches this folder for accidental bulk deletion. This file is a decoy (a canary). It holds no real data.",
        "Please leave it here. If a program deletes or changes it, CC Canary freezes that program and asks you what to do.",
        "To remove the decoys, open CC Canary and remove this folder from the guarded places.",
    };

    [Fact]
    public void TheDateIsTheLocalDayOfThePc()
    {
        var late = new DateTimeOffset(2026, 12, 24, 23, 0, 0, TimeSpan.Zero);
        var plus9 = TimeZoneInfo.CreateCustomTimeZone("t+9", TimeSpan.FromHours(9), "t+9", "t+9");
        Assert.Equal("2026-12-25", DecoyContent.DateText(late, plus9));
        Assert.Equal("2026-12-24", DecoyContent.DateText(late, TimeZoneInfo.Utc));
    }

    [Fact]
    public void EveryPlacedFileShowsTheNoticeWithItsDateAndName()
    {
        using var t = new TempDir();
        string root = t.Sub("guarded");
        var r = DecoyPlacer.Place(root, now: At);
        var files = r.Ledger.Entries.Where(e => !e.IsDirectory).ToList();
        Assert.Equal((1 + 256) + (1 + 12) + 1, files.Count);
        foreach (var e in files) Check(Path.GetFileName(e.Rel), File.ReadAllBytes(Path.Combine(root, e.Rel)), DayOf(At));
    }

    [Fact]
    public void AFilePutBackShowsTheSameNoticeWithTheDayItWasPutBack()
    {
        using var t = new TempDir();
        string root = t.Sub("guarded");
        var r = DecoyPlacer.Place(root, now: At.AddDays(-10));
        Directory.Delete(Path.Combine(root, DecoyPlan.TailName), true);
        File.Delete(Path.Combine(root, DecoyPlan.HeadTopFileName));
        var back = DecoyPlacer.RestoreMissing(root, r.Ledger, At);
        Assert.Empty(back.Failed);
        var files = back.Restored.Where(x => File.Exists(Path.Combine(root, x))).ToList();
        Assert.Equal(1 + 12 + 1, files.Count);
        foreach (var rel in files) Check(Path.GetFileName(rel), File.ReadAllBytes(Path.Combine(root, rel)), DayOf(At));
    }

    private static void Check(string name, byte[] bytes, string day)
    {
        string ext = Path.GetExtension(name).TrimStart('.');
        bool note = ext == "" || name == DecoyPlan.HeadTopFileName;
        if (!note) Assert.True(bytes.Length >= DecoyContent.MinSize, name + " " + bytes.Length);
        if (ext is "png" or "jpg")
        {
            // a picture: the words are drawn (looked at by eye), here only that it is whole and small
            Assert.InRange(bytes.Length, DecoyContent.MinSize, 40 * 1024);
            if (ext == "png") CheckPng(name, bytes);
            else { Assert.Equal(new byte[] { 0xFF, 0xD8 }, bytes[..2]); Assert.Equal(new byte[] { 0xFF, 0xD9 }, bytes[^2..]); }
            return;
        }
        string shown = ext switch
        {
            "docx" => Office(name, bytes, "word/document.xml"),
            "xlsx" => Office(name, bytes, "xl/worksheets/sheet1.xml"),
            "pptx" => Office(name, bytes, "ppt/slides/slide1.xml"),
            "zip" => Entry(bytes, "README.txt"),
            "pdf" => PdfText(bytes),
            "json" => string.Join("\n", JsonDocument.Parse(bytes).RootElement.GetProperty("notice").EnumerateArray().Select(x => x.GetString())),
            "sqlite" => SqliteText(bytes),
            _ => Encoding.UTF8.GetString(bytes),
        };
        // Helvetica has no full-width z: the pdf shows an ordinary z
        string shownName = ext == "pdf" ? name.Replace(DecoyPlan.FullWidthZ, 'z') : name;
        // lines are wrapped or quoted differently by kind, so compare with all white space taken as one space
        static string One(string s) => Regex.Replace(s, "\\s+", " ");
        foreach (var line in Fixed.Append("Placed on: " + day + "    File: " + shownName))
            Assert.True(One(shown).Contains(One(line), StringComparison.Ordinal), name + " does not show: " + line);
    }

    private static string Entry(byte[] zip, string part)
    {
        using var z = new ZipArchive(new MemoryStream(zip));
        using var s = new StreamReader(z.GetEntry(part)!.Open(), Encoding.UTF8);
        return s.ReadToEnd();
    }

    /// <summary>Every part is well-formed xml with a content type and every relationship points at a part that is there; returns the text of one part.</summary>
    private static string Office(string name, byte[] bytes, string part)
    {
        using var z = new ZipArchive(new MemoryStream(bytes));
        XDocument Load(ZipArchiveEntry e) { using var s = e.Open(); return XDocument.Load(s); }
        var parts = z.Entries.Select(e => e.FullName).ToHashSet();
        var types = Load(z.GetEntry("[Content_Types].xml")!).Root!.Elements().ToList();
        foreach (var e in z.Entries)
        {
            Load(e);
            if (e.FullName == "[Content_Types].xml" || e.FullName.EndsWith(".rels")) continue;
            Assert.True(types.Any(o => (string?)o.Attribute("PartName") == "/" + e.FullName), name + ": no content type for " + e.FullName);
        }
        foreach (var o in types.Where(o => o.Name.LocalName == "Override")) Assert.Contains(((string)o.Attribute("PartName")!)[1..], parts);
        foreach (var e in z.Entries.Where(e => e.FullName.EndsWith(".rels")))
        {
            // "a/_rels/b.xml.rels" belongs to "a/b.xml": its targets are relative to "a/"
            string from = e.FullName[..e.FullName.IndexOf("_rels/", StringComparison.Ordinal)];
            foreach (var rel in Load(e).Root!.Elements())
                Assert.Contains(new Uri(new Uri("http://p/" + from), (string)rel.Attribute("Target")!).AbsolutePath.TrimStart('/'), parts);
        }
        return string.Join("\n", Load(z.GetEntry(part)!).Descendants().Where(d => d.Name.LocalName == "t").Select(d => d.Value));
    }

    private static string PdfText(byte[] bytes)
    {
        string s = Encoding.ASCII.GetString(bytes);
        int xref = int.Parse(Regex.Match(s, "startxref\n(\\d+)").Groups[1].Value);
        Assert.StartsWith("xref\n0 6\n", s[xref..]);
        var offsets = Regex.Matches(s[xref..], "(\\d{10}) 00000 n").Select(m => int.Parse(m.Groups[1].Value)).ToList();
        Assert.Equal(5, offsets.Count);
        for (int i = 0; i < offsets.Count; i++) Assert.StartsWith((i + 1) + " 0 obj", s[offsets[i]..]);
        var text = new StringBuilder();
        // the strings shown, a space where the text moves to the next line
        foreach (Match m in Regex.Matches(s, @"\(((?:\\.|[^\\)])*)\) Tj|T\*"))
            text.Append(m.Value == "T*" ? " " : Regex.Replace(m.Groups[1].Value, @"\\(.)", "$1"));
        return text.ToString();
    }

    private static void CheckPng(string name, byte[] b)
    {
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, b[..8]);
        int at = 8; string last = "";
        while (at < b.Length)
        {
            int n = (b[at] << 24) | (b[at + 1] << 16) | (b[at + 2] << 8) | b[at + 3];
            last = Encoding.ASCII.GetString(b, at + 4, 4);
            uint v = 0xFFFFFFFF;
            for (int i = at + 4; i < at + 8 + n; i++)
            {
                v ^= b[i];
                for (int k = 0; k < 8; k++) v = (v & 1) != 0 ? 0xEDB88320 ^ (v >> 1) : v >> 1;
            }
            int c = at + 8 + n;
            Assert.True((v ^ 0xFFFFFFFF) == (uint)((b[c] << 24) | (b[c + 1] << 16) | (b[c + 2] << 8) | b[c + 3]), name + ": broken chunk " + last);
            at = c + 4;
        }
        Assert.Equal("IEND", last);
    }

    // The SQLite that ships with Windows reads the file (no package is added).
    [DllImport("winsqlite3.dll")] private static extern int sqlite3_open_v2(byte[] file, out IntPtr db, int flags, IntPtr vfs);
    [DllImport("winsqlite3.dll")] private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int bytes, out IntPtr stmt, IntPtr tail);
    [DllImport("winsqlite3.dll")] private static extern int sqlite3_step(IntPtr stmt);
    [DllImport("winsqlite3.dll")] private static extern IntPtr sqlite3_column_text(IntPtr stmt, int column);
    [DllImport("winsqlite3.dll")] private static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport("winsqlite3.dll")] private static extern int sqlite3_close(IntPtr db);

    private static string SqliteText(byte[] bytes)
    {
        using var t = new TempDir();
        string path = Path.Combine(t.Path, "copy.sqlite");
        File.WriteAllBytes(path, bytes);
        const int readOnly = 1, row = 100, done = 101;
        Assert.Equal(0, sqlite3_open_v2(Encoding.UTF8.GetBytes(path + "\0"), out var db, readOnly, IntPtr.Zero));
        try
        {
            List<string> Query(string sql)
            {
                Assert.Equal(0, sqlite3_prepare_v2(db, Encoding.UTF8.GetBytes(sql + "\0"), -1, out var st, IntPtr.Zero));
                var rows = new List<string>();
                int rc;
                while ((rc = sqlite3_step(st)) == row) rows.Add(Marshal.PtrToStringUTF8(sqlite3_column_text(st, 0))!);
                sqlite3_finalize(st);
                Assert.Equal(done, rc);
                return rows;
            }
            Assert.Equal(new[] { "ok" }, Query("PRAGMA integrity_check"));
            return string.Join("\n", Query("SELECT line FROM notice"));
        }
        finally { sqlite3_close(db); }
    }
}

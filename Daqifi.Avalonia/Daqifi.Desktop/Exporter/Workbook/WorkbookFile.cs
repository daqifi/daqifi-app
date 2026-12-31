using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Daqifi.Desktop.Exporter.Workbook;

/// <summary>How a cell of a <see cref="WorkbookFile"/> looks. The number is the index of its format in <c>styles.xml</c>.</summary>
internal enum CellStyle
{
    Plain = 0,
    Header = 1,
    DateTime = 2,
    Seconds = 3,
}

/// <summary>
/// Writes an Excel workbook (<c>.xlsx</c>, ECMA-376) one row at a time, so its size does not matter to the memory.
/// It knows the file format and nothing of recordings.
/// </summary>
/// <remarks>
/// A text cell has its text in the cell (<c>inlineStr</c>), which a spreadsheet never runs as a formula. Each cell
/// says its place, because a row can have empty ones.
/// </remarks>
internal sealed class WorkbookFile : IDisposable
{
    /// <summary>The rows of a sheet in Excel, with the header. Google Sheets has no limit of its own for rows.</summary>
    internal const int MAX_ROWS = 1_048_576;

    private const string MAIN = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string RELATIONSHIPS = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string DECLARATION = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n";

    /// <summary>Day 0 of the date numbers of a spreadsheet, for each date after February 1900.</summary>
    private static readonly long DayZeroTicks = new DateTime(1899, 12, 30).Ticks;

    /// <summary>The first date whose number is the same in every spreadsheet: Excel has a February 29 in 1900.</summary>
    private static readonly long FirstDateTicks = new DateTime(1900, 3, 1).Ticks;

    private readonly ZipArchive _zip;
    private readonly List<string> _sheets = [];
    private readonly byte[] _buffer = new byte[1 << 16];
    private int _used;
    private Stream? _sheet;
    private byte[][] _columns = [];
    private int _column;

    /// <param name="output">A stream that can seek. It stays open.</param>
    public WorkbookFile(Stream output) => _zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);

    /// <summary>The number of the row that the last <see cref="BeginRow"/> started in this sheet.</summary>
    public int Row { get; private set; }

    /// <summary>Ends the sheet before and starts one. The sheets show in the order they are started.</summary>
    /// <param name="name">At most 31 characters, and none of <c>[]:*?/\</c>.</param>
    /// <param name="widths">The width of each column, in characters.</param>
    /// <param name="freezeHeader">True to keep the first row in view.</param>
    public void BeginSheet(string name, IReadOnlyList<double> widths, bool freezeHeader)
    {
        EndSheet();
        _sheets.Add(name);
        _sheet = Entry($"xl/worksheets/sheet{_sheets.Count}.xml");
        _columns = [.. Enumerable.Range(0, widths.Count).Select(c => Encoding.ASCII.GetBytes(ColumnName(c)))];
        Row = 0;

        var head = new StringBuilder(DECLARATION).Append($"<worksheet xmlns=\"{MAIN}\"><sheetViews><sheetView workbookViewId=\"0\"");
        if (_sheets.Count == 1) { head.Append(" tabSelected=\"1\""); }
        head.Append(freezeHeader
            ? "><pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/></sheetView></sheetViews><cols>"
            : "/></sheetViews><cols>");
        for (var c = 0; c < widths.Count; c++)
        {
            head.Append(CultureInfo.InvariantCulture, $"<col min=\"{c + 1}\" max=\"{c + 1}\" width=\"{widths[c]}\" customWidth=\"1\"/>");
        }

        WriteText(head.Append("</cols><sheetData>").ToString());
    }

    public void BeginRow()
    {
        Row++;
        _column = 0;
        Write("<row r=\""u8);
        WriteNumber(Row);
        Write("\">"u8);
    }

    public void EndRow() => Write("</row>"u8);

    /// <summary>Leaves the next cell of the row empty.</summary>
    public void Skip() => _column++;

    public void Text(string text, CellStyle style = CellStyle.Plain)
    {
        BeginCell(style);
        Write(" t=\"inlineStr\"><is><t xml:space=\"preserve\">"u8);
        WriteText(Escape(text));
        Write("</t></is></c>"u8);
    }

    /// <summary>A number. A spreadsheet has no NaN and no infinity, so such a value leaves the cell empty.</summary>
    public void Number(double value, CellStyle style = CellStyle.Plain)
    {
        if (!double.IsFinite(value))
        {
            Skip();
            return;
        }

        BeginCell(style);
        Write("><v>"u8);
        Reserve(32);
        value.TryFormat(_buffer.AsSpan(_used), out var written, "R", CultureInfo.InvariantCulture);
        _used += written;
        Write("</v></c>"u8);
    }

    /// <summary>
    /// The clock reading <paramref name="ticks"/> as a date that a spreadsheet can calculate with. A reading before
    /// March 1900, from a board that did not know the time, has no such number and is written as text.
    /// </summary>
    public void DateTime(long ticks)
    {
        if (ticks < 0 || ticks > System.DateTime.MaxValue.Ticks)
        {
            Text($"INVALID({ticks})"); // The text of the CSV export.
        }
        else if (ticks < FirstDateTicks)
        {
            Text(new DateTime(ticks).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
        }
        else
        {
            Number((double)(ticks - DayZeroTicks) / TimeSpan.TicksPerDay, CellStyle.DateTime);
        }
    }

    /// <summary>Ends the last sheet and writes the parts that name the sheets. Without this call the file is not a workbook.</summary>
    public void Finish()
    {
        EndSheet();
        WritePart("xl/styles.xml",
            $"<styleSheet xmlns=\"{MAIN}\">" +
            "<numFmts count=\"2\"><numFmt numFmtId=\"164\" formatCode=\"yyyy\\-mm\\-dd\\ hh:mm:ss.000\"/><numFmt numFmtId=\"165\" formatCode=\"0.0000000\"/></numFmts>" +
            "<fonts count=\"2\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font><font><b/><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts>" +
            "<fills count=\"2\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill></fills>" +
            "<borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders>" +
            "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>" +
            "<cellXfs count=\"4\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>" +
            "<xf numFmtId=\"0\" fontId=\"1\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\"/>" +
            "<xf numFmtId=\"164\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/>" +
            "<xf numFmtId=\"165\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/></cellXfs>" +
            "<cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles></styleSheet>");
        WritePart("xl/workbook.xml",
            $"<workbook xmlns=\"{MAIN}\" xmlns:r=\"{RELATIONSHIPS}\"><bookViews><workbookView/></bookViews><sheets>" +
            string.Concat(_sheets.Select((name, i) => $"<sheet name=\"{Escape(name)}\" sheetId=\"{i + 1}\" r:id=\"rId{i + 1}\"/>")) +
            "</sheets></workbook>");
        WritePart("xl/_rels/workbook.xml.rels", Relationships(
        [
            .. _sheets.Select((_, i) => ("worksheet", $"worksheets/sheet{i + 1}.xml")),
            ("styles", "styles.xml"),
        ]));
        WritePart("_rels/.rels", Relationships([("officeDocument", "xl/workbook.xml")]));
        WritePart("[Content_Types].xml",
            "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
            "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
            "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
            "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
            "<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>" +
            string.Concat(_sheets.Select((_, i) =>
                $"<Override PartName=\"/xl/worksheets/sheet{i + 1}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>")) +
            "</Types>");
    }

    public void Dispose()
    {
        _sheet?.Dispose();
        _sheet = null;
        _zip.Dispose();
    }

    /// <summary>A, B, …, Z, AA, AB, … for 0, 1, …</summary>
    internal static string ColumnName(int column) =>
        column < 26 ? ((char)('A' + column)).ToString() : ColumnName(column / 26 - 1) + (char)('A' + column % 26);

    private static string Relationships(IReadOnlyList<(string Type, string Target)> parts) =>
        "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
        string.Concat(parts.Select((p, i) => $"<Relationship Id=\"rId{i + 1}\" Type=\"{RELATIONSHIPS}/{p.Type}\" Target=\"{p.Target}\"/>")) +
        "</Relationships>";

    /// <summary><paramref name="text"/> for XML. A character that XML cannot have, such as a control, becomes U+FFFD.</summary>
    private static string Escape(string text)
    {
        var safe = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            _ = rune.Value switch
            {
                '&' => safe.Append("&amp;"),
                '<' => safe.Append("&lt;"),
                '>' => safe.Append("&gt;"),
                '"' => safe.Append("&quot;"),
                < 0x20 and not ('\t' or '\n' or '\r') or 0xFFFE or 0xFFFF => safe.Append('\uFFFD'),
                _ => safe.Append(rune.ToString()),
            };
        }

        return safe.ToString();
    }

    private void EndSheet()
    {
        if (_sheet == null) { return; }

        Write("</sheetData></worksheet>"u8);
        Flush();
        _sheet.Dispose();
        _sheet = null;
    }

    // Fastest: a row of numbers gets only a little smaller with more work, and the wait is what the user sees.
    private Stream Entry(string name) => _zip.CreateEntry(name, CompressionLevel.Fastest).Open();

    private void WritePart(string name, string xml)
    {
        using var part = Entry(name);
        part.Write(Encoding.UTF8.GetBytes(DECLARATION + xml));
    }

    private void BeginCell(CellStyle style)
    {
        Write("<c r=\""u8);
        Write(_columns[_column++]);
        WriteNumber(Row);
        Write("\""u8);
        if (style == CellStyle.Plain) { return; }

        Write(" s=\""u8);
        WriteNumber((int)style);
        Write("\""u8);
    }

    private void WriteNumber(int value)
    {
        Reserve(16);
        value.TryFormat(_buffer.AsSpan(_used), out var written, default, CultureInfo.InvariantCulture);
        _used += written;
    }

    private void WriteText(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= _buffer.Length)
        {
            Write(bytes);
            return;
        }

        Flush();
        _sheet!.Write(bytes);
    }

    private void Write(ReadOnlySpan<byte> bytes)
    {
        Reserve(bytes.Length);
        bytes.CopyTo(_buffer.AsSpan(_used));
        _used += bytes.Length;
    }

    private void Reserve(int bytes)
    {
        if (_used + bytes > _buffer.Length) { Flush(); }
    }

    private void Flush()
    {
        _sheet!.Write(_buffer, 0, _used);
        _used = 0;
    }
}

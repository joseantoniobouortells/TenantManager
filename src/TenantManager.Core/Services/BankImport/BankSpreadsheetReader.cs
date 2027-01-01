using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace TenantManager.Core.Services.BankImport;

/// <summary>
/// Dependency-free, secure reader for bank statement spreadsheets (.xlsx OpenXML and .csv/.tsv).
/// Guards against XXE (DtdProcessing.Prohibit), ZIP bombs (max uncompressed entry budget),
/// excessive sheet/row counts, and preserves exact 1-based source row indices and sparse columns.
/// </summary>
public static class BankSpreadsheetReader
{
    public const int MaxSheets = 20;
    public const int MaxRowsPerSheet = 10_000;
    public const int MaxColumnsPerRow = 128;
    public const long MaxUncompressedXmlBytes = 40 * 1024 * 1024; // 40 MiB total across entries

    private static readonly XNamespace MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PkgRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";

    // Built-in Excel date/time number format IDs (ECMA-376)
    private static readonly HashSet<int> BuiltInDateNumFmtIds = new()
    {
        14, 15, 16, 17, 18, 19, 20, 21, 22,
        27, 28, 29, 30, 31, 32, 33, 34, 35, 36,
        45, 46, 47, 50, 51, 52, 53, 54, 55, 56, 57, 58
    };

    public static BankWorkbookData Read(string fileName, byte[] contentBytes)
    {
        if (contentBytes == null || contentBytes.Length == 0)
            throw new InvalidDataException("Bank statement content is empty.");

        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".xlsx" => ReadXlsx(fileName, contentBytes),
            ".csv" => ReadDelimited(fileName, contentBytes, forcedDelimiter: null, formatLabel: "csv"),
            ".tsv" => ReadDelimited(fileName, contentBytes, forcedDelimiter: '\t', formatLabel: "tsv"),
            _ => throw new NotSupportedException($"Unsupported bank statement format '{ext}'.")
        };
    }

    private static BankWorkbookData ReadXlsx(string fileName, byte[] contentBytes)
    {
        using var ms = new MemoryStream(contentBytes, writable: false);
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);

        long totalUncompressed = 0;

        XDocument? LoadXmlEntry(string entryPath)
        {
            var normalized = entryPath.TrimStart('/');
            var entry = archive.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName.TrimStart('/'), normalized, StringComparison.OrdinalIgnoreCase));
            if (entry == null)
                return null;

            totalUncompressed += entry.Length;
            if (totalUncompressed > MaxUncompressedXmlBytes)
                throw new InvalidDataException("Spreadsheet XML exceeds safe uncompressed size limit.");

            using var stream = entry.Open();
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersFromEntities = 1024,
                MaxCharactersInDocument = MaxUncompressedXmlBytes
            };
            using var reader = XmlReader.Create(stream, settings);
            return XDocument.Load(reader, LoadOptions.None);
        }

        // 1. Read shared strings (optional)
        var sharedStrings = new List<string>();
        var sstDoc = LoadXmlEntry("xl/sharedStrings.xml");
        if (sstDoc?.Root != null)
        {
            foreach (var si in sstDoc.Root.Elements(MainNs + "si"))
            {
                var sb = new StringBuilder();
                foreach (var t in si.Descendants(MainNs + "t"))
                    sb.Append(t.Value);
                sharedStrings.Add(sb.ToString());
            }
        }

        // 2. Read styles to detect date-formatted numeric cells (Excel serial dates)
        var dateStyleIndices = new HashSet<int>();
        var stylesDoc = LoadXmlEntry("xl/styles.xml");
        if (stylesDoc?.Root != null)
        {
            var customDateFmtIds = new HashSet<int>();
            var numFmts = stylesDoc.Root.Element(MainNs + "numFmts");
            if (numFmts != null)
            {
                foreach (var nf in numFmts.Elements(MainNs + "numFmt"))
                {
                    if (int.TryParse(nf.Attribute("numFmtId")?.Value, out var id))
                    {
                        var code = nf.Attribute("formatCode")?.Value ?? string.Empty;
                        if (LooksLikeDateFormatCode(code))
                            customDateFmtIds.Add(id);
                    }
                }
            }

            var cellXfs = stylesDoc.Root.Element(MainNs + "cellXfs");
            if (cellXfs != null)
            {
                int idx = 0;
                foreach (var xf in cellXfs.Elements(MainNs + "xf"))
                {
                    if (int.TryParse(xf.Attribute("numFmtId")?.Value, out var fmtId) &&
                        (BuiltInDateNumFmtIds.Contains(fmtId) || customDateFmtIds.Contains(fmtId)))
                    {
                        dateStyleIndices.Add(idx);
                    }
                    idx++;
                }
            }
        }

        // 3. Read workbook & relationships to enumerate sheets in workbook order
        var wbDoc = LoadXmlEntry("xl/workbook.xml")
            ?? throw new InvalidDataException("Invalid .xlsx file: missing xl/workbook.xml.");
        var wbPr = wbDoc.Root?.Element(MainNs + "workbookPr");
        bool use1904DateSystem = string.Equals(wbPr?.Attribute("date1904")?.Value, "1", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(wbPr?.Attribute("date1904")?.Value, "true", StringComparison.OrdinalIgnoreCase);
        var relsDoc = LoadXmlEntry("xl/_rels/workbook.xml.rels");

        var relTargets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (relsDoc?.Root != null)
        {
            foreach (var rel in relsDoc.Root.Elements(PkgRelNs + "Relationship"))
            {
                var id = rel.Attribute("Id")?.Value;
                var target = rel.Attribute("Target")?.Value;
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(target))
                    relTargets[id] = target;
            }
        }

        var sheets = new List<BankSheetGrid>();
        var sheetElements = wbDoc.Root?.Element(MainNs + "sheets")?.Elements(MainNs + "sheet").Take(MaxSheets).ToList()
            ?? new List<XElement>();

        int fallbackSheetIndex = 1;
        foreach (var sheetEl in sheetElements)
        {
            var sheetName = sheetEl.Attribute("name")?.Value ?? $"Sheet{fallbackSheetIndex}";
            var relId = sheetEl.Attribute(RelNs + "id")?.Value;
            string targetPath;
            if (!string.IsNullOrWhiteSpace(relId) && relTargets.TryGetValue(relId, out var relTarget))
            {
                var cleaned = relTarget.TrimStart('/');
                targetPath = cleaned.StartsWith("xl/", StringComparison.OrdinalIgnoreCase)
                    ? cleaned
                    : "xl/" + cleaned;
            }
            else
            {
                targetPath = $"xl/worksheets/sheet{fallbackSheetIndex}.xml";
            }
            fallbackSheetIndex++;

            var sheetDoc = LoadXmlEntry(targetPath);
            if (sheetDoc?.Root == null)
                continue;

            var rows = ParseWorksheetRows(sheetDoc.Root, sharedStrings, dateStyleIndices, use1904DateSystem, out bool isTruncated);
            sheets.Add(new BankSheetGrid(sheetName, rows) { IsTruncated = isTruncated });
        }

        if (sheets.Count == 0)
            throw new InvalidDataException("No readable worksheets found in .xlsx file.");

        return new BankWorkbookData(fileName, "xlsx", sheets);
    }

    private static List<BankSheetRow> ParseWorksheetRows(
        XElement worksheetRoot,
        IReadOnlyList<string> sharedStrings,
        HashSet<int> dateStyleIndices,
        bool use1904DateSystem,
        out bool isTruncated)
    {
        isTruncated = false;
        var result = new List<BankSheetRow>();
        var sheetData = worksheetRoot.Element(MainNs + "sheetData");
        if (sheetData == null)
            return result;

        int autoRowIndex = 0;
        foreach (var rowEl in sheetData.Elements(MainNs + "row"))
        {
            autoRowIndex++;
            int sourceRowIndex = int.TryParse(rowEl.Attribute("r")?.Value, out var explicitRow)
                ? explicitRow
                : autoRowIndex;

            var cells = new List<string>();
            int nextColIndex = 0;

            foreach (var cellEl in rowEl.Elements(MainNs + "c"))
            {
                var cellRef = cellEl.Attribute("r")?.Value;
                int colIndex = !string.IsNullOrWhiteSpace(cellRef)
                    ? ParseColumnIndexFromCellRef(cellRef)
                    : nextColIndex;

                if (colIndex < 0 || colIndex >= MaxColumnsPerRow)
                    continue;

                while (cells.Count <= colIndex)
                    cells.Add(string.Empty);

                cells[colIndex] = ReadCellValue(cellEl, sharedStrings, dateStyleIndices, use1904DateSystem);
                nextColIndex = colIndex + 1;
            }

            // Trim trailing empty cells
            while (cells.Count > 0 && string.IsNullOrWhiteSpace(cells[^1]))
                cells.RemoveAt(cells.Count - 1);

            if (cells.Count == 0)
                continue;

            // Empty rows after the limit do not count: only one with content means that something is left unread.
            if (result.Count >= MaxRowsPerSheet)
            {
                isTruncated = true;
                break;
            }

            result.Add(new BankSheetRow(sourceRowIndex, cells));
        }

        return result;
    }

    private static string ReadCellValue(
        XElement cellEl,
        IReadOnlyList<string> sharedStrings,
        HashSet<int> dateStyleIndices,
        bool use1904DateSystem)
    {
        var type = cellEl.Attribute("t")?.Value ?? string.Empty;
        if (type == "inlineStr")
        {
            var sb = new StringBuilder();
            foreach (var t in cellEl.Descendants(MainNs + "t"))
                sb.Append(t.Value);
            return sb.ToString().Trim();
        }

        var rawVal = cellEl.Element(MainNs + "v")?.Value ?? string.Empty;
        if (type == "s")
        {
            if (int.TryParse(rawVal, out var idx) && idx >= 0 && idx < sharedStrings.Count)
                return sharedStrings[idx].Trim();
            return string.Empty;
        }

        if (type == "b")
            return rawVal == "1" ? "TRUE" : "FALSE";

        if (type == "str" || type == "e")
            return rawVal.Trim();

        // Numeric (default) — check if style indicates an Excel serial date
        if (!string.IsNullOrWhiteSpace(rawVal) &&
            int.TryParse(cellEl.Attribute("s")?.Value, out var styleIdx) &&
            dateStyleIndices.Contains(styleIdx) &&
            double.TryParse(rawVal, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial) &&
            serial >= 1 && serial <= 2958465)
        {
            // Use integer day portion to avoid fractional-time timezone/rounding shifts
            var wholeDays = Math.Floor(serial);
            var dt = use1904DateSystem
                ? new DateTime(1904, 1, 1).AddDays(wholeDays)
                : DateTime.FromOADate(wholeDays);
            return dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        return rawVal.Trim();
    }

    private static int ParseColumnIndexFromCellRef(string cellRef)
    {
        int col = 0;
        bool hasLetter = false;
        foreach (char c in cellRef)
        {
            if (char.IsLetter(c))
            {
                hasLetter = true;
                col = col * 26 + (char.ToUpperInvariant(c) - 'A' + 1);
            }
            else
            {
                break;
            }
        }
        return hasLetter ? col - 1 : -1;
    }

    private static bool LooksLikeDateFormatCode(string formatCode)
    {
        if (string.IsNullOrWhiteSpace(formatCode))
            return false;
        var lower = formatCode.ToLowerInvariant();
        // Strip quoted literals and bracketed colors/locales
        var sb = new StringBuilder();
        bool inQuote = false;
        bool inBracket = false;
        foreach (char c in lower)
        {
            if (c == '"') { inQuote = !inQuote; continue; }
            if (c == '[') { inBracket = true; continue; }
            if (c == ']') { inBracket = false; continue; }
            if (!inQuote && !inBracket) sb.Append(c);
        }
        var cleaned = sb.ToString();
        return (cleaned.Contains("yy") && cleaned.Contains("m")) ||
               (cleaned.Contains("dd") && cleaned.Contains("mm"));
    }

    private static BankWorkbookData ReadDelimited(
        string fileName,
        byte[] contentBytes,
        char? forcedDelimiter,
        string formatLabel)
    {
        var text = DecodeText(contentBytes);
        var lines = SplitLogicalLines(text);
        if (lines.Count == 0)
            throw new InvalidDataException("Delimited bank statement contains no rows.");

        char delimiter = forcedDelimiter ?? DetectDelimiter(lines);
        var rows = new List<BankSheetRow>();

        bool isTruncated = false;
        for (int i = 0; i < lines.Count; i++)
        {
            var rawLine = lines[i];
            if (string.IsNullOrWhiteSpace(rawLine))
                continue;

            var cells = ParseDelimitedLine(rawLine, delimiter);
            while (cells.Count > 0 && string.IsNullOrWhiteSpace(cells[^1]))
                cells.RemoveAt(cells.Count - 1);

            if (cells.Count == 0)
                continue;

            if (rows.Count >= MaxRowsPerSheet)
            {
                isTruncated = true;
                break;
            }

            rows.Add(new BankSheetRow(i + 1, cells));
        }

        var sheetName = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrWhiteSpace(sheetName))
            sheetName = "Sheet1";

        return new BankWorkbookData(fileName, formatLabel, new[] { new BankSheetGrid(sheetName, rows) { IsTruncated = isTruncated } });
    }

    private static string DecodeText(byte[] bytes)
    {
        // Strip UTF-8 BOM if present
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        return Encoding.UTF8.GetString(bytes);
    }

    private static List<string> SplitLogicalLines(string text)
    {
        var lines = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"')
            {
                inQuotes = !inQuotes;
                current.Append(c);
            }
            else if (!inQuotes && (c == '\r' || c == '\n'))
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
                lines.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0)
            lines.Add(current.ToString());

        return lines;
    }

    private static char DetectDelimiter(IReadOnlyList<string> lines)
    {
        char[] candidates = { ';', ',', '\t' };
        var sample = lines.Where(l => !string.IsNullOrWhiteSpace(l)).Take(20).ToList();
        char best = ';';
        int bestScore = -1;

        foreach (char delim in candidates)
        {
            int score = 0;
            foreach (var line in sample)
            {
                int count = ParseDelimitedLine(line, delim).Count;
                if (count >= 3)
                    score += count;
            }
            if (score > bestScore)
            {
                bestScore = score;
                best = delim;
            }
        }

        return best;
    }

    private static List<string> ParseDelimitedLine(string line, char delimiter)
    {
        var cells = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    current.Append(c);
                }
            }
            else
            {
                if (c == '"')
                {
                    inQuotes = true;
                }
                else if (c == delimiter)
                {
                    cells.Add(current.ToString().Trim());
                    current.Clear();
                    if (cells.Count >= MaxColumnsPerRow - 1)
                        break;
                }
                else
                {
                    current.Append(c);
                }
            }
        }

        cells.Add(current.ToString().Trim());
        return cells;
    }
}

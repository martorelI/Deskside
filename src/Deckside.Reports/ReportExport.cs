using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using Deckside.Core;
using Deckside.Core.Localization;
using Deckside.Core.Reports;

namespace Deckside.Reports;

/// <summary>
/// Writes a <see cref="DomainReport"/> as an Excel workbook (a summary sheet plus one sheet per table, with
/// filters, frozen header and real dates) or as CSV files (one per table, UTF-8 with BOM so Excel reads the
/// accents). The files contain personal data: they go to the Reports folder, which is never committed.
/// </summary>
public static class ReportExport
{
    private const string DateFormat = "yyyy-mm-dd hh:mm";
    private static readonly XLColor HeaderFill = XLColor.FromArgb(0x1E, 0x6B, 0xB8);

    /// <summary>Base file name, e.g. <c>Deckside-Report_20261201-0930</c> (local time).</summary>
    public static string BaseName(DomainReport report) =>
        "Deckside-Report_" + report.GeneratedUtc.ToLocalTime().ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);

    public static void WriteExcel(DomainReport report, string path, Translator t)
    {
        using var book = new XLWorkbook();
        WriteSummary(book.AddWorksheet(SheetName(t.T("Summary"), [])), report, t);
        var used = new List<string> { t.T("Summary") };
        foreach (var table in report.Tables)
        {
            var sheet = book.AddWorksheet(SheetName(table.Title, used));
            used.Add(sheet.Name);
            WriteTable(sheet, table, t);
        }

        book.Properties.Author = report.Operator;
        book.Properties.Title = t.T("Domain report");
        book.Properties.Company = AppInfo.Name;
        book.SaveAs(path);
    }

    /// <summary>Writes one CSV per table into <paramref name="folder"/> and returns the paths.</summary>
    public static IReadOnlyList<string> WriteCsv(DomainReport report, string folder, Translator t)
    {
        System.IO.Directory.CreateDirectory(folder);
        var files = new List<string>();
        foreach (var table in report.Tables)
        {
            var path = Path.Combine(folder, table.Code.ToLowerInvariant() + ".csv");
            var sb = new StringBuilder();
            sb.AppendJoin(',', table.Columns.Select(c => Csv(c.Title))).Append("\r\n");
            foreach (var row in table.Rows)
            {
                sb.AppendJoin(',', row.Select((v, i) => Csv(Text(v, table.Columns[i].Kind, t)))).Append("\r\n");
            }

            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            files.Add(path);
        }

        return files;
    }

    /// <summary>Value as text (CSV, screen): local dates, Yes/No, numbers in invariant format.</summary>
    public static string Text(object? value, ColumnKind kind, Translator t) => value switch
    {
        null => "",
        DateTimeOffset d => d.ToLocalTime().ToString(kind == ColumnKind.Date ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
        bool b => b ? t.T("Yes") : t.T("No"),
        int n => n.ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };

    /// <summary>
    /// Quotes a CSV field. Values that a spreadsheet would run as a formula (= + - @ at the start) get an
    /// apostrophe: directory data such as a description must never become a formula.
    /// </summary>
    public static string Csv(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            value = "'" + value;
        }

        return value.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value;
    }

    private static void WriteSummary(IXLWorksheet sheet, DomainReport report, Translator t)
    {
        sheet.Cell(1, 1).Value = t.T("Domain report");
        sheet.Cell(1, 1).Style.Font.SetBold().Font.SetFontSize(16);
        var rows = new List<(string, XLCellValue)>
        {
            (t.T("Generated"), report.GeneratedUtc.ToLocalTime().DateTime),
            (t.T("Server"), report.Server),
            (t.T("Operator"), report.Operator),
            (t.T("Base OU"), report.BaseOu),
            (t.T("Excluded OUs"), report.ExcludedOus.Count == 0 ? t.T("(none)") : string.Join("\n", report.ExcludedOus)),
            (t.T("Users read"), report.UsersRead),
            (t.T("Computers read"), report.ComputersRead),
            (t.T("Objects in excluded OUs"), report.ExcludedObjects),
        };
        var r = 3;
        foreach (var (label, value) in rows)
        {
            sheet.Cell(r, 1).Value = label;
            sheet.Cell(r, 1).Style.Font.SetBold();
            sheet.Cell(r, 2).Value = value;
            sheet.Cell(r, 2).Style.Alignment.SetWrapText(true).Alignment.SetVertical(XLAlignmentVerticalValues.Top).Alignment.SetHorizontal(XLAlignmentHorizontalValues.Left);
            r++;
        }

        sheet.Cell(3, 2).Style.NumberFormat.Format = DateFormat;
        r++;
        sheet.Cell(r, 1).Value = t.T("Table");
        sheet.Cell(r, 2).Value = t.T("Rows");
        StyleHeader(sheet.Range(r, 1, r, 2));
        foreach (var table in report.Tables)
        {
            r++;
            sheet.Cell(r, 1).Value = table.Title;
            sheet.Cell(r, 2).Value = table.Count;
        }

        sheet.Column(1).Width = 34;
        sheet.Column(2).Width = 80;
    }

    private static void WriteTable(IXLWorksheet sheet, ReportTable table, Translator t)
    {
        for (var c = 0; c < table.Columns.Count; c++)
        {
            sheet.Cell(1, c + 1).Value = table.Columns[c].Title;
        }

        StyleHeader(sheet.Range(1, 1, 1, table.Columns.Count));
        for (var r = 0; r < table.Rows.Count; r++)
        {
            for (var c = 0; c < table.Columns.Count; c++)
            {
                var cell = sheet.Cell(r + 2, c + 1);
                var kind = table.Columns[c].Kind;
                switch (table.Rows[r][c])
                {
                    case null:
                        break;
                    case DateTimeOffset d:
                        cell.Value = d.ToLocalTime().DateTime;
                        cell.Style.NumberFormat.Format = kind == ColumnKind.Date ? "yyyy-mm-dd" : DateFormat;
                        break;
                    case int n:
                        cell.Value = n;
                        break;
                    case bool b:
                        cell.Value = b ? t.T("Yes") : t.T("No");
                        break;
                    default:
                        // Always a text value, never a formula, whatever the directory contains.
                        cell.Value = Convert.ToString(table.Rows[r][c], CultureInfo.InvariantCulture) ?? "";
                        break;
                }
            }
        }

        sheet.SheetView.FreezeRows(1);
        sheet.Range(1, 1, Math.Max(1, table.Rows.Count + 1), table.Columns.Count).SetAutoFilter();
        for (var c = 0; c < table.Columns.Count; c++)
        {
            // Width from the text length (no font measuring, so it works the same on every machine).
            var longest = table.Rows.Select(row => Text(row[c], table.Columns[c].Kind, t).Length).DefaultIfEmpty(0).Max();
            sheet.Column(c + 1).Width = Math.Clamp(Math.Max(longest, table.Columns[c].Title.Length) + 3, 8, 60);
        }
    }

    private static void StyleHeader(IXLRange range)
    {
        range.Style.Font.SetBold().Font.SetFontColor(XLColor.White).Fill.SetBackgroundColor(HeaderFill);
    }

    /// <summary>Excel sheet names: at most 31 characters, none of <c>[]:*?/\</c>, unique.</summary>
    internal static string SheetName(string title, IReadOnlyList<string> used)
    {
        var clean = new string([.. title.Select(ch => ch is '[' or ']' or ':' or '*' or '?' or '/' or '\\' ? '-' : ch)]).Trim();
        var name = clean.Length > 31 ? clean[..31].TrimEnd() : clean;
        var n = 2;
        while (used.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            var suffix = " " + n.ToString(CultureInfo.InvariantCulture);
            name = (clean.Length > 31 - suffix.Length ? clean[..(31 - suffix.Length)] : clean) + suffix;
            n++;
        }

        return name;
    }
}

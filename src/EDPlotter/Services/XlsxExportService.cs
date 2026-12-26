using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;

namespace EDPlotter.Services;

public static class XlsxExportService
{
    private static readonly XNamespace MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace OfficeRelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PackageRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";

    public static void Save(string path, string sheetName, IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<object?>> rows)
    {
        var safeSheetName = new string(sheetName.Where(character => !"[]:*?/\\".Contains(character)).Take(31).ToArray());
        if (string.IsNullOrWhiteSpace(safeSheetName)) safeSheetName = "Export";

        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        WriteXml(archive, "[Content_Types].xml", new XDocument(
            new XElement("Types", new XAttribute("xmlns", "http://schemas.openxmlformats.org/package/2006/content-types"),
                new XElement("Default", new XAttribute("Extension", "rels"), new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
                new XElement("Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
                new XElement("Override", new XAttribute("PartName", "/xl/workbook.xml"), new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml")),
                new XElement("Override", new XAttribute("PartName", "/xl/worksheets/sheet1.xml"), new XAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml")))));

        WriteXml(archive, "_rels/.rels", new XDocument(
            new XElement(PackageRelNs + "Relationships",
                new XElement(PackageRelNs + "Relationship", new XAttribute("Id", "rId1"),
                    new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument"),
                    new XAttribute("Target", "xl/workbook.xml")))));

        WriteXml(archive, "xl/workbook.xml", new XDocument(
            new XElement(MainNs + "workbook", new XAttribute(XNamespace.Xmlns + "r", OfficeRelNs),
                new XElement(MainNs + "sheets",
                    new XElement(MainNs + "sheet", new XAttribute("name", safeSheetName), new XAttribute("sheetId", "1"), new XAttribute(OfficeRelNs + "id", "rId1"))))));

        WriteXml(archive, "xl/_rels/workbook.xml.rels", new XDocument(
            new XElement(PackageRelNs + "Relationships",
                new XElement(PackageRelNs + "Relationship", new XAttribute("Id", "rId1"),
                    new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet"),
                    new XAttribute("Target", "worksheets/sheet1.xml")))));

        var sheetRows = new List<XElement> { MakeRow(1, headers.Cast<object?>().ToArray()) };
        var rowNumber = 2;
        foreach (var row in rows)
        {
            sheetRows.Add(MakeRow(rowNumber++, row));
        }

        var lastCell = $"{ColumnName(headers.Count)}{rowNumber - 1}";
        var sheet = new XElement(MainNs + "worksheet",
            new XElement(MainNs + "sheetViews",
                new XElement(MainNs + "sheetView", new XAttribute("workbookViewId", "0"),
                    new XElement(MainNs + "pane", new XAttribute("ySplit", "1"), new XAttribute("topLeftCell", "A2"), new XAttribute("activePane", "bottomLeft"), new XAttribute("state", "frozen")))),
            new XElement(MainNs + "sheetFormatPr", new XAttribute("defaultRowHeight", "15")),
            new XElement(MainNs + "sheetData", sheetRows),
            new XElement(MainNs + "autoFilter", new XAttribute("ref", $"A1:{lastCell}")));
        WriteXml(archive, "xl/worksheets/sheet1.xml", new XDocument(sheet));
    }

    private static XElement MakeRow(int rowNumber, IReadOnlyList<object?> values) =>
        new(MainNs + "row", new XAttribute("r", rowNumber),
            values.Select((value, index) => MakeCell($"{ColumnName(index + 1)}{rowNumber}", value)));

    private static XElement MakeCell(string reference, object? value)
    {
        if (value is bool boolean)
        {
            return new XElement(MainNs + "c", new XAttribute("r", reference), new XAttribute("t", "b"), new XElement(MainNs + "v", boolean ? "1" : "0"));
        }

        if (value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal)
        {
            return new XElement(MainNs + "c", new XAttribute("r", reference), new XAttribute("t", "n"),
                new XElement(MainNs + "v", Convert.ToString(value, CultureInfo.InvariantCulture)));
        }

        var text = value switch
        {
            null => string.Empty,
            DateTime dateTime => dateTime.ToString("O", CultureInfo.InvariantCulture),
            DateTimeOffset dateTimeOffset => dateTimeOffset.ToString("O", CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
        };
        return new XElement(MainNs + "c", new XAttribute("r", reference), new XAttribute("t", "inlineStr"),
            new XElement(MainNs + "is", new XElement(MainNs + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), text)));
    }

    private static string ColumnName(int column)
    {
        var name = string.Empty;
        while (column > 0)
        {
            column--;
            name = (char)('A' + column % 26) + name;
            column /= 26;
        }
        return name;
    }

    private static void WriteXml(ZipArchive archive, string name, XDocument document)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        document.Save(stream);
    }
}

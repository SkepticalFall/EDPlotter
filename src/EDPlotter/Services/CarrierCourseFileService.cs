using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml.Linq;
using EDPlotter.Models;

namespace EDPlotter.Services;

public static class CarrierCourseFileService
{
    private static readonly string[] SystemHeaders = ["system", "systemname", "starsystem", "waypoint", "destination", "name"];

    public static IReadOnlyList<TargetItem> Load(string path)
    {
        var rows = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".csv" => ReadCsv(path),
            ".xlsx" => ReadXlsx(path),
            _ => throw new InvalidDataException("Choose an .xlsx or .csv course file.")
        };

        return ToTargets(rows);
    }

    private static List<List<string>> ReadCsv(string path)
    {
        var content = File.ReadAllText(path);
        var firstLine = content.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None).FirstOrDefault(line => !string.IsNullOrWhiteSpace(line)) ?? string.Empty;
        var delimiter = new[] { ',', ';', '\t' }.OrderByDescending(candidate => firstLine.Count(character => character == candidate)).First();
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new System.Text.StringBuilder();
        var quoted = false;

        for (var index = 0; index < content.Length; index++)
        {
            var character = content[index];
            if (character == '"')
            {
                if (quoted && index + 1 < content.Length && content[index + 1] == '"')
                {
                    field.Append('"');
                    index++;
                }
                else
                {
                    quoted = !quoted;
                }
            }
            else if (!quoted && character == delimiter)
            {
                row.Add(field.ToString().Trim());
                field.Clear();
            }
            else if (!quoted && (character == '\r' || character == '\n'))
            {
                row.Add(field.ToString().Trim());
                field.Clear();
                if (row.Any(value => value.Length > 0)) rows.Add(row);
                row = [];
                if (character == '\r' && index + 1 < content.Length && content[index + 1] == '\n') index++;
            }
            else
            {
                field.Append(character);
            }
        }

        row.Add(field.ToString().Trim());
        if (row.Any(value => value.Length > 0)) rows.Add(row);
        return rows;
    }

    private static List<List<string>> ReadXlsx(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        var sharedStrings = new List<string>();
        var sharedEntry = archive.GetEntry("xl/sharedStrings.xml");
        if (sharedEntry is not null)
        {
            using var stream = sharedEntry.Open();
            var document = XDocument.Load(stream);
            sharedStrings.AddRange(document.Root?.Elements().Select(item => string.Concat(item.Descendants().Where(element => element.Name.LocalName == "t").Select(element => element.Value))) ?? []);
        }

        var sheet = archive.GetEntry("xl/worksheets/sheet1.xml") ?? throw new InvalidDataException("The workbook does not contain a first worksheet.");
        using var sheetStream = sheet.Open();
        var sheetDocument = XDocument.Load(sheetStream);
        var rows = new List<List<string>>();
        foreach (var rowElement in sheetDocument.Descendants().Where(element => element.Name.LocalName == "row"))
        {
            var cells = new SortedDictionary<int, string>();
            foreach (var cell in rowElement.Elements().Where(element => element.Name.LocalName == "c"))
            {
                var reference = (string?)cell.Attribute("r") ?? string.Empty;
                var column = ColumnIndex(reference);
                if (column < 0) continue;
                var type = (string?)cell.Attribute("t");
                var value = cell.Elements().FirstOrDefault(element => element.Name.LocalName == "v")?.Value ?? string.Empty;
                if (type == "s" && int.TryParse(value, out var sharedIndex) && sharedIndex >= 0 && sharedIndex < sharedStrings.Count)
                    value = sharedStrings[sharedIndex];
                else if (type == "inlineStr")
                    value = string.Concat(cell.Descendants().Where(element => element.Name.LocalName == "t").Select(element => element.Value));
                cells[column] = value.Trim();
            }

            if (cells.Count > 0)
            {
                var row = Enumerable.Repeat(string.Empty, cells.Keys.Max() + 1).ToList();
                foreach (var cell in cells) row[cell.Key] = cell.Value;
                rows.Add(row);
            }
        }

        return rows;
    }

    private static IReadOnlyList<TargetItem> ToTargets(List<List<string>> rows)
    {
        if (rows.Count == 0) return [];
        var headers = rows[0].Select(Normalize).ToList();
        var systemColumn = FindColumn(headers, SystemHeaders);
        var hasHeader = systemColumn >= 0;
        if (!hasHeader) systemColumn = 0;
        var dataRows = hasHeader ? rows.Skip(1) : rows;
        var targets = new List<TargetItem>();

        foreach (var row in dataRows)
        {
            var system = Get(row, systemColumn);
            if (string.IsNullOrWhiteSpace(system) || Normalize(system) is "system" or "starsystem" or "waypoint") continue;

            var target = new TargetItem { Number = targets.Count + 1, System = system };
            if (hasHeader)
            {
                target.Note = GetByHeader(row, headers, "note", "notes", "comment");
                target.DistanceJumped = Number(GetByHeader(row, headers, "distancejumped", "distance", "distancefromprevious", "distancefromlast"));
                target.DistanceLeft = Number(GetByHeader(row, headers, "distanceleft", "remainingdistance"));
                target.FuelRemaining = Number(GetByHeader(row, headers, "fuelremaining", "fuel"));
                target.FuelUsed = Number(GetByHeader(row, headers, "fuelused"));
                target.EstimatedJumps = Integer(GetByHeader(row, headers, "estimatedjumps", "jumps"));
                target.Completed = Bool(GetByHeader(row, headers, "completed", "done"));
            }
            targets.Add(target);
        }

        return targets;
    }

    private static string GetByHeader(IReadOnlyList<string> row, IReadOnlyList<string> headers, params string[] aliases) =>
        Get(row, FindColumn(headers, aliases.Select(Normalize).ToArray()));

    private static int FindColumn(IReadOnlyList<string> headers, params string[] aliases) =>
        headers.Select((header, index) => (header, index)).Where(item => aliases.Contains(item.header)).Select(item => item.index).DefaultIfEmpty(-1).First();

    private static string Get(IReadOnlyList<string> row, int index) => index >= 0 && index < row.Count ? row[index].Trim() : string.Empty;

    private static string Normalize(string value) => new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static double? Number(string value) => double.TryParse(value, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static int? Integer(string value) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static bool Bool(string value) => value.Equals("true", StringComparison.OrdinalIgnoreCase) || value.Equals("yes", StringComparison.OrdinalIgnoreCase) || value == "1";

    private static int ColumnIndex(string reference)
    {
        var result = 0;
        var count = 0;
        foreach (var character in reference)
        {
            if (!char.IsLetter(character)) break;
            result = result * 26 + char.ToUpperInvariant(character) - 'A' + 1;
            count++;
        }
        return count == 0 ? -1 : result - 1;
    }
}

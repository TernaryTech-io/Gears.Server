using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Gears.Connectors.GoogleDrive.Testing;

/// <summary>A cell kept by <see cref="FakeGoogleDrive"/>: its value, and how a number in it is shown.</summary>
/// <param name="Value">Text, a number (a date's serial number too), true or false, or null.</param>
/// <param name="Type">The number format's type: <c>DATE</c>, <c>CURRENCY</c>.</param>
/// <param name="Pattern">The number format's pattern.</param>
public sealed record FakeCell(object? Value, string? Type = null, string? Pattern = null);

/// <summary>A sheet kept by <see cref="FakeGoogleDrive"/>.</summary>
public sealed class FakeSheet
{
    /// <summary>Its id.</summary>
    public required int Id { get; init; }

    /// <summary>Its name.</summary>
    public required string Title { get; set; }

    /// <summary>Its rows from the first, each with its cells from the first column.</summary>
    public List<List<FakeCell>> Rows { get; } = [];

    /// <summary>How many rows its grid has.</summary>
    public int RowCount { get; set; } = 1000;

    /// <summary>How many rows at the top are frozen.</summary>
    public int Frozen { get; set; }

    /// <summary>The values, by row: what a test compares.</summary>
    public object?[][] Values => [.. Rows.Select(r => r.Select(c => c.Value).ToArray())];

    /// <summary>Adds a row of cells, or of values with no format.</summary>
    public FakeSheet Row(params object?[] cells)
    {
        Rows.Add([.. cells.Select(c => c as FakeCell ?? new FakeCell(c is int number ? (double)number : c))]);
        return this;
    }
}

// The Sheets API (v4): the part the connector uses. Every batch is applied whole, or not at all.
public sealed partial class FakeGoogleDrive
{
    private const string SpreadsheetType = "application/vnd.google-apps.spreadsheet";

    private readonly Dictionary<string, List<FakeSheet>> _spreadsheets = new(StringComparer.Ordinal);

    /// <summary>Makes a spreadsheet with a sheet, returning its id. Its other sheets are added with <see cref="AddSheet"/>.</summary>
    public string AddSpreadsheet(string parent, string name, string sheet = "Sheet1")
    {
        var id = AddGoogleFile(parent, name, SpreadsheetType);
        lock (_lock)
            _spreadsheets[id] = [new FakeSheet { Id = 0, Title = sheet }];
        return id;
    }

    /// <summary>Adds a sheet to a spreadsheet.</summary>
    public FakeSheet AddSheet(string spreadsheet, string title)
    {
        lock (_lock)
        {
            var sheet = new FakeSheet { Id = 1000 + ++_next, Title = title };
            SheetsOf(spreadsheet).Add(sheet);
            return sheet;
        }
    }

    /// <summary>A spreadsheet's sheet.</summary>
    public FakeSheet Sheet(string spreadsheet, string? title = null)
    {
        lock (_lock)
            return SheetsOf(spreadsheet).First(s => title is null || s.Title == title);
    }

    /// <summary>A spreadsheet's sheets' names, in order.</summary>
    public IReadOnlyList<string> SheetNames(string spreadsheet)
    {
        lock (_lock)
            return [.. SheetsOf(spreadsheet).Select(s => s.Title)];
    }

    private List<FakeSheet> SheetsOf(string id)
    {
        var file = Find(id);
        if (file.MimeType != SpreadsheetType)
            throw new FakeDriveError(HttpStatusCode.BadRequest, "FAILED_PRECONDITION", "This operation is not supported for this document");
        // One made through Drive starts with a blank sheet.
        if (!_spreadsheets.TryGetValue(id, out var sheets))
            _spreadsheets[id] = sheets = [new FakeSheet { Id = 0, Title = "Sheet1" }];
        return sheets;
    }

    private HttpResponseMessage Spreadsheets(string method, string path, System.Collections.Specialized.NameValueCollection query, byte[] body)
    {
        var parts = path["/v4/spreadsheets/".Length..].Split('/');
        if (method == "GET" && parts.Length == 1)
            return Json(SpreadsheetJson(SheetsOf(parts[0]), query.GetValues("ranges") ?? []));
        if (method == "GET" && parts is [var id, "values", var range])
        {
            var (sheet, from, to, column) = Range(SheetsOf(id), Uri.UnescapeDataString(range));
            if (from != 0 || to != int.MaxValue || column is not null)
                throw new FakeDriveError(HttpStatusCode.BadRequest, "INVALID_ARGUMENT", "The fake reads whole sheets.");
            var rows = sheet.Rows.Select(r => Trimmed(r).Select(c => JsonSerializer.SerializeToNode(c.Value ?? "")).ToArray()).ToList();
            while (rows.Count > 0 && rows[^1].Length == 0)
                rows.RemoveAt(rows.Count - 1);
            var json = new JsonObject { ["range"] = range, ["majorDimension"] = "ROWS" };
            if (rows.Count > 0)
                json["values"] = new JsonArray([.. rows.Select(r => new JsonArray(r))]);
            return Json(json);
        }
        if (method == "POST" && parts is [var batch] && batch.EndsWith(":batchUpdate", StringComparison.Ordinal))
            return Batch(batch[..^":batchUpdate".Length], JsonNode.Parse(body)!.AsObject());
        return Error(HttpStatusCode.NotFound, "notFound", $"No route {method} {path}.");
    }

    private HttpResponseMessage Batch(string id, JsonObject body)
    {
        // On a copy that's kept once every request has been applied.
        var sheets = SheetsOf(id).Select(Copy).ToList();
        var replies = new JsonArray();
        foreach (var request in body["requests"]!.AsArray())
        {
            var (kind, given) = request!.AsObject().Single();
            replies.Add(Apply(sheets, kind, given!.AsObject()));
        }
        var kept = SheetsOf(id);
        foreach (var sheet in sheets)
            if (kept.FirstOrDefault(s => s.Id == sheet.Id) is { } same)
            {
                same.Title = sheet.Title;
                same.RowCount = sheet.RowCount;
                same.Rows.Clear();
                same.Rows.AddRange(sheet.Rows);
            }
            else
                kept.Add(sheet);
        kept.RemoveAll(s => sheets.All(n => n.Id != s.Id));
        Touch(Find(id));
        var answer = new JsonObject { ["spreadsheetId"] = id, ["replies"] = replies };
        if (body["includeSpreadsheetInResponse"]?.GetValue<bool>() == true)
            answer["updatedSpreadsheet"] = SpreadsheetJson(kept, [.. body["responseRanges"]?.AsArray().Select(r => r!.GetValue<string>()) ?? []]);
        return Json(answer);
    }

    private static FakeSheet Copy(FakeSheet sheet)
    {
        var copy = new FakeSheet { Id = sheet.Id, Title = sheet.Title, RowCount = sheet.RowCount, Frozen = sheet.Frozen };
        copy.Rows.AddRange(sheet.Rows.Select(r => r.ToList()));
        return copy;
    }

    private JsonNode Apply(List<FakeSheet> sheets, string kind, JsonObject request)
    {
        FakeSheet Of(JsonNode? sheetId) => sheets.FirstOrDefault(s => s.Id == sheetId!.GetValue<int>())
            ?? throw new FakeDriveError(HttpStatusCode.BadRequest, "INVALID_ARGUMENT", $"No grid with id: {sheetId}");
        switch (kind)
        {
            case "addSheet":
            {
                var title = request["properties"]!["title"]!.GetValue<string>();
                if (sheets.Any(s => string.Equals(s.Title, title, StringComparison.OrdinalIgnoreCase)))
                    throw new FakeDriveError(HttpStatusCode.BadRequest, "INVALID_ARGUMENT", $"A sheet with the name \"{title}\" already exists. Please enter another name.");
                var sheet = new FakeSheet { Id = 1000 + ++_next, Title = title };
                sheets.Add(sheet);
                return new JsonObject { ["addSheet"] = new JsonObject { ["properties"] = Properties(sheet) } };
            }
            case "deleteSheet":
                if (sheets.Count == 1)
                    throw new FakeDriveError(HttpStatusCode.BadRequest, "INVALID_ARGUMENT", "You can't remove all the sheets in a document.");
                sheets.Remove(Of(request["sheetId"]));
                break;
            case "updateSheetProperties":
                Of(request["properties"]!["sheetId"]).Title = request["properties"]!["title"]!.GetValue<string>();
                break;
            case "appendDimension":
                Of(request["sheetId"]).RowCount += request["length"]!.GetValue<int>();
                break;
            case "appendCells":
            {
                var sheet = Of(request["sheetId"]);
                while (sheet.Rows.Count > 0 && sheet.Rows[^1].All(c => c.Value is null))
                    sheet.Rows.RemoveAt(sheet.Rows.Count - 1);
                foreach (var row in request["rows"]!.AsArray())
                {
                    sheet.Rows.Add([]);
                    Write(sheet, sheet.Rows.Count - 1, 0, row!, request["fields"]!.GetValue<string>());
                }
                sheet.RowCount = Math.Max(sheet.RowCount, sheet.Rows.Count);
                break;
            }
            case "updateCells" when request["range"] is { } range:
            {
                var sheet = Of(range["sheetId"]);
                for (var row = range["startRowIndex"]?.GetValue<int>() ?? 0; row < sheet.Rows.Count; row++)
                    sheet.Rows[row] = [.. sheet.Rows[row].Select(c => c with { Value = null })];
                break;
            }
            case "updateCells":
            {
                var start = request["start"]!;
                var sheet = Of(start["sheetId"]);
                var index = start["rowIndex"]!.GetValue<int>();
                if (index >= sheet.RowCount)
                    throw new FakeDriveError(HttpStatusCode.BadRequest, "INVALID_ARGUMENT", $"Attempting to write row: {index}, beyond the last row of: {sheet.RowCount - 1}");
                foreach (var row in request["rows"]!.AsArray())
                    Write(sheet, index++, start["columnIndex"]!.GetValue<int>(), row!, request["fields"]!.GetValue<string>());
                break;
            }
            case "deleteDimension":
            {
                var range = request["range"]!;
                var sheet = Of(range["sheetId"]);
                int from = range["startIndex"]!.GetValue<int>(), to = range["endIndex"]!.GetValue<int>();
                if (range["dimension"]!.GetValue<string>() == "COLUMNS")
                {
                    foreach (var row in sheet.Rows.Where(r => r.Count > from))
                        row.RemoveRange(from, Math.Min(to, row.Count) - from);
                    break;
                }
                if (sheet.RowCount - (to - from) <= sheet.Frozen)
                    throw new FakeDriveError(HttpStatusCode.BadRequest, "INVALID_ARGUMENT", "Sorry, it is not possible to delete all non-frozen rows.");
                sheet.RowCount -= to - from;
                if (from < sheet.Rows.Count)
                    sheet.Rows.RemoveRange(from, Math.Min(to, sheet.Rows.Count) - from);
                break;
            }
            default:
                throw new FakeDriveError(HttpStatusCode.BadRequest, "INVALID_ARGUMENT", $"The fake has no {kind}.");
        }
        return new JsonObject();
    }

    // Only the fields named are written; one named and not given is cleared, as Google does.
    private static void Write(FakeSheet sheet, int row, int column, JsonNode given, string fields)
    {
        while (sheet.Rows.Count <= row)
            sheet.Rows.Add([]);
        foreach (var cell in given["values"]!.AsArray())
        {
            var cells = sheet.Rows[row];
            while (cells.Count <= column)
                cells.Add(new FakeCell(null));
            var now = cells[column];
            if (fields.Contains("userEnteredValue", StringComparison.Ordinal))
                now = now with { Value = cell!["userEnteredValue"] is JsonObject entered ? Entered(entered) : null };
            if (fields.Contains("numberFormat", StringComparison.Ordinal))
                now = now with
                {
                    Type = cell!["userEnteredFormat"]?["numberFormat"]?["type"]?.GetValue<string>(),
                    Pattern = cell["userEnteredFormat"]?["numberFormat"]?["pattern"]?.GetValue<string>()
                };
            cells[column++] = now;
        }
    }

    private static object Entered(JsonObject value) => value.Single() switch
    {
        ("numberValue", var number) => number!.GetValue<double>(),
        ("boolValue", var flag) => flag!.GetValue<bool>(),
        ("stringValue", var text) => text!.GetValue<string>(),
        var (kind, _) => throw new FakeDriveError(HttpStatusCode.BadRequest, "INVALID_ARGUMENT", $"The fake has no {kind}.")
    };

    private static JsonObject SpreadsheetJson(List<FakeSheet> sheets, string[] ranges)
    {
        if (ranges.Length == 0)
            return new JsonObject { ["sheets"] = new JsonArray([.. sheets.Select(s => (JsonNode)new JsonObject { ["properties"] = Properties(s) })]) };
        var found = new JsonArray();
        foreach (var text in ranges)
        {
            var (sheet, from, to, column) = Range(sheets, text);
            if (from >= sheet.RowCount)
                throw new FakeDriveError(HttpStatusCode.BadRequest, "INVALID_ARGUMENT", $"Range ({text}) exceeds grid limits. Max rows: {sheet.RowCount}, max columns: 26");
            var rows = sheet.Rows.Skip(from).Take(to == int.MaxValue ? int.MaxValue : to - from + 1)
                .Select(r => column is { } only ? r.Skip(only).Take(1) : r)
                .Select(r => (JsonNode)new JsonObject { ["values"] = new JsonArray([.. r.Select(c => (JsonNode)CellJson(c))]) });
            var data = new JsonObject { ["rowData"] = new JsonArray([.. rows]) };
            if (from > 0)
                data["startRow"] = from;
            found.Add(new JsonObject { ["properties"] = Properties(sheet), ["data"] = new JsonArray(data) });
        }
        return new JsonObject { ["sheets"] = found };
    }

    private static JsonObject CellJson(FakeCell cell)
    {
        var json = new JsonObject();
        if (cell.Value is not null)
        {
            json["formattedValue"] = Convert.ToString(cell.Value, CultureInfo.InvariantCulture);
            json["effectiveValue"] = new JsonObject
            {
                [cell.Value switch { double => "numberValue", bool => "boolValue", _ => "stringValue" }] = JsonSerializer.SerializeToNode(cell.Value)
            };
        }
        if (cell.Type is not null)
            json["effectiveFormat"] = new JsonObject { ["numberFormat"] = new JsonObject { ["type"] = cell.Type, ["pattern"] = cell.Pattern } };
        return json;
    }

    private static JsonObject Properties(FakeSheet sheet) => new()
    {
        ["sheetId"] = sheet.Id,
        ["title"] = sheet.Title,
        ["sheetType"] = "GRID",
        ["gridProperties"] = new JsonObject { ["rowCount"] = sheet.RowCount, ["columnCount"] = 26, ["frozenRowCount"] = sheet.Frozen }
    };

    private static IEnumerable<FakeCell> Trimmed(List<FakeCell> row) => row.Take(row.FindLastIndex(c => c.Value is not null) + 1);

    /// <summary>A range the connector asks for: <c>'S'</c>, <c>'S'!1:101</c> or <c>'S'!B:B</c>.</summary>
    private static (FakeSheet Sheet, int From, int To, int? Column) Range(List<FakeSheet> sheets, string text)
    {
        var range = SheetRange().Match(text);
        var sheet = range.Success ? sheets.FirstOrDefault(s => string.Equals(s.Title, range.Groups["sheet"].Value.Replace("''", "'"), StringComparison.OrdinalIgnoreCase)) : null;
        if (sheet is null)
            throw new FakeDriveError(HttpStatusCode.BadRequest, "INVALID_ARGUMENT", $"Unable to parse range: {text}");
        return range.Groups["from"].Success ? (sheet, int.Parse(range.Groups["from"].Value) - 1, int.Parse(range.Groups["to"].Value) - 1, null)
            : (sheet, 0, int.MaxValue, range.Groups["column"].Success ? range.Groups["column"].Value.Aggregate(0, (n, c) => n * 26 + c - 'A' + 1) - 1 : null);
    }

    [GeneratedRegex("^'(?<sheet>(?:[^']|'')*)'(?:!(?:(?<from>\\d+):(?<to>\\d+)|(?<column>[A-Z]+):[A-Z]+))?$")]
    private static partial Regex SheetRange();
}

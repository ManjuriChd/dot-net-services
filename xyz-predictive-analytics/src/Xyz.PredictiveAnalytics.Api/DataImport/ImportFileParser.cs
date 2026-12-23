using System.Globalization;
using System.Text;

namespace Xyz.PredictiveAnalytics.Api.DataImport;

public readonly record struct ImportRow(
    int LineNumber,
    string PlantCode,
    string AssetCode,
    string SensorTag,
    string? Unit,
    DateTimeOffset Timestamp,
    double Value,
    string QualityCode);

public sealed record ImportError(int Line, string Message);

public sealed record ParseResult(
    IReadOnlyList<ImportRow> Rows,
    int RowsRead,
    int RowsRejected,
    IReadOnlyList<ImportError> Errors,
    string? FatalError);

/// <summary>
/// Reads a CSV upload into normalized rows.
/// CSV: comma-separated, header row, double-quoted fields allowed.
/// </summary>
public static class ImportFileParser
{
    public static readonly IReadOnlyList<string> RequiredColumns =
        ["plant_code", "asset_code", "sensor_tag", "timestamp_utc", "value"];

    public static readonly IReadOnlyList<string> QualityCodes = ["good", "bad", "uncertain"];

    private const int MaxCodeLength = 100;
    private const int MaxUnitLength = 32;

    public static ParseResult Parse(TextReader reader, string fileType, int maxErrors)
    {
        if (!string.Equals(fileType, ImportFileTypes.Csv, StringComparison.OrdinalIgnoreCase))
        {
            return Fatal("Only .csv files can be imported.");
        }

        const char delimiter = ',';

        var rows = new List<ImportRow>();
        var errors = new List<ImportError>();
        Dictionary<string, int>? columns = null;
        var lineNumber = 0;
        var rowsRead = 0;
        var rejected = 0;

        while (reader.ReadLine() is { } line)
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var fields = Split(line, delimiter);
            if (columns is null)
            {
                columns = ReadHeader(fields);
                var missing = RequiredColumns.Where(column => !columns.ContainsKey(column)).ToArray();
                if (missing.Length > 0)
                {
                    return Fatal($"Line {lineNumber}: the header is missing {string.Join(", ", missing)}. " +
                                 $"Expected columns: {string.Join(", ", RequiredColumns)}, unit, quality_code.");
                }

                continue;
            }

            rowsRead++;
            if (TryReadRow(fields, columns, lineNumber, out var row, out var error))
            {
                rows.Add(row);
            }
            else
            {
                rejected++;
                if (errors.Count < maxErrors)
                {
                    errors.Add(new ImportError(lineNumber, error));
                }
            }
        }

        return columns is null
            ? Fatal("The file is empty or has no header row.")
            : new ParseResult(rows, rowsRead, rejected, errors, null);
    }

    private static ParseResult Fatal(string message) => new([], 0, 0, [], message);

    private static Dictionary<string, int> ReadHeader(IReadOnlyList<string> fields)
    {
        var columns = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < fields.Count; i++)
        {
            var name = fields[i].Trim().TrimStart('\uFEFF').ToLowerInvariant();
            columns.TryAdd(name, i);
        }

        return columns;
    }

    private static bool TryReadRow(
        IReadOnlyList<string> fields,
        Dictionary<string, int> columns,
        int lineNumber,
        out ImportRow row,
        out string error)
    {
        row = default;

        string Field(string column) =>
            columns.TryGetValue(column, out var index) && index < fields.Count ? fields[index].Trim() : "";

        var plant = Field("plant_code");
        var asset = Field("asset_code");
        var sensor = Field("sensor_tag");
        foreach (var (name, code) in new[] { ("plant_code", plant), ("asset_code", asset), ("sensor_tag", sensor) })
        {
            if (code.Length == 0)
            {
                error = $"{name} is empty.";
                return false;
            }

            if (code.Length > MaxCodeLength)
            {
                error = $"{name} is longer than {MaxCodeLength} characters.";
                return false;
            }
        }

        var timestampText = Field("timestamp_utc");
        if (!DateTimeOffset.TryParse(
                timestampText,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var timestamp))
        {
            error = $"timestamp_utc '{timestampText}' is not a valid date and time.";
            return false;
        }

        var valueText = Field("value");
        if (!double.TryParse(valueText, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            || !double.IsFinite(value))
        {
            error = $"value '{valueText}' is not a number.";
            return false;
        }

        var unit = Field("unit");
        if (unit.Length > MaxUnitLength)
        {
            error = $"unit is longer than {MaxUnitLength} characters.";
            return false;
        }

        var quality = Field("quality_code").ToLowerInvariant();
        if (quality.Length == 0)
        {
            quality = "good";
        }
        else if (!QualityCodes.Contains(quality))
        {
            error = $"quality_code '{quality}' must be one of {string.Join(", ", QualityCodes)}.";
            return false;
        }

        row = new ImportRow(lineNumber, plant, asset, sensor, unit.Length == 0 ? null : unit, timestamp, value, quality);
        error = "";
        return true;
    }

    private static List<string> Split(string line, char delimiter)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else if (c == '"')
                {
                    inQuotes = false;
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == delimiter)
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        fields.Add(current.ToString());
        return fields;
    }
}

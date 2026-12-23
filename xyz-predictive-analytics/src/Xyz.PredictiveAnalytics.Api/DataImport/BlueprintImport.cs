using System.Globalization;
using Npgsql;
using Xyz.PredictiveAnalytics.Api.Auth;

namespace Xyz.PredictiveAnalytics.Api.DataImport;

public sealed record BlueprintImportResult(int RowsRead, int RowsRejected, IReadOnlyList<ImportError> Errors, string? FatalError);

public interface IBlueprintImportService
{
    Task<BlueprintImportResult> ImportAsync(
        Guid userId,
        string role,
        string importType,
        TextReader reader,
        int maxErrors,
        CancellationToken cancellationToken);
}

public sealed class BlueprintImportService(NpgsqlDataSource dataSource) : IBlueprintImportService
{
    public async Task<BlueprintImportResult> ImportAsync(
        Guid userId,
        string role,
        string importType,
        TextReader reader,
        int maxErrors,
        CancellationToken cancellationToken)
    {
        var parsed = BlueprintCsv.Parse(reader, importType, maxErrors);
        if (parsed.FatalError is not null)
        {
            return new BlueprintImportResult(parsed.RowsRead, parsed.RowsRejected, parsed.Errors, parsed.FatalError);
        }

        var errors = parsed.Errors.ToList();
        var rejected = parsed.RowsRejected;
        var applied = 0;

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        foreach (var row in parsed.Rows)
        {
            var error = importType switch
            {
                ImportKinds.Assets => await ApplyAssetAsync(connection, row, cancellationToken),
                ImportKinds.Sensors => await ApplySensorAsync(connection, row, cancellationToken),
                _ => await ApplyTelemetryAsync(connection, userId, role, row, cancellationToken)
            };

            if (error is null)
            {
                applied++;
            }
            else
            {
                rejected++;
                if (errors.Count < maxErrors)
                {
                    errors.Add(new ImportError(row.Line, error));
                }
            }
        }

        return new BlueprintImportResult(parsed.RowsRead, rejected, errors, applied == 0 && parsed.RowsRead > 0
            ? "No rows could be imported."
            : null);
    }

    private static async Task<string?> ApplyAssetAsync(NpgsqlConnection connection, BlueprintRow row, CancellationToken cancellationToken)
    {
        var plantId = await ResolvePlantAsync(connection, row.SiteId, cancellationToken);
        if (plantId is null)
        {
            return $"site_id '{row.SiteId}' does not match a plant id or plant code.";
        }

        await using var command = new NpgsqlCommand("""
            INSERT INTO industrial.assets (plant_id, code, name, asset_type)
            VALUES (@plantId, @code, @name, @assetType)
            ON CONFLICT (plant_id, code) DO UPDATE
                SET name = EXCLUDED.name, asset_type = EXCLUDED.asset_type
            """, connection);
        command.Parameters.AddWithValue("plantId", plantId.Value);
        command.Parameters.AddWithValue("code", row.AssetCode);
        command.Parameters.AddWithValue("name", row.Name);
        command.Parameters.AddWithValue("assetType", row.AssetType);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return null;
    }

    private static async Task<string?> ApplySensorAsync(NpgsqlConnection connection, BlueprintRow row, CancellationToken cancellationToken)
    {
        await using var find = new NpgsqlCommand(
            "SELECT id FROM industrial.assets WHERE code = @code ORDER BY created_at LIMIT 2", connection);
        find.Parameters.AddWithValue("code", row.AssetCode);
        var ids = new List<Guid>();
        await using (var reader = await find.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                ids.Add(reader.GetGuid(0));
            }
        }

        if (ids.Count == 0)
        {
            return $"asset_code '{row.AssetCode}' was not found.";
        }

        if (ids.Count > 1)
        {
            return $"asset_code '{row.AssetCode}' matches more than one asset.";
        }

        await using var command = new NpgsqlCommand("""
            INSERT INTO industrial.sensors (asset_id, tag, parameter, unit)
            VALUES (@assetId, @tag, @tag, @unit)
            ON CONFLICT (asset_id, tag) DO UPDATE SET unit = COALESCE(EXCLUDED.unit, industrial.sensors.unit)
            """, connection);
        command.Parameters.AddWithValue("assetId", ids[0]);
        command.Parameters.AddWithValue("tag", row.TagName);
        command.Parameters.AddWithValue("unit", (object?)row.Unit ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return null;
    }

    private static async Task<string?> ApplyTelemetryAsync(
        NpgsqlConnection connection,
        Guid userId,
        string role,
        BlueprintRow row,
        CancellationToken cancellationToken)
    {
        await using var find = new NpgsqlCommand("""
            SELECT s.id
            FROM industrial.sensors s
            JOIN industrial.assets a ON a.id = s.asset_id
            WHERE s.tag = @tag
              AND a.plant_id IN (SELECT auth.visible_plants(@userId))
              AND (
                    lower(@role) = 'admin'
                    OR NOT EXISTS (SELECT 1 FROM auth.user_site_access x WHERE x.user_id = @userId)
                    OR a.plant_id IN (SELECT site_id FROM auth.user_site_access WHERE user_id = @userId)
                  )
            LIMIT 2
            """, connection);
        find.Parameters.AddWithValue("tag", row.TagName);
        find.Parameters.AddWithValue("userId", userId);
        find.Parameters.AddWithValue("role", role);
        var ids = new List<Guid>();
        await using (var reader = await find.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                ids.Add(reader.GetGuid(0));
            }
        }

        if (ids.Count == 0)
        {
            return $"tag_name '{row.TagName}' is not on an assigned site.";
        }

        if (ids.Count > 1)
        {
            return $"tag_name '{row.TagName}' matches more than one sensor.";
        }

        await using var command = new NpgsqlCommand("""
            INSERT INTO industrial.sensor_readings (sensor_id, ts, value, quality_code)
            VALUES (@sensorId, @ts, @value, @quality)
            ON CONFLICT (sensor_id, ts) DO UPDATE
                SET value = EXCLUDED.value, quality_code = EXCLUDED.quality_code
            """, connection);
        command.Parameters.AddWithValue("sensorId", ids[0]);
        command.Parameters.AddWithValue("ts", row.Time);
        command.Parameters.AddWithValue("value", row.Value);
        command.Parameters.AddWithValue("quality", row.QualityCode);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return null;
    }

    private static async Task<Guid?> ResolvePlantAsync(NpgsqlConnection connection, string siteId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id FROM industrial.plants
            WHERE id::text = @site OR code = @site
            LIMIT 1
            """, connection);
        command.Parameters.AddWithValue("site", siteId);
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }
}

public sealed record BlueprintRow(
    int Line,
    string SiteId,
    string AssetCode,
    string Name,
    string AssetType,
    string TagName,
    string? Unit,
    DateTimeOffset Time,
    double Value,
    string QualityCode);

public sealed record BlueprintParseResult(
    IReadOnlyList<BlueprintRow> Rows,
    int RowsRead,
    int RowsRejected,
    IReadOnlyList<ImportError> Errors,
    string? FatalError);

public static class BlueprintCsv
{
    public static BlueprintParseResult Parse(TextReader reader, string importType, int maxErrors)
    {
        var required = importType switch
        {
            ImportKinds.Assets => new[] { "site_id", "asset_code", "name", "asset_type" },
            ImportKinds.Sensors => ["asset_code", "tag_name", "unit"],
            _ => ["time", "tag_name", "value", "quality_code"]
        };

        var rows = new List<BlueprintRow>();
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

            var fields = Split(line);
            if (columns is null)
            {
                columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < fields.Count; i++)
                {
                    columns.TryAdd(fields[i].Trim().TrimStart('\uFEFF'), i);
                }

                var missing = required.Where(column => !columns.ContainsKey(column)).ToArray();
                if (missing.Length > 0)
                {
                    return new BlueprintParseResult([], 0, 0, [],
                        $"Line {lineNumber}: the header is missing {string.Join(", ", missing)}.");
                }

                continue;
            }

            rowsRead++;
            if (TryRead(fields, columns, importType, lineNumber, out var row, out var error))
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
            ? new BlueprintParseResult([], 0, 0, [], "The file is empty or has no header row.")
            : new BlueprintParseResult(rows, rowsRead, rejected, errors, null);
    }

    private static bool TryRead(
        IReadOnlyList<string> fields,
        Dictionary<string, int> columns,
        string importType,
        int line,
        out BlueprintRow row,
        out string error)
    {
        row = new BlueprintRow(line, "", "", "", "", "", null, default, 0, "good");
        string Field(string name) =>
            columns.TryGetValue(name, out var index) && index < fields.Count ? fields[index].Trim() : "";

        if (importType == ImportKinds.Assets)
        {
            var site = Field("site_id");
            var code = Field("asset_code");
            var name = Field("name");
            var type = Field("asset_type");
            if (site.Length == 0 || code.Length == 0 || name.Length == 0 || type.Length == 0)
            {
                error = "site_id, asset_code, name, and asset_type are required.";
                return false;
            }

            row = row with { SiteId = site, AssetCode = code, Name = name, AssetType = type };
            error = "";
            return true;
        }

        if (importType == ImportKinds.Sensors)
        {
            var code = Field("asset_code");
            var tag = Field("tag_name");
            if (code.Length == 0 || tag.Length == 0)
            {
                error = "asset_code and tag_name are required.";
                return false;
            }

            var unit = Field("unit");
            row = row with { AssetCode = code, TagName = tag, Unit = unit.Length == 0 ? null : unit };
            error = "";
            return true;
        }

        var timeText = Field("time");
        if (!DateTimeOffset.TryParse(timeText, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time))
        {
            error = $"time '{timeText}' is not a valid date and time.";
            return false;
        }

        var tagName = Field("tag_name");
        if (tagName.Length == 0)
        {
            error = "tag_name is empty.";
            return false;
        }

        var valueText = Field("value");
        if (!double.TryParse(valueText, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value))
        {
            error = $"value '{valueText}' is not a number.";
            return false;
        }

        var quality = NormalizeQuality(Field("quality_code"));
        if (quality is null)
        {
            error = "quality_code must be good, bad, uncertain, 192, 64, or 0.";
            return false;
        }

        row = row with { TagName = tagName, Time = time, Value = value, QualityCode = quality };
        error = "";
        return true;
    }

    private static string? NormalizeQuality(string value) => value.Trim().ToLowerInvariant() switch
    {
        "" or "good" or "192" => "good",
        "uncertain" or "64" => "uncertain",
        "bad" or "0" => "bad",
        _ => null
    };

    private static List<string> Split(string line)
    {
        var fields = new List<string>();
        var current = new System.Text.StringBuilder();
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
            else if (c == ',')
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

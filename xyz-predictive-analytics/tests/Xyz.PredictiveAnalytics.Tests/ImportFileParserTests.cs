using Xyz.PredictiveAnalytics.Api.DataImport;

namespace Xyz.PredictiveAnalytics.Tests;

public class ImportFileParserTests
{
    private static ParseResult Parse(string text, string fileType, int maxErrors = 100) =>
        ImportFileParser.Parse(new StringReader(text), fileType, maxErrors);

    [Fact]
    public void Csv_reads_rows_and_defaults_quality_to_good()
    {
        var result = Parse("""
            plant_code,asset_code,sensor_tag,unit,timestamp_utc,value,quality_code
            PLANT-NORTH,PUMP-101,BEARING_TEMP,degC,2026-12-14T00:00:00Z,61.5,
            PLANT-NORTH,PUMP-101,VIBRATION,mm/s,2026-12-14T01:00:00Z,2.4,uncertain
            """, ImportFileTypes.Csv);

        Assert.Null(result.FatalError);
        Assert.Equal(2, result.RowsRead);
        Assert.Equal(0, result.RowsRejected);
        Assert.Equal("good", result.Rows[0].QualityCode);
        Assert.Equal("uncertain", result.Rows[1].QualityCode);
        Assert.Equal(61.5, result.Rows[0].Value);
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 1, 0, 0, TimeSpan.Zero), result.Rows[1].Timestamp);
    }

    [Fact]
    public void Csv_supports_quoted_fields_and_any_column_order()
    {
        var result = Parse(""""
            value,timestamp_utc,sensor_tag,asset_code,plant_code
            "1,5",2026-12-14 00:00:00,"TAG ""A""",PUMP-101,PLANT-NORTH
            """", ImportFileTypes.Csv);

        Assert.Single(result.Errors);
        Assert.Contains("value '1,5'", result.Errors[0].Message);

        var ok = Parse(""""
            value,timestamp_utc,sensor_tag,asset_code,plant_code
            "1.5",2026-12-14 00:00:00,"TAG ""A""",PUMP-101,PLANT-NORTH
            """", ImportFileTypes.Csv);
        Assert.Equal("TAG \"A\"", Assert.Single(ok.Rows).SensorTag);
    }

    [Fact]
    public void Non_csv_file_type_is_rejected()
    {
        var result = Parse("""
            plant_code,asset_code,sensor_tag,timestamp_utc,value
            PLANT-EAST,FAN-501,BEARING_TEMP,2026-12-14T00:00:00Z,66.1
            """, "dwd");

        Assert.Equal("Only .csv files can be imported.", result.FatalError);
        Assert.Empty(result.Rows);
    }

    [Fact]
    public void Missing_required_columns_is_fatal()
    {
        var result = Parse("plant_code,asset_code,value\nA,B,1", ImportFileTypes.Csv);

        Assert.NotNull(result.FatalError);
        Assert.Contains("sensor_tag", result.FatalError);
        Assert.Contains("timestamp_utc", result.FatalError);
    }

    [Fact]
    public void Bad_rows_are_rejected_with_line_numbers_and_errors_are_capped()
    {
        var result = Parse("""
            plant_code,asset_code,sensor_tag,timestamp_utc,value,quality_code
            P,A,S,not-a-date,1,good
            P,A,S,2026-12-14T00:00:00Z,abc,good
            P,A,S,2026-12-14T00:00:00Z,1,excellent
            ,A,S,2026-12-14T00:00:00Z,1,good
            P,A,S,2026-12-14T00:00:00Z,1,good
            """, ImportFileTypes.Csv, maxErrors: 2);

        Assert.Equal(5, result.RowsRead);
        Assert.Equal(4, result.RowsRejected);
        Assert.Single(result.Rows);
        Assert.Equal(2, result.Errors.Count);
        Assert.Equal(2, result.Errors[0].Line);
        Assert.Equal(3, result.Errors[1].Line);
    }

    [Fact]
    public void Sample_files_parse_cleanly()
    {
        var root = FindSampleData();
        if (root is null)
        {
            return;
        }

        using (var csv = new StreamReader(Path.Combine(root, "industrial_readings_sample.csv")))
        {
            var result = ImportFileParser.Parse(csv, ImportFileTypes.Csv, 100);
            Assert.Null(result.FatalError);
            Assert.Equal(0, result.RowsRejected);
            Assert.Equal(576, result.Rows.Count);
        }
    }

    /// <summary>The samples live in the sibling postgres-db-code repository; skip when it is not checked out next to this one.</summary>
    private static string? FindSampleData()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "postgres-db-code", "xyz-predictive-analytics", "sample-data");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}

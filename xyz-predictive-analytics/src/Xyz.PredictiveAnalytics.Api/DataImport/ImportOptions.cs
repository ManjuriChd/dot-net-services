namespace Xyz.PredictiveAnalytics.Api.DataImport;

public sealed class ImportOptions
{
    public const string SectionName = "Import";

    /// <summary>Upper bound per upload. Kestrel rejects request bodies over 30 MB by default, so keep this below that.</summary>
    public long MaxFileBytes { get; set; } = 20 * 1024 * 1024;

    /// <summary>Organization that imported plants are created under (seeded by postgres-db-code).</summary>
    public string OrganizationCode { get; set; } = "XYZ";

    /// <summary>Where uploads wait for the import worker. Empty uses a folder under the system temp directory.</summary>
    public string StoragePath { get; set; } = "";

    public int MaxStoredErrors { get; set; } = 100;

    public string ResolveStoragePath() =>
        string.IsNullOrWhiteSpace(StoragePath) ? Path.Combine(Path.GetTempPath(), "xyz-imports") : StoragePath;
}

public static class ImportFileTypes
{
    public const string Csv = "csv";

    public static string? FromFileName(string fileName) =>
        Path.GetExtension(fileName).ToLowerInvariant() == ".csv" ? Csv : null;

    /// <summary>Browsers report CSV under several types, including a blank type.</summary>
    public static readonly IReadOnlySet<string> AllowedContentTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "",
        "text/csv",
        "text/plain",
        "application/csv",
        "application/vnd.ms-excel",
        "application/octet-stream"
    };
}

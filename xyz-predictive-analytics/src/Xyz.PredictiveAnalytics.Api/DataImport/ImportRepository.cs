using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using Xyz.PredictiveAnalytics.Api.Infrastructure;

namespace Xyz.PredictiveAnalytics.Api.DataImport;

public sealed record ImportJob(
    Guid Id,
    Guid UserId,
    string UploadedBy,
    string FileName,
    string FileType,
    string ImportType,
    long FileSizeBytes,
    string Status,
    int RowsRead,
    int RowsRejected,
    JsonElement? Summary,
    JsonElement Errors,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt);

public interface IImportRepository
{
    Task<ImportJob> CreateJobAsync(
        Guid userId,
        string fileName,
        string fileType,
        string importType,
        long fileSizeBytes,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ImportJob>> ListJobsAsync(int limit, Guid? uploadedBy, CancellationToken cancellationToken);

    Task<ImportJob?> GetJobAsync(Guid id, CancellationToken cancellationToken);

    Task<ImportJob?> GetLastCompletedJobAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<Guid>> GetPendingJobIdsAsync(CancellationToken cancellationToken);

    /// <summary>Moves a queued job to processing. Returns null when the job is missing or already finished.</summary>
    Task<ImportJob?> StartJobAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Stages the parsed rows, merges them with industrial.apply_import and completes the job, in one transaction.</summary>
    Task<ImportJob> CompleteJobAsync(
        Guid id,
        string organizationCode,
        ParseResult parsed,
        CancellationToken cancellationToken);

    Task<ImportJob> FailJobAsync(Guid id, string reason, ParseResult? parsed, CancellationToken cancellationToken);

    Task<ImportJob> CompleteBlueprintJobAsync(Guid id, BlueprintImportResult result, CancellationToken cancellationToken);

    Task<string?> GetUploaderRoleAsync(Guid userId, CancellationToken cancellationToken);
}

public sealed class ImportRepository(NpgsqlDataSource dataSource) : IImportRepository
{
    private const string SelectJob = """
        SELECT j.id, j.user_id, u.email AS uploaded_by, j.file_name, j.file_type, j.import_type, j.file_size_bytes, j.status,
               j.rows_read, j.rows_rejected, j.summary, j.errors, j.created_at, j.started_at, j.completed_at
        FROM industrial.data_import_jobs j
        JOIN auth.users u ON u.id = j.user_id
        """;

    public async Task<ImportJob> CreateJobAsync(
        Guid userId,
        string fileName,
        string fileType,
        string importType,
        long fileSizeBytes,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            INSERT INTO industrial.data_import_jobs (user_id, file_name, file_type, import_type, file_size_bytes)
            VALUES (@userId, @fileName, @fileType, @importType, @size)
            RETURNING id
            """);
        command.Parameters.AddWithValue("userId", userId);
        command.Parameters.AddWithValue("fileName", fileName);
        command.Parameters.AddWithValue("fileType", fileType);
        command.Parameters.AddWithValue("importType", importType);
        command.Parameters.AddWithValue("size", fileSizeBytes);
        var id = (Guid)(await command.ExecuteScalarAsync(cancellationToken))!;
        return (await GetJobAsync(id, cancellationToken))!;
    }

    public async Task<IReadOnlyList<ImportJob>> ListJobsAsync(int limit, Guid? uploadedBy, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            {SelectJob}
            WHERE (@uploadedBy::uuid IS NULL OR j.user_id = @uploadedBy)
            ORDER BY j.created_at DESC
            LIMIT @limit
            """);
        command.Parameters.AddWithValue("uploadedBy", (object?)uploadedBy ?? DBNull.Value);
        command.Parameters.AddWithValue("limit", limit);
        return await ReadJobsAsync(command, cancellationToken);
    }

    public async Task<ImportJob?> GetJobAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"{SelectJob} WHERE j.id = @id");
        command.Parameters.AddWithValue("id", id);
        return (await ReadJobsAsync(command, cancellationToken)).SingleOrDefault();
    }

    public async Task<ImportJob?> GetLastCompletedJobAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            $"{SelectJob} WHERE j.status = 'completed' ORDER BY j.completed_at DESC LIMIT 1");
        return (await ReadJobsAsync(command, cancellationToken)).SingleOrDefault();
    }

    public async Task<IReadOnlyList<Guid>> GetPendingJobIdsAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT id FROM industrial.data_import_jobs
            WHERE status IN ('queued', 'processing')
            ORDER BY created_at
            """);
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    public async Task<ImportJob?> StartJobAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE industrial.data_import_jobs
            SET status = 'processing', started_at = now()
            WHERE id = @id AND status IN ('queued', 'processing')
            RETURNING id
            """);
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteScalarAsync(cancellationToken) is null
            ? null
            : await GetJobAsync(id, cancellationToken);
    }

    public async Task<ImportJob> CompleteJobAsync(
        Guid id,
        string organizationCode,
        ParseResult parsed,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        Guid organizationId;
        await using (var findOrganization = new NpgsqlCommand(
            "SELECT id FROM industrial.organizations WHERE code = @code", connection, transaction))
        {
            findOrganization.Parameters.AddWithValue("code", organizationCode);
            organizationId = await findOrganization.ExecuteScalarAsync(cancellationToken) as Guid?
                ?? throw new InvalidOperationException(
                    $"Organization '{organizationCode}' does not exist. Apply 03_seed.sql or set Import:OrganizationCode.");
        }

        await using (var importer = await connection.BeginBinaryImportAsync("""
            COPY industrial.import_staging
                (job_id, line_number, plant_code, asset_code, sensor_tag, unit, ts, value, quality_code)
            FROM STDIN (FORMAT BINARY)
            """, cancellationToken))
        {
            foreach (var row in parsed.Rows)
            {
                await importer.StartRowAsync(cancellationToken);
                await importer.WriteAsync(id, NpgsqlDbType.Uuid, cancellationToken);
                await importer.WriteAsync(row.LineNumber, NpgsqlDbType.Integer, cancellationToken);
                await importer.WriteAsync(row.PlantCode, NpgsqlDbType.Text, cancellationToken);
                await importer.WriteAsync(row.AssetCode, NpgsqlDbType.Text, cancellationToken);
                await importer.WriteAsync(row.SensorTag, NpgsqlDbType.Text, cancellationToken);
                if (row.Unit is null)
                {
                    await importer.WriteNullAsync(cancellationToken);
                }
                else
                {
                    await importer.WriteAsync(row.Unit, NpgsqlDbType.Text, cancellationToken);
                }

                await importer.WriteAsync(row.Timestamp.UtcDateTime, NpgsqlDbType.TimestampTz, cancellationToken);
                await importer.WriteAsync(row.Value, NpgsqlDbType.Double, cancellationToken);
                await importer.WriteAsync(row.QualityCode, NpgsqlDbType.Text, cancellationToken);
            }

            await importer.CompleteAsync(cancellationToken);
        }

        await using (var apply = new NpgsqlCommand("""
            UPDATE industrial.data_import_jobs
            SET status = 'completed',
                completed_at = now(),
                rows_read = @rowsRead,
                rows_rejected = @rowsRejected,
                errors = @errors,
                summary = industrial.apply_import(@id, @organizationId)
            WHERE id = @id
            """, connection, transaction))
        {
            apply.Parameters.AddWithValue("id", id);
            apply.Parameters.AddWithValue("organizationId", organizationId);
            AddResultParameters(apply, parsed);
            await apply.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return (await GetJobAsync(id, cancellationToken))!;
    }

    public async Task<ImportJob> FailJobAsync(Guid id, string reason, ParseResult? parsed, CancellationToken cancellationToken)
    {
        var errors = new List<ImportError> { new(0, reason) };
        if (parsed is not null)
        {
            errors.AddRange(parsed.Errors);
        }

        await using var command = dataSource.CreateCommand("""
            UPDATE industrial.data_import_jobs
            SET status = 'failed', completed_at = now(), rows_read = @rowsRead, rows_rejected = @rowsRejected, errors = @errors
            WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        AddResultParameters(command, (parsed ?? new ParseResult([], 0, 0, [], null)) with { Errors = errors });
        await command.ExecuteNonQueryAsync(cancellationToken);
        return (await GetJobAsync(id, cancellationToken))!;
    }

    public async Task<ImportJob> CompleteBlueprintJobAsync(
        Guid id, BlueprintImportResult result, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            UPDATE industrial.data_import_jobs
            SET status = 'completed',
                completed_at = now(),
                rows_read = @rowsRead,
                rows_rejected = @rowsRejected,
                errors = @errors,
                summary = jsonb_build_object(
                    'rowsStaged', @rowsRead - @rowsRejected,
                    'plantsInFile', 0,
                    'assetsInFile', 0,
                    'sensorsInFile', 0,
                    'nonGoodQualityRows', 0,
                    'plantsCreated', 0,
                    'assetsCreated', 0,
                    'sensorsCreated', 0,
                    'readingsInserted', @rowsRead - @rowsRejected,
                    'readingsUpdated', 0)
            WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("rowsRead", result.RowsRead);
        command.Parameters.AddWithValue("rowsRejected", result.RowsRejected);
        command.Parameters.Add(new NpgsqlParameter("errors", NpgsqlDbType.Jsonb)
        {
            Value = JsonSerializer.Serialize(result.Errors, JsonSerializerOptions.Web)
        });
        await command.ExecuteNonQueryAsync(cancellationToken);
        return (await GetJobAsync(id, cancellationToken))!;
    }

    public async Task<string?> GetUploaderRoleAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("SELECT auth.primary_role(@userId)");
        command.Parameters.AddWithValue("userId", userId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static void AddResultParameters(NpgsqlCommand command, ParseResult parsed)
    {
        command.Parameters.AddWithValue("rowsRead", parsed.RowsRead);
        command.Parameters.AddWithValue("rowsRejected", parsed.RowsRejected);
        command.Parameters.Add(new NpgsqlParameter("errors", NpgsqlDbType.Jsonb)
        {
            Value = JsonSerializer.Serialize(parsed.Errors, JsonSerializerOptions.Web)
        });
    }

    private static async Task<IReadOnlyList<ImportJob>> ReadJobsAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        var jobs = new List<ImportJob>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            jobs.Add(new ImportJob(
                reader.Get<Guid>("id"),
                reader.Get<Guid>("user_id"),
                reader.Get<string>("uploaded_by"),
                reader.Get<string>("file_name"),
                reader.Get<string>("file_type"),
                reader.Get<string>("import_type"),
                reader.Get<long>("file_size_bytes"),
                reader.Get<string>("status"),
                reader.Get<int>("rows_read"),
                reader.Get<int>("rows_rejected"),
                reader.GetJson("summary"),
                reader.GetJson("errors")!.Value,
                reader.Get<DateTimeOffset>("created_at"),
                reader.GetNullable<DateTimeOffset>("started_at"),
                reader.GetNullable<DateTimeOffset>("completed_at")));
        }

        return jobs;
    }
}

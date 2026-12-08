using Npgsql;
using NpgsqlTypes;
using PredictiveSearch.Api.Models;

namespace PredictiveSearch.Api.Data;

public interface IIntelligenceRepository
{
    Task<ModelPage> SearchAsync(ModelSearch search, CancellationToken cancellationToken);

    Task<IReadOnlyList<SuggestionItem>> SuggestAsync(string term, CancellationToken cancellationToken);
}

public sealed class IntelligenceRepository(NpgsqlDataSource dataSource) : IIntelligenceRepository
{
    private const int CommandTimeoutSeconds = 120;

    public async Task<ModelPage> SearchAsync(ModelSearch search, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id,
                   model_name,
                   provider,
                   launch_date,
                   use_case,
                   global_usage,
                   reliability_score,
                   total_count
            FROM intelligence.search_models(@q, @sortKey, @sortDir, @offset, @limit)
            """;

        var rows = new List<ModelRow>();
        long total = 0;

        await using var command = CreateCommand(sql, search);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (rows.Count == 0)
            {
                total = reader.GetInt64(reader.GetOrdinal("total_count"));
            }

            rows.Add(ReadRow(reader));
        }

        if (rows.Count == 0 && search.Offset > 0)
        {
            total = await CountAsync(search, cancellationToken);
        }

        return new ModelPage(rows, total, search.Offset, search.Limit);
    }

    public async Task<IReadOnlyList<SuggestionItem>> SuggestAsync(
        string term,
        CancellationToken cancellationToken)
    {
        if (term.Length == 0)
        {
            return [];
        }

        const string sql = """
            SELECT kind, value, score
            FROM intelligence.suggest(@q)
            """;

        await using var command = dataSource.CreateCommand(sql);
        command.CommandTimeout = CommandTimeoutSeconds;
        command.Parameters.Add(new NpgsqlParameter("q", NpgsqlDbType.Text) { Value = term });

        var suggestions = new List<SuggestionItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            suggestions.Add(new SuggestionItem(
                reader.GetString(reader.GetOrdinal("kind")),
                reader.GetString(reader.GetOrdinal("value")),
                reader.GetFloat(reader.GetOrdinal("score"))));
        }

        return suggestions;
    }

    private async Task<long> CountAsync(ModelSearch search, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT total_count
            FROM intelligence.search_models(@q, @sortKey, @sortDir, @offset, @limit)
            """;

        await using var command = CreateCommand(sql, search with { Offset = 0, Limit = 1 });
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is long total ? total : 0;
    }

    private NpgsqlCommand CreateCommand(string sql, ModelSearch search)
    {
        var command = dataSource.CreateCommand(sql);
        command.CommandTimeout = CommandTimeoutSeconds;
        command.Parameters.Add(new NpgsqlParameter("q", NpgsqlDbType.Text) { Value = search.Term });
        command.Parameters.Add(new NpgsqlParameter("sortKey", NpgsqlDbType.Text) { Value = search.SortKey });
        command.Parameters.Add(new NpgsqlParameter("sortDir", NpgsqlDbType.Text) { Value = search.SortDirection });
        command.Parameters.Add(new NpgsqlParameter("offset", NpgsqlDbType.Integer) { Value = search.Offset });
        command.Parameters.Add(new NpgsqlParameter("limit", NpgsqlDbType.Integer) { Value = search.Limit });
        return command;
    }

    private static ModelRow ReadRow(NpgsqlDataReader reader)
    {
        return new ModelRow(
            reader.GetInt64(reader.GetOrdinal("id")),
            reader.GetString(reader.GetOrdinal("model_name")),
            reader.GetString(reader.GetOrdinal("provider")),
            reader.GetFieldValue<DateOnly>(reader.GetOrdinal("launch_date")),
            reader.GetString(reader.GetOrdinal("use_case")),
            reader.GetInt16(reader.GetOrdinal("global_usage")),
            reader.GetInt16(reader.GetOrdinal("reliability_score")));
    }
}

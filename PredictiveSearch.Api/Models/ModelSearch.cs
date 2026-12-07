namespace PredictiveSearch.Api.Models;

public sealed record ModelRow(
    long Id,
    string ModelName,
    string Provider,
    DateOnly LaunchDate,
    string UseCase,
    short GlobalUsage,
    short ReliabilityScore);

public sealed record ModelPage(
    IReadOnlyList<ModelRow> Rows,
    long Total,
    int Offset,
    int Limit);

public sealed record SuggestionItem(string Kind, string Value, float Score);

public readonly record struct ModelSearch(
    string Term,
    string SortKey,
    string SortDirection,
    int Offset,
    int Limit)
{
    public const int DefaultLimit = 20;
    public const int MaxLimit = 100;
    public const int MaxTermLength = 200;

    public static readonly string[] SortKeys =
    [
        "modelName",
        "provider",
        "launchDate",
        "useCase",
        "globalUsage",
        "reliabilityScore"
    ];

    public static ModelSearch? TryCreate(
        string? q,
        string? sortKey,
        string? sortDir,
        int? offset,
        int? limit,
        out Dictionary<string, string[]> errors)
    {
        errors = [];
        var term = (q ?? string.Empty).Trim();
        if (term.Length > MaxTermLength)
        {
            errors["q"] = [$"q must be {MaxTermLength} characters or fewer."];
        }

        var key = string.IsNullOrWhiteSpace(sortKey) ? "globalUsage" : sortKey.Trim();
        if (!SortKeys.Contains(key, StringComparer.Ordinal))
        {
            errors["sortKey"] = [$"sortKey must be one of: {string.Join(", ", SortKeys)}."];
        }

        var direction = string.IsNullOrWhiteSpace(sortDir) ? "desc" : sortDir.Trim().ToLowerInvariant();
        if (direction is not ("asc" or "desc"))
        {
            errors["sortDir"] = ["sortDir must be asc or desc."];
        }

        var pageOffset = offset ?? 0;
        if (pageOffset < 0)
        {
            errors["offset"] = ["offset must be 0 or greater."];
        }

        var pageLimit = limit ?? DefaultLimit;
        if (pageLimit < 1 || pageLimit > MaxLimit)
        {
            errors["limit"] = [$"limit must be between 1 and {MaxLimit}."];
        }

        if (errors.Count > 0)
        {
            return null;
        }

        return new ModelSearch(term, key, direction, pageOffset, pageLimit);
    }
}

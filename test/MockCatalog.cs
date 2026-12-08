using PredictiveSearch.Api.Models;

namespace PredictiveSearch.Api.Tests;

public static class MockCatalog
{
    public static ModelRow Mixtral { get; } = new(
        98,
        "Mixtral 8x22B",
        "NVIDIA",
        new DateOnly(2018, 6, 30),
        "Science",
        100,
        42);

    public static ModelPage FirstPage { get; } = new([Mixtral], 5_000_000, 0, 1);

    public static IReadOnlyList<SuggestionItem> GeminiSuggestions { get; } =
    [
        new SuggestionItem("model", "Gemini 3", 0.12f),
        new SuggestionItem("provider", "Google", 0.4f)
    ];

    public static SuggestionItem GeminiOnly { get; } = new("model", "Gemini 3", 0);

    public static ModelSearch NormalizedGeminiSearch { get; } = new("gemni", "modelName", "asc", 20, 100);
}

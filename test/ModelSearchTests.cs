using PredictiveSearch.Api.Models;

namespace PredictiveSearch.Api.Tests;

public class ModelSearchTests
{
    [Fact]
    public void TryCreate_UsesCatalogDefaults_WhenOptionalValuesAreMissing()
    {
        var search = ModelSearch.TryCreate(null, null, null, null, null, out var errors);

        Assert.NotNull(search);
        Assert.Empty(errors);
        Assert.Equal("", search.Value.Term);
        Assert.Equal("globalUsage", search.Value.SortKey);
        Assert.Equal("desc", search.Value.SortDirection);
        Assert.Equal(0, search.Value.Offset);
        Assert.Equal(20, search.Value.Limit);
    }

    [Theory]
    [InlineData("modelName")]
    [InlineData("provider")]
    [InlineData("launchDate")]
    [InlineData("useCase")]
    [InlineData("globalUsage")]
    [InlineData("reliabilityScore")]
    public void TryCreate_AcceptsEverySortKey(string sortKey)
    {
        var search = ModelSearch.TryCreate("gpt", sortKey, "asc", 0, 20, out var errors);

        Assert.NotNull(search);
        Assert.Empty(errors);
        Assert.Equal(sortKey, search.Value.SortKey);
    }

    [Fact]
    public void TryCreate_TrimsTheQuery_AndNormalizesSortDirection()
    {
        var search = ModelSearch.TryCreate("  gemni  ", " modelName ", " ASC ", 20, 100, out var errors);

        Assert.NotNull(search);
        Assert.Empty(errors);
        Assert.Equal(MockCatalog.NormalizedGeminiSearch, search.Value);
    }

    [Fact]
    public void TryCreate_AcceptsATermAtTheMaximumLength()
    {
        var term = new string('a', ModelSearch.MaxTermLength);

        var search = ModelSearch.TryCreate(term, "provider", "desc", 0, 1, out var errors);

        Assert.NotNull(search);
        Assert.Empty(errors);
        Assert.Equal(term, search.Value.Term);
        Assert.Equal(1, search.Value.Limit);
    }

    [Fact]
    public void TryCreate_RejectsAnUnknownSortKey()
    {
        var search = ModelSearch.TryCreate("gpt", "name", "desc", 0, 20, out var errors);

        Assert.Null(search);
        Assert.Contains("sortKey must be one of:", errors["sortKey"][0], StringComparison.Ordinal);
    }

    [Fact]
    public void TryCreate_RejectsAnUnknownSortDirection()
    {
        var search = ModelSearch.TryCreate("gpt", "modelName", "up", 0, 20, out var errors);

        Assert.Null(search);
        Assert.Equal("sortDir must be asc or desc.", errors["sortDir"][0]);
    }

    [Fact]
    public void TryCreate_RejectsANegativeOffset()
    {
        var search = ModelSearch.TryCreate("gpt", "modelName", "asc", -1, 20, out var errors);

        Assert.Null(search);
        Assert.Equal("offset must be 0 or greater.", errors["offset"][0]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    [InlineData(500)]
    public void TryCreate_RejectsALimitOutsideThePageSize(int limit)
    {
        var search = ModelSearch.TryCreate("gpt", "modelName", "asc", 0, limit, out var errors);

        Assert.Null(search);
        Assert.Equal("limit must be between 1 and 100.", errors["limit"][0]);
    }

    [Fact]
    public void TryCreate_RejectsATermLongerThan200Characters()
    {
        var search = ModelSearch.TryCreate(new string('a', 201), "modelName", "asc", 0, 20, out var errors);

        Assert.Null(search);
        Assert.Equal("q must be 200 characters or fewer.", errors["q"][0]);
    }

    [Fact]
    public void TryCreate_ReturnsEveryInvalidFieldTogether()
    {
        var search = ModelSearch.TryCreate(new string('a', 201), "name", "up", -1, 500, out var errors);

        Assert.Null(search);
        Assert.Equal(["limit", "offset", "q", "sortDir", "sortKey"], errors.Keys.Order());
    }
}

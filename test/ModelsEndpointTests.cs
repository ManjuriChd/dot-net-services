using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace PredictiveSearch.Api.Tests;

public class ModelsEndpointTests : IClassFixture<ApiFactory>
{
    private readonly ApiFactory factory;

    public ModelsEndpointTests(ApiFactory factory)
    {
        this.factory = factory;
    }

    [Fact]
    public async Task GetModels_ReturnsTheCatalogPage()
    {
        factory.Repository.Page = MockCatalog.FirstPage;

        var response = await Client().GetAsync("/api/models?limit=1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadFromJsonAsync<PredictiveSearch.Api.Models.ModelPage>();
        Assert.NotNull(page);
        Assert.Equal(MockCatalog.FirstPage.Total, page.Total);
        Assert.Equal(MockCatalog.Mixtral.ModelName, page.Rows[0].ModelName);
        Assert.Equal(MockCatalog.Mixtral.LaunchDate, page.Rows[0].LaunchDate);
        Assert.Equal(1, factory.Repository.LastSearch?.Limit);
    }

    [Fact]
    public async Task GetModels_PassesTheNormalizedSearchToTheCatalog()
    {
        var response = await Client().GetAsync("/api/models?q=%20gemni%20&sortKey=modelName&sortDir=ASC&offset=20&limit=100");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(MockCatalog.NormalizedGeminiSearch, factory.Repository.LastSearch);
    }

    [Fact]
    public async Task GetModels_Returns400_WhenTheQueryIsInvalid()
    {
        factory.Repository.ClearCapturedSearch();
        var response = await Client().GetAsync("/api/models?sortKey=name&sortDir=up&offset=-1&limit=500");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var document = await ReadJson(response);
        var errors = document.RootElement.GetProperty("errors");
        Assert.True(errors.TryGetProperty("sortKey", out _));
        Assert.True(errors.TryGetProperty("sortDir", out _));
        Assert.True(errors.TryGetProperty("offset", out _));
        Assert.True(errors.TryGetProperty("limit", out _));
        Assert.Null(factory.Repository.LastSearch);
    }

    [Fact]
    public async Task GetSuggestions_ReturnsRankedNames()
    {
        factory.Repository.Suggestions = MockCatalog.GeminiSuggestions;

        var response = await Client().GetAsync("/api/models/suggestions?q=gemni");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var suggestions = await response.Content.ReadFromJsonAsync<PredictiveSearch.Api.Models.SuggestionItem[]>();
        Assert.NotNull(suggestions);
        Assert.Equal(MockCatalog.GeminiSuggestions[0].Kind, suggestions[0].Kind);
        Assert.Equal(MockCatalog.GeminiSuggestions[0].Value, suggestions[0].Value);
        Assert.Equal(MockCatalog.GeminiSuggestions[0].Score, suggestions[0].Score);
        Assert.Equal("gemni", factory.Repository.LastTerm);
    }

    [Fact]
    public async Task GetSuggestions_ReturnsAnEmptyList_WhenTheQueryIsBlank()
    {
        factory.Repository.Suggestions = [MockCatalog.GeminiOnly];

        var response = await Client().GetAsync("/api/models/suggestions?q=%20%20");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var suggestions = await response.Content.ReadFromJsonAsync<PredictiveSearch.Api.Models.SuggestionItem[]>();
        Assert.NotNull(suggestions);
        Assert.Empty(suggestions);
        Assert.Equal("", factory.Repository.LastTerm);
    }

    [Fact]
    public async Task GetSuggestions_Returns400_WhenTheQueryIsTooLong()
    {
        var query = new string('a', 201);
        var response = await Client().GetAsync($"/api/models/suggestions?q={query}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var document = await ReadJson(response);
        var message = document.RootElement.GetProperty("errors").GetProperty("q")[0].GetString();
        Assert.Equal("q must be 200 characters or fewer.", message);
    }

    private HttpClient Client()
    {
        return factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
    }

    private static async Task<JsonDocument> ReadJson(HttpResponseMessage response)
    {
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }
}

using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PredictiveSearch.Api.Data;
using PredictiveSearch.Api.Models;

namespace PredictiveSearch.Api.Tests;

public sealed class FakeIntelligenceRepository : IIntelligenceRepository
{
    public ModelSearch? LastSearch { get; private set; }

    public string? LastTerm { get; private set; }

    public ModelPage Page { get; set; } = new([], 0, 0, 20);

    public IReadOnlyList<SuggestionItem> Suggestions { get; set; } = [];

    public Task<ModelPage> SearchAsync(ModelSearch search, CancellationToken cancellationToken)
    {
        LastSearch = search;
        return Task.FromResult(new ModelPage(Page.Rows, Page.Total, search.Offset, search.Limit));
    }

    public void ClearCapturedSearch()
    {
        LastSearch = null;
    }

    public Task<IReadOnlyList<SuggestionItem>> SuggestAsync(string term, CancellationToken cancellationToken)
    {
        LastTerm = term;
        if (term.Length == 0)
        {
            return Task.FromResult<IReadOnlyList<SuggestionItem>>([]);
        }

        return Task.FromResult(Suggestions);
    }
}

public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public FakeIntelligenceRepository Repository { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IIntelligenceRepository>();
            services.AddSingleton<IIntelligenceRepository>(Repository);
        });
    }
}

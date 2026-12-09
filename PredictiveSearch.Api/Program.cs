using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using PredictiveSearch.Api.Data;
using PredictiveSearch.Api.Models;

var builder = WebApplication.CreateBuilder(args);

var port = builder.Configuration["PORT"];
if (!string.IsNullOrWhiteSpace(port))
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
}

builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();

var connectionString = NormalizeConnectionString(builder.Configuration.GetConnectionString("PredictiveSearch"));
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException(
        "ConnectionStrings:PredictiveSearch is required. Set it with user secrets or the ConnectionStrings__PredictiveSearch environment variable.");
}

builder.Services.AddNpgsqlDataSource(connectionString);
builder.Services.AddScoped<IIntelligenceRepository, IntelligenceRepository>();

var origins = builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? [];
builder.Services.AddCors(options =>
{
    options.AddPolicy("Frontend", policy =>
        policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod());
});

var app = builder.Build();

app.UseExceptionHandler(exceptionApp =>
{
    exceptionApp.Run(async context =>
    {
        var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("PredictiveSearch.Api");
        logger.LogError(exception, "Request failed");

        var (status, title, detail) = exception switch
        {
            PostgresException { SqlState: "42P01" or "42883" or "3F000" } =>
                (StatusCodes.Status503ServiceUnavailable,
                    "Database is not ready",
                    "Apply the scripts from https://github.com/ManjuriChd/postgres-db-code before calling this API."),
            NpgsqlException =>
                (StatusCodes.Status503ServiceUnavailable,
                    "Database is unavailable",
                    "The API could not query PostgreSQL. Check ConnectionStrings:PredictiveSearch and that the server is running."),
            _ =>
                (StatusCodes.Status500InternalServerError,
                    "Unexpected error",
                    "The request could not be completed.")
        };

        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = detail
        });
    });
});

app.UseHttpsRedirection();
app.UseCors("Frontend");

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapGet("/api/models", async (
    IIntelligenceRepository repository,
    string? q,
    string? sortKey,
    string? sortDir,
    int? offset,
    int? limit,
    CancellationToken cancellationToken) =>
{
    var search = ModelSearch.TryCreate(q, sortKey, sortDir, offset, limit, out var errors);
    if (search is null)
    {
        return Results.ValidationProblem(errors);
    }

    var page = await repository.SearchAsync(search.Value, cancellationToken);
    return Results.Ok(page);
})
.WithName("SearchModels")
.WithTags("Models")
.WithSummary("Page through the catalog, or search model names and providers.")
.WithDescription(
    "Calls intelligence.search_models. An empty q returns the full catalog, one page at a time. " +
    "An exact model or provider name returns only that name. Any other query matches by substring, then trigram similarity.")
.Produces<ModelPage>(StatusCodes.Status200OK)
.ProducesValidationProblem()
.ProducesProblem(StatusCodes.Status503ServiceUnavailable);

app.MapGet("/api/models/suggestions", async (
    IIntelligenceRepository repository,
    string? q,
    CancellationToken cancellationToken) =>
{
    var term = (q ?? string.Empty).Trim();
    if (term.Length > ModelSearch.MaxTermLength)
    {
        return Results.ValidationProblem(new Dictionary<string, string[]>
        {
            ["q"] = [$"q must be {ModelSearch.MaxTermLength} characters or fewer."]
        });
    }

    var suggestions = await repository.SuggestAsync(term, cancellationToken);
    return Results.Ok(suggestions);
})
.WithName("SuggestModels")
.WithTags("Models")
.WithSummary("Type-ahead suggestions for model names and providers.")
.WithDescription("Calls intelligence.suggest. A score of 0 is the best match. Exact names rank first.")
.Produces<IReadOnlyList<SuggestionItem>>(StatusCodes.Status200OK)
.ProducesValidationProblem()
.ProducesProblem(StatusCodes.Status503ServiceUnavailable);

app.Run();

static string? NormalizeConnectionString(string? value)
{
    if (string.IsNullOrWhiteSpace(value))
    {
        return value;
    }

    if (!value.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase)
        && !value.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
    {
        return value;
    }

    var uri = new Uri(value);
    var userInfo = uri.UserInfo.Split(':', 2);
    var builder = new NpgsqlConnectionStringBuilder
    {
        Host = uri.Host,
        Port = uri.IsDefaultPort ? 5432 : uri.Port,
        Database = uri.AbsolutePath.TrimStart('/'),
        Username = Uri.UnescapeDataString(userInfo[0]),
        Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : "",
        SslMode = SslMode.Require
    };
    return builder.ConnectionString;
}

public partial class Program;

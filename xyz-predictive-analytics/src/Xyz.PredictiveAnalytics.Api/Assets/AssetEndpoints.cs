using System.Security.Claims;
using Xyz.PredictiveAnalytics.Api.Auth;

namespace Xyz.PredictiveAnalytics.Api.Assets;

public static class AssetEndpoints
{
    public static IEndpointRouteBuilder MapAssetEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api").WithTags("Assets").RequireAuthorization(Policies.RequireAnyUser);

        group.MapGet("/assets", async (ClaimsPrincipal user, IAssetRepository assets, CancellationToken cancellationToken) =>
                Results.Ok(await assets.ListAsync(user.GetUserId(), null, cancellationToken)))
            .WithSummary("Assets on plants you can see, worst health first.");

        group.MapGet("/assets/{id:guid}", async (
                Guid id,
                ClaimsPrincipal user,
                IAssetRepository assets,
                CancellationToken cancellationToken) =>
            await assets.GetAsync(user.GetUserId(), id, cancellationToken) is { } asset
                ? Results.Ok(asset)
                : Results.NotFound())
            .WithSummary("One asset with its sensors and their latest values.");

        group.MapGet("/sensors/{id:guid}/readings", async (
                Guid id,
                DateTimeOffset? from,
                DateTimeOffset? to,
                int? limit,
                ClaimsPrincipal user,
                IAssetRepository assets,
                CancellationToken cancellationToken) =>
            {
                if (from is not null && to is not null && from > to)
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["from"] = ["'from' must be before 'to'."]
                    });
                }

                var readings = await assets.GetReadingsAsync(
                    user.GetUserId(), id, from, to, Math.Clamp(limit ?? 2000, 1, 10000), cancellationToken);
                return readings is null ? Results.NotFound() : Results.Ok(readings);
            })
            .WithSummary("Trend data for one sensor. Defaults to the 7 days up to its latest reading.");

        return app;
    }
}

using System.Security.Claims;
using Xyz.PredictiveAnalytics.Api.Auth;

namespace Xyz.PredictiveAnalytics.Api.Messaging;

public static class MessageEndpoints
{
    public static IEndpointRouteBuilder MapMessageEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/messages").WithTags("Messages").RequireAuthorization(Policies.RequireAnyUser);

        group.MapGet("/", async (
                ClaimsPrincipal user,
                IMessageRepository messages,
                bool? unreadOnly,
                CancellationToken cancellationToken) =>
            Results.Ok(await messages.GetInboxAsync(user.GetUserId(), unreadOnly ?? false, 100, cancellationToken)))
            .WithSummary("The signed-in user's inbox: alarm and import messages, newest first.");

        group.MapPatch("/{id:guid}/read", async (
                Guid id,
                ClaimsPrincipal user,
                IMessageRepository messages,
                CancellationToken cancellationToken) =>
            await messages.MarkReadAsync(user.GetUserId(), id, cancellationToken)
                ? Results.NoContent()
                : Results.NotFound())
            .WithSummary("Mark one of your messages as read.");

        group.MapPatch("/read-all", async (
                ClaimsPrincipal user,
                IMessageRepository messages,
                CancellationToken cancellationToken) =>
            Results.Ok(new { updated = await messages.MarkAllReadAsync(user.GetUserId(), cancellationToken) }))
            .WithSummary("Mark all of your messages as read.");

        return app;
    }
}

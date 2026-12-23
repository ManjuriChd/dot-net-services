using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Caching.Memory;
using Xyz.PredictiveAnalytics.Api.Audit;
using Xyz.PredictiveAnalytics.Api.Messaging;

namespace Xyz.PredictiveAnalytics.Api.Auth;

public static class PermissionEndpoints
{
    public const string ChangedEvent = "permissions.changed";

    public static IEndpointRouteBuilder MapPermissionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/permissions").WithTags("Permissions").RequireAuthorization(Policies.AdminOnly);

        group.MapGet("/", async (IPermissionStore store, CancellationToken cancellationToken) =>
                Results.Ok(await store.ListAsync(cancellationToken)))
            .WithSummary("Role table permissions and their versions. Admin only.");

        group.MapPut("/{id:guid}", UpdateAsync)
            .WithSummary("Update one permission when expectedVersion still matches. Returns 409 on a stale version.");

        return app;
    }

    private static async Task<IResult> UpdateAsync(
        Guid id,
        UpdatePermissionRequest request,
        HttpContext http,
        IPermissionStore store,
        IHubContext<AlarmHub> hub,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        var adminId = http.User.GetUserId();
        var version = await store.UpdateAsync(
            id, request.CanRead, request.CanWrite, request.ExpectedVersion, adminId, cancellationToken);
        if (version is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Permission was updated",
                detail: "Another admin updated this row. Refresh to review changes.");
        }

        var updatedBy = http.User.GetRole();
        await audit.WriteAsync(adminId, "permission_update", "role_table_permission", id.ToString(),
            new { request.CanRead, request.CanWrite, version }, cancellationToken);
        await hub.Clients.Group("Admins").SendAsync(ChangedEvent, new
        {
            id,
            updatedBy,
            version,
            message = "Permissions were updated. Your current session continues on its original snapshot until you log out and sign back in."
        }, cancellationToken);

        return Results.Ok(new
        {
            id,
            version,
            message = "Saved. Active sessions keep their snapshot until logout."
        });
    }
}

using System.Security.Claims;
using Xyz.PredictiveAnalytics.Api.Audit;
using Xyz.PredictiveAnalytics.Api.Auth;

// Work-order and false-positive actions live on the same alarm resource.

namespace Xyz.PredictiveAnalytics.Api.Alerts;

public sealed record UpdateAlertRequest(string? Status);

public static class AlertEndpoints
{
    private static readonly string[] Severities = ["info", "warning", "critical"];

    public static IEndpointRouteBuilder MapAlertEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/alerts").WithTags("Alerts").RequireAuthorization(Policies.RequireAnyUser);

        group.MapGet("/", async (
                ClaimsPrincipal user,
                IAlertRepository alerts,
                bool? openOnly,
                string? severity,
                Guid? assetId,
                int? limit,
                CancellationToken cancellationToken) =>
            {
                if (severity is not null && !Severities.Contains(severity))
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["severity"] = [$"Use one of {string.Join(", ", Severities)}."]
                    });
                }

                return Results.Ok(await alerts.ListAsync(
                    user.GetUserId(), openOnly ?? false, severity, assetId, Math.Clamp(limit ?? 100, 1, 500), cancellationToken));
            })
            .WithSummary("Alarms on plants you can see, newest first.");

        group.MapPatch("/{id:guid}", async (
                Guid id,
                UpdateAlertRequest request,
                ClaimsPrincipal user,
                IAlertRepository alerts,
                IAuditLog audit,
                CancellationToken cancellationToken) =>
            {
                var status = request.Status?.Trim().ToLowerInvariant();
                var role = Roles.Canonical(user.GetRole());
                var allowed = role is Roles.Admin or Roles.Manager
                    ? new[] { AlertStatuses.Acknowledged, AlertStatuses.Investigating, AlertStatuses.Resolved, AlertStatuses.Closed }
                    : new[] { AlertStatuses.Acknowledged, AlertStatuses.Investigating };

                if (status is null || !AlertStatuses.Order.Contains(status))
                {
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["status"] = [$"Use one of {string.Join(", ", allowed)}."]
                    });
                }

                if (!allowed.Contains(status))
                {
                    return Results.Problem(
                        statusCode: StatusCodes.Status403Forbidden,
                        title: "Only managers and admins can resolve or close alarms.");
                }

                var userId = user.GetUserId();
                var (outcome, alert) = await alerts.UpdateStatusAsync(userId, id, status, cancellationToken);
                switch (outcome)
                {
                    case AlertUpdateOutcome.NotFound:
                        return Results.NotFound();
                    case AlertUpdateOutcome.InvalidTransition:
                        return Results.Problem(
                            statusCode: StatusCodes.Status409Conflict,
                            title: $"The alarm cannot move back to '{status}'.");
                    default:
                        await audit.WriteAsync(userId, $"alert_{status}", "alert", id.ToString(), null, cancellationToken);
                        return Results.Ok(alert);
                }
            })
            .WithSummary("Move an alarm forward: anyone can acknowledge or investigate; managers and admins can resolve or close.");

        group.MapPost("/{id:guid}/work-order", CreateWorkOrderAsync)
            .WithSummary("Create a work order for the alarm's asset and acknowledge the alarm.");

        group.MapPost("/{id:guid}/false-positive", MarkFalsePositiveAsync)
            .WithSummary("Close the alarm as a false positive.");

        return app;
    }

    public sealed record WorkOrderRequest(string? Action, DateOnly? DueDate);

    private static async Task<IResult> CreateWorkOrderAsync(
        Guid id,
        WorkOrderRequest request,
        ClaimsPrincipal user,
        IAlertRepository alerts,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        var action = string.IsNullOrWhiteSpace(request.Action) ? "Inspect asset" : request.Action.Trim();
        var created = await alerts.CreateWorkOrderAsync(user.GetUserId(), id, action, request.DueDate, cancellationToken);
        if (created is null)
        {
            return Results.NotFound();
        }

        await audit.WriteAsync(user.GetUserId(), "work_order", "alert", id.ToString(), new { action }, cancellationToken);
        return Results.Ok(created);
    }

    private static async Task<IResult> MarkFalsePositiveAsync(
        Guid id,
        ClaimsPrincipal user,
        IAlertRepository alerts,
        IAuditLog audit,
        CancellationToken cancellationToken)
    {
        var (outcome, alert) = await alerts.MarkFalsePositiveAsync(user.GetUserId(), id, cancellationToken);
        if (outcome == AlertUpdateOutcome.NotFound)
        {
            return Results.NotFound();
        }

        if (outcome == AlertUpdateOutcome.InvalidTransition)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "The alarm is already resolved or closed.");
        }

        await audit.WriteAsync(user.GetUserId(), "false_positive", "alert", id.ToString(), null, cancellationToken);
        return Results.Ok(alert);
    }
}

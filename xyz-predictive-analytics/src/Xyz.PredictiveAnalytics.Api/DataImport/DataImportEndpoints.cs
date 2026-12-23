using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Xyz.PredictiveAnalytics.Api.Audit;
using Xyz.PredictiveAnalytics.Api.Auth;

namespace Xyz.PredictiveAnalytics.Api.DataImport;

public static class DataImportEndpoints
{
    public static IEndpointRouteBuilder MapDataImportEndpoints(this IEndpointRouteBuilder app)
    {
        var legacy = app.MapGroup("/api/data").WithTags("Data import").RequireAuthorization(Policies.RequireAnyUser);

        legacy.MapPost("/upload", UploadCombinedAsync)
            .DisableAntiforgery()
            .RequireAuthorization(Policies.AdminOnly)
            .Accepts<IFormFile>("multipart/form-data")
            .WithSummary("Upload the combined plant CSV. Admin only; processed in the background.");

        legacy.MapGet("/uploads", ListAsync)
            .RequireAuthorization(Policies.ImportsRead)
            .WithSummary("Import history. Managers and admins see every upload; users see their own.");

        legacy.MapGet("/uploads/{id:guid}", GetAsync)
            .RequireAuthorization(Policies.ImportsRead)
            .WithSummary("One import job with its row errors.");

        var imports = app.MapGroup("/api/imports").WithTags("Data import").RequireAuthorization(Policies.RequireAnyUser);

        imports.MapPost("/csv", UploadBlueprintAsync)
            .DisableAntiforgery()
            .Accepts<IFormFile>("multipart/form-data")
            .WithSummary("Upload a CSV of assets, sensors, or telemetry. Admin may upload all three; users may upload telemetry.");

        imports.MapGet("/", ListAsync)
            .RequireAuthorization(Policies.ImportsRead)
            .WithSummary("Import history. Managers and admins see every upload; users see their own.");

        imports.MapGet("/{id:guid}", GetAsync)
            .RequireAuthorization(Policies.ImportsRead)
            .WithSummary("One import job with its row errors.");

        return app;
    }

    private static Task<IResult> UploadCombinedAsync(
        IFormFile? file,
        ClaimsPrincipal user,
        IAuthorizationService authorization,
        IImportRepository imports,
        ImportFileStore files,
        ImportQueue queue,
        IAuditLog audit,
        IOptions<ImportOptions> options,
        CancellationToken cancellationToken) =>
        QueueUploadAsync(file, ImportKinds.Combined, user, authorization, imports, files, queue, audit, options, cancellationToken);

    private static async Task<IResult> UploadBlueprintAsync(
        HttpRequest request,
        IFormFile? file,
        string? importType,
        ClaimsPrincipal user,
        IAuthorizationService authorization,
        IImportRepository imports,
        ImportFileStore files,
        ImportQueue queue,
        IAuditLog audit,
        IOptions<ImportOptions> options,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(importType) && request.HasFormContentType)
        {
            importType = request.Form["importType"];
        }

        return await QueueUploadAsync(file, importType, user, authorization, imports, files, queue, audit, options, cancellationToken);
    }

    private static async Task<IResult> QueueUploadAsync(
        IFormFile? file,
        string? importType,
        ClaimsPrincipal user,
        IAuthorizationService authorization,
        IImportRepository imports,
        ImportFileStore files,
        ImportQueue queue,
        IAuditLog audit,
        IOptions<ImportOptions> options,
        CancellationToken cancellationToken)
    {
        var kind = importType?.Trim().ToLowerInvariant();
        if (kind is not (ImportKinds.Assets or ImportKinds.Sensors or ImportKinds.Telemetry or ImportKinds.Combined))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["importType"] = ["Use assets, sensors, or telemetry."]
            });
        }

        var role = Roles.Canonical(user.GetRole());
        if (role == Roles.Manager)
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Managers cannot upload CSV files.");
        }

        if (role != Roles.Admin && kind != ImportKinds.Telemetry)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Only admins can upload assets or sensors.");
        }

        var table = kind switch
        {
            ImportKinds.Sensors => "core.sensors",
            ImportKinds.Telemetry => "telemetry.sensor_readings",
            _ => "core.assets"
        };
        var allowed = await authorization.AuthorizeAsync(user, resource: null, new TablePermissionRequirement(table, "write"));
        if (!allowed.Succeeded)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "This session cannot write that table.");
        }

        var maxBytes = options.Value.MaxFileBytes;
        var fileType = file is null ? null : ImportFileTypes.FromFileName(file.FileName);
        string? problem = file switch
        {
            null => "Attach a .csv file in the 'file' form field.",
            { Length: 0 } => "The file is empty.",
            _ when fileType is null => "Only .csv files can be uploaded.",
            _ when file.Length > maxBytes => $"The file is larger than the {maxBytes / (1024 * 1024)} MB limit.",
            _ when !ImportFileTypes.AllowedContentTypes.Contains(file.ContentType ?? "") =>
                $"Content type '{file.ContentType}' is not accepted for .csv uploads.",
            _ => null
        };

        if (problem is not null)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["file"] = [problem] });
        }

        var userId = user.GetUserId();
        var fileName = Path.GetFileName(file!.FileName);
        var job = await imports.CreateJobAsync(userId, fileName, fileType!, kind, file.Length, cancellationToken);
        await files.SaveAsync(job.Id, job.FileType, file, cancellationToken);
        await queue.EnqueueAsync(job.Id, cancellationToken);
        await audit.WriteAsync(userId, "data_upload", "data_import_job", job.Id.ToString(),
            new { fileName, fileType, importType = kind, sizeBytes = file.Length }, cancellationToken);

        var location = kind == ImportKinds.Combined ? $"/api/data/uploads/{job.Id}" : $"/api/imports/{job.Id}";
        return Results.Accepted(location, job);
    }

    private static async Task<IResult> ListAsync(
        ClaimsPrincipal user,
        IImportRepository imports,
        int? limit,
        CancellationToken cancellationToken)
    {
        var scope = HistoryScope(user);
        return Results.Ok(await imports.ListJobsAsync(Math.Clamp(limit ?? 50, 1, 200), scope, cancellationToken));
    }

    private static async Task<IResult> GetAsync(
        Guid id,
        ClaimsPrincipal user,
        IImportRepository imports,
        CancellationToken cancellationToken)
    {
        var job = await imports.GetJobAsync(id, cancellationToken);
        if (job is null)
        {
            return Results.NotFound();
        }

        var scope = HistoryScope(user);
        return scope is null || job.UserId == scope ? Results.Ok(job) : Results.NotFound();
    }

    /// <summary>Null means every upload. A user id limits history to that user's own uploads.</summary>
    private static Guid? HistoryScope(ClaimsPrincipal user) =>
        Roles.Canonical(user.GetRole()) == Roles.User ? user.GetUserId() : null;
}

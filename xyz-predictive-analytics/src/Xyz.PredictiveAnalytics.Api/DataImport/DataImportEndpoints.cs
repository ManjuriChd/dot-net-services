using System.Security.Claims;
using Microsoft.Extensions.Options;
using Xyz.PredictiveAnalytics.Api.Audit;
using Xyz.PredictiveAnalytics.Api.Auth;

namespace Xyz.PredictiveAnalytics.Api.DataImport;

public static class DataImportEndpoints
{
    public static IEndpointRouteBuilder MapDataImportEndpoints(this IEndpointRouteBuilder app)
    {
        // Admin only: managers and users get 403 even if they call the API directly.
        var group = app.MapGroup("/api/data")
            .WithTags("Data import")
            .RequireAuthorization(Policies.AdminOnly);

        group.MapPost("/upload", UploadAsync)
            .DisableAntiforgery()
            .Accepts<IFormFile>("multipart/form-data")
            .WithSummary("Upload a CSV file to seed industrial data. Admin only; processed in the background.");

        group.MapGet("/uploads", async (IImportRepository imports, int? limit, CancellationToken cancellationToken) =>
                Results.Ok(await imports.ListJobsAsync(Math.Clamp(limit ?? 50, 1, 200), cancellationToken)))
            .WithSummary("Import history, newest first. Admin only.");

        group.MapGet("/uploads/{id:guid}", async (Guid id, IImportRepository imports, CancellationToken cancellationToken) =>
                await imports.GetJobAsync(id, cancellationToken) is { } job ? Results.Ok(job) : Results.NotFound())
            .WithSummary("One import job with its row errors. Admin only.");

        return app;
    }

    private static async Task<IResult> UploadAsync(
        IFormFile? file,
        ClaimsPrincipal user,
        IImportRepository imports,
        ImportFileStore files,
        ImportQueue queue,
        IAuditLog audit,
        IOptions<ImportOptions> options,
        CancellationToken cancellationToken)
    {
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
        var job = await imports.CreateJobAsync(userId, fileName, fileType!, file.Length, cancellationToken);
        await files.SaveAsync(job.Id, job.FileType, file, cancellationToken);
        await queue.EnqueueAsync(job.Id, cancellationToken);
        await audit.WriteAsync(userId, "data_upload", "data_import_job", job.Id.ToString(),
            new { fileName, fileType, sizeBytes = file.Length }, cancellationToken);

        return Results.Accepted($"/api/data/uploads/{job.Id}", job);
    }
}

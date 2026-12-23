using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Xyz.PredictiveAnalytics.Api.Infrastructure;

public static class ExceptionHandling
{
    public static IApplicationBuilder UseXyzExceptionHandler(this IApplicationBuilder app) =>
        app.UseExceptionHandler(exceptionApp =>
        {
            exceptionApp.Run(async context =>
            {
                var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;

                var (status, title, detail) = exception switch
                {
                    BadHttpRequestException badRequest =>
                        (badRequest.StatusCode, "Bad request", badRequest.Message),
                    PostgresException { SqlState: "42P01" or "42883" or "3F000" or "3D000" } =>
                        (StatusCodes.Status503ServiceUnavailable,
                            "Database is not ready",
                            "Apply the scripts in postgres-db-code/xyz-predictive-analytics before calling this API."),
                    NpgsqlException =>
                        (StatusCodes.Status503ServiceUnavailable,
                            "Database is unavailable",
                            "The API could not reach PostgreSQL. Check ConnectionStrings:Xyz and that the server is running."),
                    _ =>
                        (StatusCodes.Status500InternalServerError,
                            "Unexpected error",
                            "The request could not be completed.")
                };

                if (status >= StatusCodes.Status500InternalServerError)
                {
                    context.RequestServices.GetRequiredService<ILoggerFactory>()
                        .CreateLogger("Xyz.PredictiveAnalytics.Api")
                        .LogError(exception, "Request failed");
                }

                context.Response.StatusCode = status;
                await context.Response.WriteAsJsonAsync(
                    new ProblemDetails { Status = status, Title = title, Detail = detail },
                    options: null,
                    contentType: "application/problem+json");
            });
        });
}

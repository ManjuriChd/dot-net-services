using Microsoft.AspNetCore.SignalR;
using Xyz.PredictiveAnalytics.Api.Alerts;
using Xyz.PredictiveAnalytics.Api.Assets;
using Xyz.PredictiveAnalytics.Api.Audit;
using Xyz.PredictiveAnalytics.Api.Auth;
using Xyz.PredictiveAnalytics.Api.Dashboard;
using Xyz.PredictiveAnalytics.Api.DataImport;
using Xyz.PredictiveAnalytics.Api.Infrastructure;
using Xyz.PredictiveAnalytics.Api.Messaging;
using Xyz.PredictiveAnalytics.Api.Simulation;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 20 * 1024 * 1024);

// Hosts such as Render and Railway assign the port through PORT.
if (Environment.GetEnvironmentVariable("PORT") is { Length: > 0 } port)
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
}

builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton(TimeProvider.System);

var connectionString = ConnectionStrings.Normalize(builder.Configuration.GetConnectionString("Xyz"))
    ?? throw new InvalidOperationException(
        "ConnectionStrings:Xyz is not set. Use 'dotnet user-secrets set ConnectionStrings:Xyz \"...\"' " +
        "or the ConnectionStrings__Xyz environment variable.");
builder.Services.AddNpgsqlDataSource(connectionString);

builder.Services.AddXyzAuthentication(builder.Configuration);

builder.Services.Configure<ImportOptions>(builder.Configuration.GetSection(ImportOptions.SectionName));
builder.Services.Configure<SimulatorOptions>(builder.Configuration.GetSection(SimulatorOptions.SectionName));

builder.Services.AddSingleton<IAuditLog, AuditLog>();
builder.Services.AddSingleton<IImportRepository, ImportRepository>();
builder.Services.AddSingleton<IBlueprintImportService, BlueprintImportService>();
builder.Services.AddSingleton<IMessageRepository, MessageRepository>();
builder.Services.AddSingleton<IAlertRepository, AlertRepository>();
builder.Services.AddSingleton<IAssetRepository, AssetRepository>();
builder.Services.AddSingleton<ImportQueue>();
builder.Services.AddSingleton<ImportFileStore>();
builder.Services.AddSingleton<AlarmEvaluator>();

builder.Services.AddSignalR();
builder.Services.AddSingleton<IUserIdProvider, SubjectUserIdProvider>();
builder.Services.AddSingleton<IAlarmNotifier, SignalRAlarmNotifier>();

builder.Services.AddHostedService<ImportWorker>();
builder.Services.AddHostedService<SensorSimulator>();

var corsOrigins = builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? [];
builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy
    .WithOrigins(corsOrigins)
    .AllowAnyHeader()
    .AllowAnyMethod()
    // The refresh token cookie and the SignalR negotiate request need credentials.
    .AllowCredentials()));

var app = builder.Build();

app.UseXyzExceptionHandler();
if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.MapGet("/health", () => Results.Ok(new { status = "ok" })).ExcludeFromDescription();
app.MapAuthEndpoints();
app.MapPermissionEndpoints();
app.MapDataImportEndpoints();
app.MapDashboardEndpoints();
app.MapPlatformEndpoints();
app.MapAssetEndpoints();
app.MapAlertEndpoints();
app.MapMessageEndpoints();
app.MapHub<AlarmHub>(AlarmHub.Path);

app.Run();

public partial class Program;

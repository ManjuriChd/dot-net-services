using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Xyz.PredictiveAnalytics.Api.Messaging;

namespace Xyz.PredictiveAnalytics.Api.Simulation;

public sealed class SimulatorOptions
{
    public const string SectionName = "Simulator";

    public bool Enabled { get; set; }

    public int IntervalSeconds { get; set; } = 15;

    /// <summary>Chance per sensor per tick of an out-of-range spike, so alarms can be demonstrated.</summary>
    public double SpikeProbability { get; set; } = 0.02;
}

/// <summary>
/// Stand-in for live OPC UA / MQTT ingestion: appends a reading per sensor every interval using
/// industrial.simulate_readings, then evaluates alarms for those sensors. Off unless Simulator:Enabled is true.
/// </summary>
public sealed class SensorSimulator(
    NpgsqlDataSource dataSource,
    AlarmEvaluator alarms,
    IAlarmNotifier notifier,
    IOptions<SimulatorOptions> options,
    ILogger<SensorSimulator> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled)
        {
            return;
        }

        logger.LogInformation("Sensor simulator running every {Seconds}s", settings.IntervalSeconds);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, settings.IntervalSeconds)));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var command = dataSource.CreateCommand("SELECT industrial.simulate_readings(@spike)");
                command.Parameters.AddWithValue("spike", NpgsqlDbType.Double, settings.SpikeProbability);
                var sensorIds = await command.ExecuteScalarAsync(stoppingToken) as Guid[] ?? [];
                if (sensorIds.Length == 0)
                {
                    continue;
                }

                await alarms.EvaluateAsync(sensorIds, stoppingToken);
                await notifier.BroadcastReadingsUpdatedAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Simulator tick failed; retrying next interval");
            }
        }
    }
}

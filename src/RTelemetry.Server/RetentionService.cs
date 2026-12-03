using Microsoft.Extensions.Options;
using RTelemetry.Server.Storage;

namespace RTelemetry.Server;

public sealed class RetentionService(IEventStore store, IOptions<TelemetryServerOptions> options,
    TimeProvider time, ILogger<RetentionService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CleanupAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Retention cleanup failed"); }
            try { await Task.Delay(TimeSpan.FromHours(6), time, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    public async Task CleanupAsync(CancellationToken token)
    {
        var now = time.GetUtcNow();
        foreach (var (project, oldest) in await store.OldestByProjectAsync(token))
        {
            if (!options.Value.Projects.TryGetValue(project, out var settings))
            {
                logger.LogWarning("Retention paused for {Project}: project has no configured policy", project);
                continue;
            }
            var days = settings.RetentionDays ?? options.Value.RetentionDays;
            var cutoff = now.AddDays(-days);
            if (oldest > cutoff.AddDays(14)) continue;
            logger.LogWarning("Project {Project}: retention is {Days} days; oldest receipt {OldestUtc} UTC expires by {ExpiryUtc} UTC",
                project, days, oldest, oldest.AddDays(days));
            if (oldest >= cutoff) continue;

            var protectedProject = (settings.RequireExportBeforeDeletion ||
                settings.RequireInstallAuthorization) && !settings.AllowUnexportedDeletion;
            if (protectedProject)
                logger.LogWarning("Retention for {Project} skips expired records without a confirmed export in the last 24 hours", project);
            var count = await store.DeleteBeforeAsync(project, cutoff, protectedProject ? now.AddDays(-1) : null, token);
            if (count > 0) logger.LogInformation("Retention removed {Count} expired events for {Project}", count, project);
        }
    }
}

using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using RTelemetry.Contracts;
using RTelemetry.Server.Storage;

namespace RTelemetry.Server;

public sealed class ProjectExports(IEventStore store, TimeProvider time)
{
    public static Task<IResult> DownloadAsync(string project, DateOnly from, DateOnly to, HttpContext context,
        IOptions<TelemetryServerOptions> options, ProjectExports exports, CancellationToken token) =>
        exports.ExportAsync(project, from, to, false, context, options.Value, token);

    public static Task<IResult> ConfirmAsync(string project, DateOnly from, DateOnly to, HttpContext context,
        IOptions<TelemetryServerOptions> options, ProjectExports exports, CancellationToken token) =>
        exports.ExportAsync(project, from, to, true, context, options.Value, token);

    private async Task<IResult> ExportAsync(string project, DateOnly from, DateOnly to, bool confirm,
        HttpContext context, TelemetryServerOptions options, CancellationToken token)
    {
        if (!IngestEndpoint.KeyMatches(context.Request.Headers["X-RTelemetry-Admin-Key"], options.AdminKey))
            return Results.Unauthorized();
        if (!TelemetrySchema.IsValidName(project) || !options.Projects.ContainsKey(project)) return Results.NotFound();
        if (to < from || to == DateOnly.MaxValue || to.DayNumber - from.DayNumber > 365)
            return Results.BadRequest("Expected an inclusive UTC period of 1 to 366 days");
        context.Response.Headers.CacheControl = "no-store";

        var events = new List<StoredEvent>();
        await foreach (var item in store.ReadAsync(project, from, to, token))
        {
            events.Add(item);
            if (events.Count > 100_000) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }
        var ordered = events.OrderBy(e => e.ReceivedAtUtc).ThenBy(e => e.Id).ToArray();
        var archive = new
        {
            schemaVersion = 1, project, from, to,
            references = new
            {
                eventNames = Values(e => e.Name), platforms = Values(e => e.Platform),
                appVersions = Values(e => e.AppVersion), contentVersions = Values(e => e.ContentVersion),
                propertyNames = events.SelectMany(e => e.Props?.Keys.AsEnumerable() ?? []).Distinct().Order(StringComparer.Ordinal)
            },
            events = ordered
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(archive, TelemetryProtocol.JsonOptions);
        if (!confirm) return Results.File(bytes, "application/json", $"{project}-{from:yyyy-MM-dd}-{to:yyyy-MM-dd}.json");
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (!string.Equals(digest, context.Request.Headers["X-Export-SHA256"], StringComparison.OrdinalIgnoreCase))
            return Results.Conflict(new { error = "Saved archive does not match the current period" });
        await store.MarkExportedAsync(project, ordered.Select(e => new ExportedEvent(e.Id, e.ReceivedAtUtc)).ToArray(),
            time.GetUtcNow(), token);
        return Results.Ok(new { confirmed = ordered.Length });

        IEnumerable<string> Values(Func<StoredEvent, string?> selector) =>
            events.Select(selector).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
    }
}

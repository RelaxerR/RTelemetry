using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RTelemetry.Server.Storage;

namespace RTelemetry.Server.Tests;

public sealed class ExportRetentionTests
{
    [Fact]
    public async Task RemovedProjectKeepsDataEvenWithAPreviousConfirmation()
    {
        using var factory = new ServerFactory();
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<IEventStore>();
        var now = DateTimeOffset.UtcNow;
        var batch = ServerTests.Batch();
        var row = StoredEvent.From(batch, batch.Events[0], now.AddDays(-100)) with { Project = "retired" };
        await store.AppendAsync([row], default);
        await store.MarkExportedAsync(row.Project, [new(row.Id, row.ReceivedAtUtc)], now, default);
        var cleanup = factory.Services.GetServices<IHostedService>().OfType<RetentionService>().Single();
        await cleanup.CleanupAsync(default);
        Assert.Equal(1, await store.DeleteInstallAsync(batch.InstallId, default));
    }

    [Fact]
    public async Task ConfirmedPeriodOnlyAllowsDeletionOfCoveredExpiredReceipts()
    {
        using var factory = new ServerFactory();
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RTelemetry:Projects:test:RetentionDays"] = "30",
                ["RTelemetry:Projects:test:RequireExportBeforeDeletion"] = "true"
            })));
        using var client = host.CreateClient();
        var store = host.Services.GetRequiredService<IEventStore>();
        var cleanup = host.Services.GetServices<IHostedService>().OfType<RetentionService>().Single();
        var now = DateTimeOffset.UtcNow;
        var batch = ServerTests.Batch();
        var old = StoredEvent.From(batch, batch.Events[0], now.AddDays(-40));
        // JSON Lines допускает повторный Id. Из другого периода этот повтор не выгружался.
        await store.AppendAsync([old, old with { ReceivedAtUtc = now.AddDays(-45) },
            old with { ReceivedAtUtc = now }], default);
        await cleanup.CleanupAsync(default);
        var day = old.ReceivedAtUtc.ToString("yyyy-MM-dd");
        var route = "/v1/admin/projects/test/export";
        var query = $"?from={day}&to={day}";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(route + query)).StatusCode);
        client.DefaultRequestHeaders.Add("X-RTelemetry-Admin-Key", "admin-test-key");
        var bytes = await client.GetByteArrayAsync(route + query);
        Assert.Equal(bytes, await client.GetByteArrayAsync(route + query));
        using var document = JsonDocument.Parse(bytes);
        Assert.Single(document.RootElement.GetProperty("events").EnumerateArray());
        Assert.Contains("ui.miss", document.RootElement.GetProperty("references").GetProperty("eventNames").ToString());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsync(route + "/confirm" + query, null)).StatusCode);
        await cleanup.CleanupAsync(default);
        Assert.Equal(bytes, await client.GetByteArrayAsync(route + query));
        client.DefaultRequestHeaders.Add("X-Export-SHA256", Convert.ToHexString(SHA256.HashData(bytes)));
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(route + "/confirm" + query, null)).StatusCode);
        await cleanup.CleanupAsync(default);
        Assert.Equal(2, await store.DeleteInstallAsync(batch.InstallId, default));
    }
}

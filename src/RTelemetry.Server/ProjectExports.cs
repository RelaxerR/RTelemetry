using System.Security.Cryptography;
using System.Text;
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

        if (!confirm)
            return Results.Stream(stream => WriteArchiveAsync(stream, project, from, to, null, token),
                "application/json", $"{project}-{from:yyyy-MM-dd}-{to:yyyy-MM-dd}.json");

        var expected = context.Request.Headers["X-Export-SHA256"].ToString();
        if (expected.Length != 64 || !expected.All(Uri.IsHexDigit))
            return Results.Conflict(new { error = "Expected SHA-256 of the saved archive" });

        // Until the complete digest matches, retain only row identities in a private, disposable scratch file.
        // A second database scan could mark rows inserted after hashing.
        var fileOptions = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite,
            Share = FileShare.None, Options = FileOptions.DeleteOnClose | FileOptions.SequentialScan };
        if (!OperatingSystem.IsWindows())
            fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var rows = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), fileOptions);
        using var hash = SHA256.Create();
        await using (var digest = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write))
        using (var writer = new BinaryWriter(rows, Encoding.UTF8, leaveOpen: true))
        {
            await WriteArchiveAsync(digest, project, from, to, writer, token);
            await digest.FlushFinalBlockAsync(token);
            if (!string.Equals(Convert.ToHexString(hash.Hash!), expected, StringComparison.OrdinalIgnoreCase))
                return Results.Conflict(new { error = "Saved archive does not match the current period" });
        }

        var confirmedAt = time.GetUtcNow();
        rows.Position = 0;
        using var reader = new BinaryReader(rows);
        var chunk = new List<ExportedEvent>(4096);
        long confirmed = 0;
        while (rows.Position < rows.Length)
        {
            chunk.Add(new(new Guid(reader.ReadBytes(16)), new DateTimeOffset(reader.ReadInt64(), TimeSpan.Zero)));
            if (chunk.Count < chunk.Capacity && rows.Position < rows.Length) continue;
            await store.MarkExportedAsync(project, chunk.ToArray(), confirmedAt, token);
            confirmed += chunk.Count;
            chunk.Clear();
        }
        return Results.Ok(new { confirmed });
    }

    private async Task WriteArchiveAsync(Stream output, string project, DateOnly from, DateOnly to,
        BinaryWriter? identities, CancellationToken token)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        var platforms = new SortedSet<string>(StringComparer.Ordinal);
        var versions = new SortedSet<string>(StringComparer.Ordinal);
        var content = new SortedSet<string>(StringComparer.Ordinal);
        var properties = new SortedSet<string>(StringComparer.Ordinal);

        await using var json = new Utf8JsonWriter(output);
        json.WriteStartObject();
        json.WriteNumber("schemaVersion", 1);
        json.WriteString("project", project);
        json.WriteString("from", from.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        json.WriteString("to", to.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        json.WriteStartArray("events");
        await foreach (var item in store.ReadAsync(project, from, to, token))
        {
            json.WriteRawValue(JsonSerializer.SerializeToUtf8Bytes(item, TelemetryProtocol.JsonOptions), skipInputValidation: true);
            names.Add(item.Name);
            platforms.Add(item.Platform);
            versions.Add(item.AppVersion);
            if (item.ContentVersion is not null) content.Add(item.ContentVersion);
            if (item.Props is not null) properties.UnionWith(item.Props.Keys);
            identities?.Write(item.Id.ToByteArray());
            identities?.Write(item.ReceivedAtUtc.UtcTicks);
            if (json.BytesPending >= 32 * 1024) await json.FlushAsync(token);
        }
        json.WriteEndArray();
        json.WritePropertyName("references");
        json.WriteRawValue(JsonSerializer.SerializeToUtf8Bytes(new { eventNames = names, platforms,
            appVersions = versions, contentVersions = content, propertyNames = properties }), skipInputValidation: true);
        json.WriteEndObject();
        await json.FlushAsync(token);
    }
}

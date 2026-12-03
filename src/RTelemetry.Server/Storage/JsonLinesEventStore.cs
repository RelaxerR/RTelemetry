using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Options;
using RTelemetry.Contracts;

namespace RTelemetry.Server.Storage;

/// <summary>
/// Временное хранилище первой версии: файл на проект и день приёма,
/// <c>{DataDirectory}/{project}/{yyyy-MM-dd}.jsonl</c>, одна строка — одно событие.
/// Дедупликации по Id нет (повторная отправка после обрыва даст дубль) — её даст PostgreSQL.
/// </summary>
public sealed class JsonLinesEventStore : IEventStore
{
    private sealed record JsonLine : StoredEvent
    {
        public DateTimeOffset? ExportConfirmedAtUtc { get; init; }
    }

    private readonly string _root;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public JsonLinesEventStore(IOptions<TelemetryServerOptions> options, IHostEnvironment environment)
    {
        _root = Path.GetFullPath(options.Value.DataDirectory, environment.ContentRootPath);
        Directory.CreateDirectory(_root);
    }

    public async Task<int> AppendAsync(IReadOnlyList<StoredEvent> events, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            var allowed = events.GroupBy(e => e.InstallId)
                .Where(group => !File.Exists(DeletedInstallPath(group.Key))).SelectMany(group => group).ToList();
            foreach (var group in allowed.GroupBy(e => (e.Project, Day: DateOnly.FromDateTime(e.ReceivedAtUtc.UtcDateTime))))
            {
                var directory = Path.Combine(_root, group.Key.Project);
                Directory.CreateDirectory(directory);
                var lines = group.Select(e => JsonSerializer.Serialize(e, TelemetryProtocol.JsonOptions));
                await File.AppendAllLinesAsync(FilePath(group.Key.Project, group.Key.Day), lines, cancellationToken);
            }
            return allowed.Count;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async IAsyncEnumerable<StoredEvent> ReadAsync(
        string? project,
        DateOnly from,
        DateOnly to,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string[] projects = project is not null
            ? [project]
            : Directory.EnumerateDirectories(_root).Select(Path.GetFileName).OfType<string>().ToArray();

        foreach (var p in projects)
        {
            if (!TelemetrySchema.IsValidName(p)) continue;

            for (var day = from; day <= to; day = day.AddDays(1))
            {
                var path = FilePath(p, day);
                if (!File.Exists(path)) continue;

                // FileShare.ReadWrite: файл может дописываться приёмом прямо во время чтения.
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                while (await reader.ReadLineAsync(cancellationToken) is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    StoredEvent? e;
                    try
                    {
                        e = JsonSerializer.Deserialize<StoredEvent>(line, TelemetryProtocol.JsonOptions);
                    }
                    catch (JsonException)
                    {
                        continue; // недописанная последняя строка
                    }

                    if (e is not null) yield return e;
                }
            }
        }
    }

    public Task<int> DeleteInstallAsync(Guid installId, CancellationToken cancellationToken) =>
        RewriteAsync(e => e.InstallId == installId ? null : e, cancellationToken, installId);

    public async Task<Dictionary<string, DateTimeOffset>> OldestByProjectAsync(CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, DateTimeOffset>();
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            foreach (var directory in Directory.EnumerateDirectories(_root))
            {
                var project = Path.GetFileName(directory);
                if (!TelemetrySchema.IsValidName(project)) continue;
                foreach (var file in Directory.EnumerateFiles(directory, "*.jsonl").Order(StringComparer.Ordinal))
                {
                    if (new FileInfo(file).Length == 0) continue;
                    if (!DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(file), "yyyy-MM-dd",
                        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day)) continue;
                    result[project] = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
                    break;
                }
            }
        }
        finally { _writeLock.Release(); }
        return result;
    }

    public Task<int> DeleteBeforeAsync(string project, DateTimeOffset cutoff, DateTimeOffset? confirmedSince, CancellationToken cancellationToken) =>
        RewriteAsync(e => e.Project == project && e.ReceivedAtUtc < cutoff &&
            (confirmedSince == null || e.ExportConfirmedAtUtc > confirmedSince) ? null : e, cancellationToken, project: project);

    public Task MarkExportedAsync(string project, ExportedEvent[] events, DateTimeOffset confirmedAt, CancellationToken cancellationToken)
    {
        var covered = events.ToHashSet();
        return RewriteAsync(e => e.Project == project && covered.Contains(new(e.Id, e.ReceivedAtUtc)) &&
            (e.ExportConfirmedAtUtc == null || e.ExportConfirmedAtUtc < confirmedAt)
            ? e with { ExportConfirmedAtUtc = confirmedAt } : e, cancellationToken, project: project);
    }

    private async Task<int> RewriteAsync(Func<JsonLine, JsonLine?> transform, CancellationToken cancellationToken,
        Guid? installId = null, string? project = null)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            if (installId is { } id)
            {
                var marker = DeletedInstallPath(id);
                Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
                using var stream = new FileStream(marker, FileMode.OpenOrCreate, FileAccess.Write);
                stream.Flush(flushToDisk: true);
            }
            var deleted = 0;
            var directoryToScan = project is null ? _root : Path.Combine(_root, project);
            if (!Directory.Exists(directoryToScan)) return 0;
            foreach (var file in Directory.EnumerateFiles(directoryToScan, "*.jsonl", SearchOption.AllDirectories))
            {
                var retained = new List<string>();
                var changed = false;
                foreach (var line in await File.ReadAllLinesAsync(file, cancellationToken))
                {
                    JsonLine? item;
                    try { item = JsonSerializer.Deserialize<JsonLine>(line, TelemetryProtocol.JsonOptions); }
                    catch (JsonException) { retained.Add(line); continue; }
                    var updated = item is null ? null : transform(item);
                    if (ReferenceEquals(item, updated)) retained.Add(line);
                    else
                    {
                        changed = true;
                        if (updated is null) deleted++;
                        else retained.Add(JsonSerializer.Serialize(updated, TelemetryProtocol.JsonOptions));
                    }
                }
                if (!changed) continue;
                var temporary = file + ".tmp";
                try
                {
                    await File.WriteAllLinesAsync(temporary, retained, cancellationToken);
                    File.Move(temporary, file, overwrite: true);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            return deleted;
        }
        finally { _writeLock.Release(); }
    }

    private string FilePath(string project, DateOnly day) =>
        Path.Combine(_root, project, $"{day:yyyy-MM-dd}.jsonl");

    private string DeletedInstallPath(Guid installId) => Path.Combine(_root, ".deleted-installs", installId.ToString("N"));
}

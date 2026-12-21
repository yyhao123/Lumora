using System.Text;
using System.Text.Json;

namespace Shiguang.Core.Ai;

/// <summary>
/// Local audit trail for AI sends: time, tier, feature, tool names,
/// item counts, provider host, outcome. Deliberately no question,
/// no payload, no answer, no key — the log proves what class of
/// data left the device without itself becoming a copy of it.
/// </summary>
public interface IAiAuditLog
{
    Task AppendAsync(AiAuditEntryDto entry, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AiAuditEntryDto>> ReadRecentAsync(
        int maxCount = 50, CancellationToken cancellationToken = default);
}

/// <summary>Append-only JSON-lines file beside the database; never synced.</summary>
public sealed class FileAiAuditLog(string filePath) : IAiAuditLog
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task AppendAsync(
        AiAuditEntryDto entry, CancellationToken cancellationToken = default)
    {
        var line = JsonSerializer.Serialize(
            entry, AiJsonContext.Default.AiAuditEntryDto) + "\n";
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.AppendAllTextAsync(
                filePath, line, Encoding.UTF8, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AiAuditEntryDto>> ReadRecentAsync(
        int maxCount = 50, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath))
        {
            return [];
        }

        var lines = await File.ReadAllLinesAsync(filePath, cancellationToken)
            .ConfigureAwait(false);
        var entries = new List<AiAuditEntryDto>();
        foreach (var line in lines.Reverse())
        {
            if (entries.Count >= maxCount || string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                var entry = JsonSerializer.Deserialize(
                    line, AiJsonContext.Default.AiAuditEntryDto);
                if (entry is not null)
                {
                    entries.Add(entry);
                }
            }
            catch (JsonException)
            {
                // A torn last line (kill mid-append) is skipped, not fatal.
            }
        }

        return entries;
    }
}

/// <summary>In-memory audit log for tests.</summary>
public sealed class InMemoryAiAuditLog : IAiAuditLog
{
    public List<AiAuditEntryDto> Entries { get; } = [];

    public Task AppendAsync(
        AiAuditEntryDto entry, CancellationToken cancellationToken = default)
    {
        Entries.Add(entry);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<AiAuditEntryDto>> ReadRecentAsync(
        int maxCount = 50, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AiAuditEntryDto>>(
            Entries.AsEnumerable().Reverse().Take(maxCount).ToList());
}

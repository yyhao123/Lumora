using Microsoft.Data.Sqlite;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

public sealed class SqliteDiaryRepository : IDiaryRepository
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private bool _schemaReady;

    public SqliteDiaryRepository(StorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var directory = Path.GetDirectoryName(options.DatabasePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        SQLitePCL.Batteries_V2.Init();
        _connectionString = new SqliteConnectionStringBuilder { DataSource = options.DatabasePath }.ToString();
    }

    public async Task<IReadOnlyList<DiaryEntry>> ListAsync(CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Title, Content, CreatedAt, UpdatedAt
            FROM DiaryEntries
            ORDER BY UpdatedAt DESC;
            """;

        var entries = new List<DiaryEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(ReadEntry(reader));
        }

        return entries;
    }

    public async Task<IReadOnlyList<DiaryEntry>> ListByDateAsync(DateOnly date, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Title, Content, CreatedAt, UpdatedAt
            FROM DiaryEntries
            WHERE substr(CreatedAt, 1, 10) = $date
            ORDER BY UpdatedAt DESC;
            """;
        command.Parameters.AddWithValue("$date", date.ToString("yyyy-MM-dd"));

        var entries = new List<DiaryEntry>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(ReadEntry(reader));
        }

        return entries;
    }

    public async Task<DiaryEntry?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Title, Content, CreatedAt, UpdatedAt
            FROM DiaryEntries
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", id.ToString());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadEntry(reader) : null;
    }

    public async Task SaveAsync(DiaryEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        var now = DateTimeOffset.UtcNow;
        if (entry.CreatedAt == default)
        {
            entry.CreatedAt = now;
        }

        entry.UpdatedAt = now;

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO DiaryEntries (Id, Title, Content, CreatedAt, UpdatedAt)
            VALUES ($id, $title, $content, $createdAt, $updatedAt)
            ON CONFLICT(Id) DO UPDATE SET
                Title = excluded.Title,
                Content = excluded.Content,
                UpdatedAt = excluded.UpdatedAt;
            """;
        command.Parameters.AddWithValue("$id", entry.Id.ToString());
        command.Parameters.AddWithValue("$title", entry.Title);
        command.Parameters.AddWithValue("$content", entry.Content);
        command.Parameters.AddWithValue("$createdAt", entry.CreatedAt.ToString("O"));
        command.Parameters.AddWithValue("$updatedAt", entry.UpdatedAt.ToString("O"));

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM DiaryEntries WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        if (_schemaReady)
        {
            return;
        }

        await _schemaLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_schemaReady)
            {
                return;
            }

            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS DiaryEntries (
                    Id TEXT NOT NULL PRIMARY KEY,
                    Title TEXT NOT NULL,
                    Content TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS DiaryTags (
                    Id TEXT NOT NULL PRIMARY KEY,
                    Name TEXT NOT NULL UNIQUE
                );

                CREATE TABLE IF NOT EXISTS DiaryEntryTags (
                    EntryId TEXT NOT NULL,
                    TagId TEXT NOT NULL,
                    PRIMARY KEY (EntryId, TagId)
                );

                CREATE TABLE IF NOT EXISTS DiaryAttachments (
                    Id TEXT NOT NULL PRIMARY KEY,
                    DiaryEntryId TEXT NOT NULL,
                    FileName TEXT NOT NULL,
                    LocalPath TEXT NOT NULL,
                    ContentType TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL
                );
                """;

            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            _schemaReady = true;
        }
        finally
        {
            _schemaLock.Release();
        }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static DiaryEntry ReadEntry(SqliteDataReader reader)
    {
        return new DiaryEntry
        {
            Id = Guid.Parse(reader.GetString(0)),
            Title = reader.GetString(1),
            Content = reader.GetString(2),
            CreatedAt = DateTimeOffset.Parse(reader.GetString(3)),
            UpdatedAt = DateTimeOffset.Parse(reader.GetString(4))
        };
    }
}

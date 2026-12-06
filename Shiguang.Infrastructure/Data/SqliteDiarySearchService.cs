using Microsoft.Data.Sqlite;
using Shiguang.Core.Entries;
using Shiguang.Core.Services;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

public sealed class SqliteDiarySearchService : IDiarySearchService
{
    private readonly StorageOptions _options;

    public SqliteDiarySearchService(StorageOptions options)
    {
        _options = options;
    }

    public async Task<IReadOnlyList<DiarySearchResult>> SearchAsync(string keyword, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return [];
        }

        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _options.DatabasePath }.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Title, Content, UpdatedAt
            FROM DiaryEntries
            WHERE DeletedAt IS NULL AND (Title LIKE $keyword OR Content LIKE $keyword)
            ORDER BY UpdatedAt DESC
            LIMIT 50;
            """;
        command.Parameters.AddWithValue("$keyword", $"%{keyword.Trim()}%");

        var results = new List<DiarySearchResult>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var content = reader.GetString(2);
            var preview = content.Length <= 120 ? content : content[..120];
            results.Add(new DiarySearchResult(
                Guid.Parse(reader.GetString(0)),
                reader.GetString(1),
                preview.Replace(Environment.NewLine, " "),
                DateTimeOffset.Parse(reader.GetString(3))));
        }

        return results;
    }
}

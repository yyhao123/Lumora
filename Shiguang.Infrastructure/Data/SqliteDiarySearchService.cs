using Microsoft.Data.Sqlite;
using Shiguang.Core.Entries;
using Shiguang.Core.Services;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// Full-text search over diary entries.
///
/// Primary path: the FTS5 index (<see cref="DatabaseMigrator.SearchIndexTable"/>)
/// built by the v3 migration and kept in sync by the repositories. The index
/// uses the trigram tokenizer, so a keyword of 3+ characters matches as a
/// substring — including inside Chinese text, which the default tokenizer
/// cannot segment.
///
/// Fallback path (LIKE over title/body/mood/tag names) is used when the
/// keyword is shorter than a trigram (1–2 characters, common for Chinese
/// words) or when the bundled SQLite has no FTS5. Both paths apply the same
/// structured filters and return results newest diary date first.
/// </summary>
public sealed class SqliteDiarySearchService : IDiarySearchService
{
    private const int ResultLimit = 100;

    private readonly StorageOptions _options;

    public SqliteDiarySearchService(StorageOptions options)
    {
        _options = options;
    }

    public Task<IReadOnlyList<DiarySearchResult>> SearchAsync(string keyword, CancellationToken cancellationToken = default)
    {
        return SearchAsync(new DiarySearchQuery(keyword), cancellationToken);
    }

    public async Task<IReadOnlyList<DiarySearchResult>> SearchAsync(DiarySearchQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var keyword = query.Keyword.Trim();
        var hasFilters = query.CategoryId is not null || query.UncategorizedOnly || query.TagId is not null
            || !string.IsNullOrWhiteSpace(query.Mood) || query.DateFrom is not null || query.DateTo is not null;
        if (keyword.Length == 0 && !hasFilters)
        {
            return [];
        }

        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);

        var useFts = keyword.Length >= 3
            && await SearchIndexUpdater.IndexExistsAsync(connection, cancellationToken).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        var conditions = new List<string> { "e.DeletedAt IS NULL" };
        if (useFts)
        {
            conditions.Add($"e.Id IN (SELECT EntryId FROM {DatabaseMigrator.SearchIndexTable} WHERE {DatabaseMigrator.SearchIndexTable} MATCH $match)");
            command.Parameters.AddWithValue("$match", BuildMatchExpression(keyword));
        }
        else if (keyword.Length > 0)
        {
            conditions.Add("""
                (e.Title LIKE $keyword OR e.Content LIKE $keyword OR e.Mood LIKE $keyword
                 OR EXISTS (SELECT 1 FROM DiaryEntryTags et JOIN DiaryTags t ON t.Id = et.TagId
                            WHERE et.EntryId = e.Id AND t.Name LIKE $keyword))
                """);
            command.Parameters.AddWithValue("$keyword", $"%{keyword}%");
        }

        AddFilterConditions(command, conditions, query);

        command.CommandText = $"""
            SELECT e.Id, e.Title, e.Content, e.DiaryDate, e.Mood, e.UpdatedAt
            FROM DiaryEntries e
            WHERE {string.Join(" AND ", conditions)}
            ORDER BY e.DiaryDate DESC, e.UpdatedAt DESC
            LIMIT {ResultLimit};
            """;

        var results = new List<DiarySearchResult>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var plainText = TextStatistics.ToPlainText(reader.GetString(2));
            results.Add(new DiarySearchResult(
                Guid.Parse(reader.GetString(0)),
                reader.GetString(1),
                BuildSnippet(plainText, keyword),
                DateOnly.Parse(reader.GetString(3)),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                DateTimeOffset.Parse(reader.GetString(5))));
        }

        return results;
    }

    private static void AddFilterConditions(SqliteCommand command, List<string> conditions, DiarySearchQuery query)
    {
        if (query.UncategorizedOnly)
        {
            conditions.Add("e.CategoryId IS NULL");
        }
        else if (query.CategoryId is { } categoryId)
        {
            conditions.Add("e.CategoryId = $categoryId");
            command.Parameters.AddWithValue("$categoryId", categoryId.ToString());
        }

        if (query.TagId is { } tagId)
        {
            conditions.Add("EXISTS (SELECT 1 FROM DiaryEntryTags et WHERE et.EntryId = e.Id AND et.TagId = $tagId)");
            command.Parameters.AddWithValue("$tagId", tagId.ToString());
        }

        if (!string.IsNullOrWhiteSpace(query.Mood))
        {
            conditions.Add("e.Mood = $mood");
            command.Parameters.AddWithValue("$mood", query.Mood);
        }

        if (query.DateFrom is { } from)
        {
            conditions.Add("e.DiaryDate >= $dateFrom");
            command.Parameters.AddWithValue("$dateFrom", from.ToString("yyyy-MM-dd"));
        }

        if (query.DateTo is { } to)
        {
            conditions.Add("e.DiaryDate <= $dateTo");
            command.Parameters.AddWithValue("$dateTo", to.ToString("yyyy-MM-dd"));
        }
    }

    /// <summary>
    /// Builds an FTS5 MATCH expression: the keyword as a quoted phrase
    /// (with the trigram tokenizer a phrase is a substring query). Embedded
    /// quotes are escaped by doubling, per FTS5 string syntax.
    /// </summary>
    private static string BuildMatchExpression(string keyword)
    {
        return $"\"{keyword.Replace("\"", "\"\"")}\"";
    }

    /// <summary>
    /// A readable snippet: when the keyword occurs in the body, a window
    /// around its first occurrence; otherwise the start of the text.
    /// </summary>
    private static string BuildSnippet(string plainText, string keyword)
    {
        var compact = string.Join(" ", plainText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (compact.Length == 0)
        {
            return string.Empty;
        }

        const int window = 120;
        if (keyword.Length > 0)
        {
            var index = compact.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
            if (index > 0)
            {
                var start = Math.Max(0, index - window / 3);
                var length = Math.Min(window, compact.Length - start);
                var snippet = compact.Substring(start, length);
                return (start > 0 ? "…" : string.Empty) + snippet
                    + (start + length < compact.Length ? "…" : string.Empty);
            }
        }

        return compact.Length <= window ? compact : compact[..window] + "…";
    }

    private async Task<SqliteConnection> OpenMigratedConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _options.DatabasePath }.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await DatabaseMigrator.EnsureMigratedAsync(connection, cancellationToken).ConfigureAwait(false);
        return connection;
    }
}

using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Shiguang.Core.DiaryEncryption;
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
/// structured filters and return results newest diary date first. A 1–2
/// character keyword cannot form a trigram, so while unlocked the fallback
/// also LIKE-matches the index table's plaintext ContentText — that is the
/// only place an encrypted row's body exists in searchable form, and
/// without this arm a two-character Chinese word (「魂穿」 inside
/// 「魂穿16」) could never match an encrypted body even with a complete
/// index. The scan is over the index content only, on an explicit search
/// tap; locked state never touches the index table (metadata only).
///
/// Phase 3 B2 (plan §六.1/§六.3): the <c>Encryption</c> column gates
/// every content read. The LIKE fallback never matches an encrypted
/// row's <c>Content</c> (it holds base64, which would yield false
/// positives), and a snippet is never built from ciphertext — encrypted
/// rows come back with an empty snippet. The full double gate (locked
/// state: metadata-only search) and the unlock-triggered index rebuild
/// are B4's job; B2 only guarantees no ciphertext ever leaks through
/// this service.
/// </summary>
public sealed class SqliteDiarySearchService : IDiarySearchService
{
    private const int ResultLimit = 100;

    private readonly StorageOptions _options;
    private readonly IDiaryEncryptionSession? _encryptionSession;

    /// <param name="encryptionSession">
    /// The diary session (Phase 3 B4, plan §六.3 double gate). Null
    /// means "no encryption session" — the pre-encryption behavior:
    /// every row is treated as plaintext. The production graph always
    /// wires the session, so the locked gate is live there.
    /// </param>
    public SqliteDiarySearchService(StorageOptions options, IDiaryEncryptionSession? encryptionSession = null)
    {
        _options = options;
        _encryptionSession = encryptionSession;
    }

    public Task<IReadOnlyList<DiarySearchResult>> SearchAsync(string keyword, CancellationToken cancellationToken = default)
    {
        return SearchAsync(new DiarySearchQuery(keyword), cancellationToken);
    }

    public async Task<IReadOnlyList<DiarySearchResult>> SearchAsync(DiarySearchQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var keyword = query.Keyword.Trim();
        var hasFilters = query.CategoryId is not null || query.UncategorizedOnly || (query.TagId is not null || query.TagIds is { Count: > 0 })
            || !string.IsNullOrWhiteSpace(query.Mood) || query.DateFrom is not null || query.DateTo is not null;
        if (keyword.Length == 0 && !hasFilters)
        {
            return [];
        }

        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Phase 3 B4 (plan §六.3 double gate): locked state searches
        // metadata only — Title / TagNames / Mood. The FTS index holds
        // plaintext ContentText even for plaintext rows, so it is off
        // limits entirely while locked; the LIKE path below drops its
        // Content clause too. Unlocked state keeps the B2 paths.
        var locked = DiaryEntryLockGate.IsLocked(_encryptionSession);
        var indexExists = await SearchIndexUpdater.IndexExistsAsync(connection, cancellationToken).ConfigureAwait(false);
        var useFts = !locked && keyword.Length >= 3 && indexExists;
        // 1–2 character keyword (below trigram length) while unlocked:
        // LIKE over the index's plaintext ContentText, so encrypted
        // bodies are substring-searchable too once the rebuild has
        // indexed them. Locked state never reads the index table.
        var useShortKeywordIndexLike = !locked && keyword.Length is >= 1 and <= 2 && indexExists;

        await using var command = connection.CreateCommand();
        var conditions = new List<string> { "e.DeletedAt IS NULL" };
        if (useFts)
        {
            // The FTS match covers plaintext rows and rebuilt
            // encrypted rows (their ContentText is back in the index).
            // The OR arm keeps encrypted rows findable by their
            // plaintext metadata while the rebuild has not reached
            // them yet (§五.3/M18: a search must not miss an encrypted
            // hit because another row is still plaintext) — their
            // content is NOT matched here; it joins the results only
            // once the rebuild has indexed it.
            conditions.Add($"""
                (e.Id IN (SELECT EntryId FROM {DatabaseMigrator.SearchIndexTable} WHERE {DatabaseMigrator.SearchIndexTable} MATCH $match)
                 OR (e.Encryption = 1 AND (e.Title LIKE $keyword OR e.Mood LIKE $keyword
                     OR EXISTS (SELECT 1 FROM DiaryEntryTags et JOIN DiaryTags t ON t.Id = et.TagId
                                WHERE et.EntryId = e.Id AND t.Name LIKE $keyword))))
                """);
            command.Parameters.AddWithValue("$match", BuildMatchExpression(keyword));
            command.Parameters.AddWithValue("$keyword", $"%{keyword}%");
        }
        else if (keyword.Length > 0)
        {
            // B2 gate: an encrypted row's Content is a base64 envelope —
            // matching substrings inside it would be false positives
            // (and the snippet built from it would leak ciphertext).
            // B4 locked gate: while locked the Content clause drops for
            // plaintext rows too — locked search is metadata only.
            conditions.Add(locked
                ? """
                (e.Title LIKE $keyword OR e.Mood LIKE $keyword
                 OR EXISTS (SELECT 1 FROM DiaryEntryTags et JOIN DiaryTags t ON t.Id = et.TagId
                            WHERE et.EntryId = e.Id AND t.Name LIKE $keyword))
                """
                : $"""
                (e.Title LIKE $keyword OR (e.Encryption = 0 AND e.Content LIKE $keyword) OR e.Mood LIKE $keyword
                 OR EXISTS (SELECT 1 FROM DiaryEntryTags et JOIN DiaryTags t ON t.Id = et.TagId
                            WHERE et.EntryId = e.Id AND t.Name LIKE $keyword)
                 {(useShortKeywordIndexLike
                     ? $"OR e.Id IN (SELECT EntryId FROM {DatabaseMigrator.SearchIndexTable} WHERE ContentText LIKE $indexKeyword ESCAPE '\\')"
                     : string.Empty)})
                """);
            command.Parameters.AddWithValue("$keyword", $"%{keyword}%");
            if (useShortKeywordIndexLike)
            {
                command.Parameters.AddWithValue(
                    "$indexKeyword", $"%{EscapeLikeKeyword(keyword)}%");
            }
        }

        AddFilterConditions(command, conditions, query);

        command.CommandText = $"""
            SELECT e.Id, e.Title, e.Content, e.DiaryDate, e.Mood, e.UpdatedAt, e.Encryption,
                   e.DirectoryId, COALESCE(d.Name, '')
            FROM DiaryEntries e
            LEFT JOIN DiaryDirectories d ON d.Id = e.DirectoryId AND d.DeletedAt IS NULL
            WHERE {string.Join(" AND ", conditions)}
            ORDER BY e.DiaryDate DESC, e.UpdatedAt DESC
            LIMIT {ResultLimit};
            """;

        var results = new List<DiarySearchResult>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            // B2 gate: a snippet is never built from ciphertext. B4
            // (plan §六.3/§六.4): while unlocked, an encrypted row's
            // snippet is built from the plaintext decrypted through
            // the session — never from the stored base64 — so a
            // content hit shows context again and a row whose
            // ciphertext fails authentication is classified
            // DecryptionFailed (the UI renders 「无法解密」) instead of
            // silently showing 「已加密」. While locked no decryption
            // is attempted: the preview stays empty and IsEncrypted
            // tells the UI to render the 「已加密」 mark.
            var encrypted = reader.GetInt32(6) != 0;
            var entryId = Guid.Parse(reader.GetString(0));
            var plainText = encrypted ? string.Empty : TextStatistics.ToPlainText(reader.GetString(2));
            var decryptionFailed = false;
            if (encrypted && _encryptionSession is { IsUnlocked: true })
            {
                try
                {
                    plainText = TextStatistics.ToPlainText(_encryptionSession.DecryptContent(entryId, reader.GetString(2)));
                }
                catch (CryptographicException)
                {
                    decryptionFailed = true;
                }
                catch (InvalidOperationException)
                {
                    // Locked between the gate check and the call: the
                    // row keeps the locked treatment below.
                }
            }

            results.Add(new DiarySearchResult(
                entryId,
                reader.GetString(1),
                encrypted && decryptionFailed ? string.Empty : BuildSnippet(plainText, keyword),
                DateOnly.Parse(reader.GetString(3)),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                DateTimeOffset.Parse(reader.GetString(5)),
                IsEncrypted: encrypted,
                DecryptionFailed: decryptionFailed,
                DirectoryId: Guid.TryParse(reader.GetString(7), out var directoryId)
                    ? directoryId : Guid.Empty,
                DirectoryName: reader.GetString(8)));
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

        // Multi-tag filter (desktop filter redesign): every selected
        // tag must be present (AND), matching the chips' semantics.
        var tagIds = query.TagIds is { Count: > 0 } ids
            ? ids
            : query.TagId is { } single ? [single] : [];
        for (var i = 0; i < tagIds.Count; i++)
        {
            conditions.Add($"EXISTS (SELECT 1 FROM DiaryEntryTags et WHERE et.EntryId = e.Id AND et.TagId = $tagId{i})");
            command.Parameters.AddWithValue($"$tagId{i}", tagIds[i].ToString());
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
    /// <summary>Escapes LIKE wildcards so a 1–2 character keyword matches literally.</summary>
    private static string EscapeLikeKeyword(string keyword)
    {
        return keyword
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
    }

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

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;

namespace Shiguang.Core.AiAccess;

/// <summary>
/// The single action layer every AI entry point goes through (MCP
/// bridge today; voice accounting / AppFunctions / App Intents later
/// are thin adapters over this). Pipeline per call: master switch →
/// client usable → lock state → per-directory permission → size/rate
/// limits → execute → audit. Directory content is data, never
/// instructions: permission decisions read only the grant table, so
/// text inside a document cannot widen access.
///
/// Phase-2 scope: list / search / read / create / append. While the
/// diary is locked every tool refuses with LOCKED (the encrypted
/// inbox is phase 3) — an external process never sees plaintext
/// from a locked book, and never silently writes into it either.
/// </summary>
public sealed class AiActionService
{
    public const int MaxContentBytes = 200 * 1024;
    public const int MaxTitleChars = 200;
    public const int MaxTags = 20;
    public const int MaxSearchLimit = 50;

    private readonly IDirectoryRepository _directories;
    private readonly IDiaryRepository _entries;
    private readonly IDiaryTagRepository? _tags;
    private readonly IAiAccessStore _store;
    private readonly Func<bool> _isUnlocked;
    private readonly Func<DateTimeOffset> _now;

    // Per-client sliding-window rate limits, counted here (the app
    // side) because the bridge process can be restarted to reset
    // any counter it kept.
    private readonly ConcurrentDictionary<Guid, Queue<DateTimeOffset>> _callWindows = new();
    private readonly ConcurrentDictionary<Guid, Queue<DateTimeOffset>> _writeWindows = new();

    public AiActionService(
        IDirectoryRepository directories,
        IDiaryRepository entries,
        IAiAccessStore store,
        Func<bool> isUnlocked,
        IDiaryTagRepository? tags = null,
        Func<DateTimeOffset>? now = null)
    {
        _directories = directories;
        _entries = entries;
        _store = store;
        _isUnlocked = isUnlocked;
        _tags = tags;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>Verifies a presented token; returns the client or null. Updates last-used on success.</summary>
    public async Task<AiClientRecord?> AuthenticateAsync(
        string? token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var now = _now();
        foreach (var client in await _store.ListClientsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (client.IsUsable(now) && AiToken.Matches(token, client.TokenHash))
            {
                await _store.TouchClientAsync(client.Id, now, cancellationToken).ConfigureAwait(false);
                return client;
            }
        }

        return null;
    }

    public async Task<AiActionResult<IReadOnlyList<AiDirectoryInfo>>> ListDirectoriesAsync(
        AiClientRecord client, CancellationToken cancellationToken = default)
    {
        if (await GateAsync(client, "list_directories", write: false, cancellationToken).ConfigureAwait(false)
            is { } failure)
        {
            return AiActionResult<IReadOnlyList<AiDirectoryInfo>>.Fail(failure.Code, failure.Message);
        }

        var grants = await GrantsAsync(client, cancellationToken).ConfigureAwait(false);
        var directories = await _directories.ListAsync(cancellationToken).ConfigureAwait(false);
        var result = directories
            .Where(d => grants.GetValueOrDefault(d.Id) != AiPermissionLevel.Off)
            .Select(d =>
            {
                var level = grants[d.Id];
                return new AiDirectoryInfo(
                    d.Id, d.Name,
                    d.Kind == DirectoryKind.Diary ? "diary" : "knowledge",
                    level.ToWire(),
                    // Write-only directories report no count: even
                    // the number of documents is information.
                    level.CanRead() ? d.EntryCount : null);
            })
            .ToList();
        await AuditAsync(client, "list_directories", "read", null, null,
            $"{{\"count\":{result.Count}}}", "ok", cancellationToken).ConfigureAwait(false);
        return AiActionResult<IReadOnlyList<AiDirectoryInfo>>.Success(result);
    }

    public async Task<AiActionResult<AiSearchResult>> SearchEntriesAsync(
        AiClientRecord client, string query, Guid? directoryId = null,
        string? tag = null, int limit = 20, int offset = 0,
        CancellationToken cancellationToken = default)
    {
        if (await GateAsync(client, "search_entries", write: false, cancellationToken).ConfigureAwait(false)
            is { } failure)
        {
            return AiActionResult<AiSearchResult>.Fail(failure.Code, failure.Message);
        }

        query = (query ?? string.Empty).Trim();
        if (query.Length is 0 or > 200)
        {
            return AiActionResult<AiSearchResult>.Fail(
                AiErrorCodes.ValidationError, "query 不能为空且不超过 200 字。");
        }

        limit = Math.Clamp(limit, 1, MaxSearchLimit);
        offset = Math.Max(0, offset);

        var grants = await GrantsAsync(client, cancellationToken).ConfigureAwait(false);
        var directories = await _directories.ListAsync(cancellationToken).ConfigureAwait(false);
        var readable = directories
            .Where(d => grants.GetValueOrDefault(d.Id).CanRead())
            .ToList();
        if (directoryId is { } wanted)
        {
            // A directory the client cannot read is indistinguishable
            // from a missing one.
            readable = readable.Where(d => d.Id == wanted).ToList();
            if (readable.Count == 0)
            {
                await AuditAsync(client, "search_entries", "denied", wanted, null,
                    null, AiErrorCodes.NotFound, cancellationToken).ConfigureAwait(false);
                return AiActionResult<AiSearchResult>.Fail(
                    AiErrorCodes.NotFound, "目录不存在或未授权，请先用 list_directories 查看可用目录。");
            }
        }

        var tagNames = _tags is null
            ? new Dictionary<Guid, IReadOnlyList<string>>()
            : await _tags.GetTagNamesByEntryAsync(cancellationToken).ConfigureAwait(false);

        var hits = new List<AiSearchHit>();
        foreach (var directory in readable)
        {
            var entries = await _directories.ListEntriesAsync(directory.Id, cancellationToken)
                .ConfigureAwait(false);
            foreach (var entry in entries)
            {
                if (entry.DeletedAt is not null || entry.DecryptionFailed)
                {
                    continue;
                }

                var entryTags = tagNames.GetValueOrDefault(entry.Id) ?? [];
                if (!string.IsNullOrWhiteSpace(tag)
                    && !entryTags.Contains(tag.Trim(), StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                var plain = PlainText(entry);
                var titleHit = entry.Title.Contains(query, StringComparison.OrdinalIgnoreCase);
                var bodyIndex = plain.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                if (!titleHit && bodyIndex < 0)
                {
                    continue;
                }

                hits.Add(new AiSearchHit(
                    entry.Id, directory.Id, directory.Name, entry.Title,
                    entry.DiaryDate.ToString("yyyy-MM-dd"),
                    Snippet(plain, bodyIndex),
                    VersionOf(entry)));
            }
        }

        var page = hits.Skip(offset).Take(limit).ToList();
        await AuditAsync(client, "search_entries", "search", directoryId, null,
            $"{{\"query\":{JsonString(query)},\"hits\":{hits.Count}}}", "ok", cancellationToken)
            .ConfigureAwait(false);
        return AiActionResult<AiSearchResult>.Success(new AiSearchResult(page, hits.Count));
    }

    public async Task<AiActionResult<AiEntryContent>> ReadEntryAsync(
        AiClientRecord client, Guid entryId, CancellationToken cancellationToken = default)
    {
        if (await GateAsync(client, "read_entry", write: false, cancellationToken).ConfigureAwait(false)
            is { } failure)
        {
            return AiActionResult<AiEntryContent>.Fail(failure.Code, failure.Message);
        }

        var entry = await _entries.GetByIdAsync(entryId, cancellationToken).ConfigureAwait(false);
        var grants = await GrantsAsync(client, cancellationToken).ConfigureAwait(false);
        if (entry is null || entry.DeletedAt is not null
            || !grants.GetValueOrDefault(entry.DirectoryId).CanRead())
        {
            await AuditAsync(client, "read_entry", "denied", entry?.DirectoryId, entryId,
                null, AiErrorCodes.NotFound, cancellationToken).ConfigureAwait(false);
            return AiActionResult<AiEntryContent>.Fail(
                AiErrorCodes.NotFound, "文档不存在或所在目录未授权。");
        }

        var directory = await _directories.GetAsync(entry.DirectoryId, cancellationToken)
            .ConfigureAwait(false);
        var content = entry.EditorMode == EntryEditorMode.Markdown
            ? entry.Content
            : PlainText(entry);
        var truncated = Encoding.UTF8.GetByteCount(content) > MaxContentBytes;
        if (truncated)
        {
            content = TruncateUtf8(content, MaxContentBytes);
        }

        var tagNames = _tags is null
            ? []
            : (await _tags.GetTagNamesByEntryAsync(cancellationToken).ConfigureAwait(false))
                .GetValueOrDefault(entry.Id) ?? [];

        await AuditAsync(client, "read_entry", "read", entry.DirectoryId, entry.Id,
            $"{{\"title\":{JsonString(entry.Title)}}}", "ok", cancellationToken).ConfigureAwait(false);
        return AiActionResult<AiEntryContent>.Success(new AiEntryContent(
            entry.Id, entry.DirectoryId, directory?.Name ?? string.Empty, entry.Title,
            entry.DiaryDate.ToString("yyyy-MM-dd"), tagNames, content,
            VersionOf(entry), entry.UpdatedAt.ToString("O"), entry.Source, truncated));
    }

    public async Task<AiActionResult<AiCreateResult>> CreateEntryAsync(
        AiClientRecord client, Guid directoryId, string title, string contentMarkdown,
        DateOnly? date = null, IReadOnlyList<string>? tags = null, string? idempotencyKey = null,
        CancellationToken cancellationToken = default)
    {
        if (await GateAsync(client, "create_entry", write: true, cancellationToken).ConfigureAwait(false)
            is { } failure)
        {
            return AiActionResult<AiCreateResult>.Fail(failure.Code, failure.Message);
        }

        title = (title ?? string.Empty).Trim();
        contentMarkdown ??= string.Empty;
        if (title.Length is 0 or > MaxTitleChars)
        {
            return AiActionResult<AiCreateResult>.Fail(
                AiErrorCodes.ValidationError, $"title 不能为空且不超过 {MaxTitleChars} 字。");
        }

        if (Encoding.UTF8.GetByteCount(contentMarkdown) > MaxContentBytes)
        {
            return AiActionResult<AiCreateResult>.Fail(
                AiErrorCodes.PayloadTooLarge, "正文超过 200KB 上限，请拆分文档。");
        }

        var grants = await GrantsAsync(client, cancellationToken).ConfigureAwait(false);
        var level = grants.GetValueOrDefault(directoryId);
        var directory = await _directories.GetAsync(directoryId, cancellationToken).ConfigureAwait(false);
        if (directory is null || level == AiPermissionLevel.Off)
        {
            await AuditAsync(client, "create_entry", "denied", directoryId, null,
                null, AiErrorCodes.NotFound, cancellationToken).ConfigureAwait(false);
            return AiActionResult<AiCreateResult>.Fail(
                AiErrorCodes.NotFound, "目录不存在或未授权，请先用 list_directories 查看可用目录。");
        }

        if (!level.CanWrite())
        {
            await AuditAsync(client, "create_entry", "denied", directoryId, null,
                null, AiErrorCodes.PermissionDenied, cancellationToken).ConfigureAwait(false);
            return AiActionResult<AiCreateResult>.Fail(
                AiErrorCodes.PermissionDenied, $"「{directory.Name}」对你是只读的，不能写入。请让用户在时光里调整权限。");
        }

        if (!string.IsNullOrWhiteSpace(idempotencyKey)
            && await _store.FindIdempotentEntryAsync(client.Id, idempotencyKey, cancellationToken)
                .ConfigureAwait(false) is { } existingId
            && await _entries.GetByIdAsync(existingId, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            return AiActionResult<AiCreateResult>.Success(
                new AiCreateResult(existing.Id, VersionOf(existing), AlreadyExisted: true));
        }

        var now = _now();
        var entry = new DiaryEntry
        {
            Title = title,
            Content = contentMarkdown,
            EditorMode = EntryEditorMode.Markdown,
            DiaryDate = date ?? DateOnly.FromDateTime(now.LocalDateTime),
            DirectoryId = directoryId,
            Source = EntrySources.ForAiClient(client.Id),
            CreatedAt = now,
            UpdatedAt = now,
        };
        await _entries.SaveAsync(entry, cancellationToken).ConfigureAwait(false);

        if (_tags is not null && tags is { Count: > 0 })
        {
            foreach (var tagName in tags.Select(t => t.Trim())
                         .Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).Take(MaxTags))
            {
                var tag = await _tags.GetOrCreateAsync(tagName, cancellationToken).ConfigureAwait(false);
                await _tags.AssignAsync(entry.Id, tag.Id, cancellationToken).ConfigureAwait(false);
            }
        }

        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            await _store.RecordIdempotentEntryAsync(
                client.Id, idempotencyKey, entry.Id, cancellationToken).ConfigureAwait(false);
        }

        await AuditAsync(client, "create_entry", "create", directoryId, entry.Id,
            $"{{\"title\":{JsonString(title)},\"chars\":{contentMarkdown.Length}}}", "ok",
            cancellationToken).ConfigureAwait(false);
        return AiActionResult<AiCreateResult>.Success(
            new AiCreateResult(entry.Id, VersionOf(entry), AlreadyExisted: false));
    }

    public async Task<AiActionResult<AiAppendResult>> AppendEntryAsync(
        AiClientRecord client, Guid entryId, string contentMarkdown,
        CancellationToken cancellationToken = default)
    {
        if (await GateAsync(client, "append_entry", write: true, cancellationToken).ConfigureAwait(false)
            is { } failure)
        {
            return AiActionResult<AiAppendResult>.Fail(failure.Code, failure.Message);
        }

        contentMarkdown ??= string.Empty;
        if (contentMarkdown.Trim().Length == 0)
        {
            return AiActionResult<AiAppendResult>.Fail(
                AiErrorCodes.ValidationError, "追加内容不能为空。");
        }

        if (Encoding.UTF8.GetByteCount(contentMarkdown) > MaxContentBytes)
        {
            return AiActionResult<AiAppendResult>.Fail(
                AiErrorCodes.PayloadTooLarge, "追加内容超过 200KB 上限。");
        }

        var entry = await _entries.GetByIdAsync(entryId, cancellationToken).ConfigureAwait(false);
        var grants = await GrantsAsync(client, cancellationToken).ConfigureAwait(false);
        var level = entry is null
            ? AiPermissionLevel.Off
            : grants.GetValueOrDefault(entry.DirectoryId);
        if (entry is null || entry.DeletedAt is not null || level == AiPermissionLevel.Off)
        {
            await AuditAsync(client, "append_entry", "denied", entry?.DirectoryId, entryId,
                null, AiErrorCodes.NotFound, cancellationToken).ConfigureAwait(false);
            return AiActionResult<AiAppendResult>.Fail(
                AiErrorCodes.NotFound, "文档不存在或所在目录未授权。");
        }

        // Write-only is a drop box: it may only extend documents it
        // created itself, never append to the user's own writing.
        var ownCreation = EntrySources.TryGetAiClientId(entry.Source, out var creator)
                          && creator == client.Id;
        if (!level.CanWrite() || (level == AiPermissionLevel.WriteOnly && !ownCreation))
        {
            await AuditAsync(client, "append_entry", "denied", entry.DirectoryId, entryId,
                null, AiErrorCodes.PermissionDenied, cancellationToken).ConfigureAwait(false);
            return AiActionResult<AiAppendResult>.Fail(
                AiErrorCodes.PermissionDenied,
                level == AiPermissionLevel.WriteOnly
                    ? "只写投递只能追加到你自己创建的文档。"
                    : "该目录对你是只读的，不能写入。");
        }

        if (entry.DecryptionFailed)
        {
            return AiActionResult<AiAppendResult>.Fail(
                AiErrorCodes.ValidationError, "该文档当前无法解密，不能追加。");
        }

        entry.Content = entry.EditorMode == EntryEditorMode.Markdown
            ? JoinMarkdown(entry.Content, contentMarkdown)
            : entry.Content + string.Concat(contentMarkdown
                .Split('\n')
                .Select(line => $"<p>{WebUtility.HtmlEncode(line.TrimEnd('\r'))}</p>"));
        entry.UpdatedAt = _now();
        await _entries.SaveAsync(entry, cancellationToken).ConfigureAwait(false);

        await AuditAsync(client, "append_entry", "append", entry.DirectoryId, entry.Id,
            $"{{\"title\":{JsonString(entry.Title)},\"chars\":{contentMarkdown.Length}}}", "ok",
            cancellationToken).ConfigureAwait(false);
        return AiActionResult<AiAppendResult>.Success(new AiAppendResult(entry.Id, VersionOf(entry)));
    }

    // ---- pipeline helpers ----

    private sealed record GateFailure(string Code, string Message);

    private async Task<GateFailure?> GateAsync(
        AiClientRecord client, string tool, bool write, CancellationToken cancellationToken)
    {
        if (!await _store.GetMasterEnabledAsync(cancellationToken).ConfigureAwait(false))
        {
            await AuditAsync(client, tool, "denied", null, null, null,
                AiErrorCodes.Disabled, cancellationToken).ConfigureAwait(false);
            return new GateFailure(AiErrorCodes.Disabled,
                "时光的 AI 接入总开关已关闭。请让用户在时光设置里开启。");
        }

        if (!client.IsUsable(_now()))
        {
            return new GateFailure(AiErrorCodes.Unauthorized,
                "接入令牌已撤销或过期，请让用户在时光里重新配对。");
        }

        if (!_isUnlocked())
        {
            await AuditAsync(client, tool, "denied", null, null, null,
                AiErrorCodes.Locked, cancellationToken).ConfigureAwait(false);
            return new GateFailure(AiErrorCodes.Locked,
                "时光当前已锁定。请让用户先解锁时光，再重试。");
        }

        if (!TryConsume(_callWindows, client.Id, limit: 60)
            || (write && !TryConsume(_writeWindows, client.Id, limit: 20)))
        {
            await AuditAsync(client, tool, "denied", null, null, null,
                AiErrorCodes.RateLimited, cancellationToken).ConfigureAwait(false);
            return new GateFailure(AiErrorCodes.RateLimited, "调用太频繁，请稍后再试。");
        }

        return null;
    }

    private bool TryConsume(
        ConcurrentDictionary<Guid, Queue<DateTimeOffset>> windows, Guid clientId, int limit)
    {
        var queue = windows.GetOrAdd(clientId, _ => new Queue<DateTimeOffset>());
        var now = _now();
        lock (queue)
        {
            while (queue.Count > 0 && queue.Peek() < now.AddMinutes(-1))
            {
                queue.Dequeue();
            }

            if (queue.Count >= limit)
            {
                return false;
            }

            queue.Enqueue(now);
            return true;
        }
    }

    private async Task<Dictionary<Guid, AiPermissionLevel>> GrantsAsync(
        AiClientRecord client, CancellationToken cancellationToken)
    {
        var rows = await _store.ListPermissionsAsync(client.Id, cancellationToken)
            .ConfigureAwait(false);
        return rows.ToDictionary(r => r.DirectoryId, r => r.Level);
    }

    private Task AuditAsync(
        AiClientRecord client, string tool, string action, Guid? directoryId,
        Guid? entryId, string? detail, string result, CancellationToken cancellationToken) =>
        _store.AppendAuditAsync(new AiAuditRecord
        {
            ClientId = client.Id,
            Tool = tool,
            Action = action,
            DirectoryId = directoryId,
            EntryId = entryId,
            Detail = detail,
            Result = result,
            CreatedAt = _now(),
        }, cancellationToken);

    /// <summary>Version token for optimistic checks: the entry's update stamp.</summary>
    internal static string VersionOf(DiaryEntry entry) => entry.UpdatedAt.ToString("O");

    private static string JoinMarkdown(string existing, string addition)
    {
        if (string.IsNullOrWhiteSpace(existing))
        {
            return addition;
        }

        return existing.TrimEnd() + "\n\n" + addition.TrimStart();
    }

    private static string PlainText(DiaryEntry entry)
    {
        if (entry.EditorMode == EntryEditorMode.Markdown)
        {
            return entry.Content;
        }

        // Rich-text entries store HTML; strip tags for search/read.
        var builder = new StringBuilder(entry.Content.Length);
        var inTag = false;
        foreach (var ch in entry.Content)
        {
            if (ch == '<')
            {
                inTag = true;
            }
            else if (ch == '>')
            {
                inTag = false;
                builder.Append('\n');
            }
            else if (!inTag)
            {
                builder.Append(ch);
            }
        }

        return WebUtility.HtmlDecode(builder.ToString());
    }

    private static string Snippet(string plain, int matchIndex)
    {
        if (plain.Length == 0)
        {
            return string.Empty;
        }

        if (matchIndex < 0)
        {
            return plain[..Math.Min(200, plain.Length)].Replace('\n', ' ');
        }

        var start = Math.Max(0, matchIndex - 60);
        var length = Math.Min(200, plain.Length - start);
        var prefix = start > 0 ? "…" : string.Empty;
        return prefix + plain.Substring(start, length).Replace('\n', ' ');
    }

    private static string TruncateUtf8(string text, int maxBytes)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length <= maxBytes)
        {
            return text;
        }

        var cut = maxBytes;
        while (cut > 0 && (bytes[cut] & 0xC0) == 0x80)
        {
            cut--;
        }

        return Encoding.UTF8.GetString(bytes, 0, cut);
    }

    private static string JsonString(string value) =>
        "\"" + System.Text.Json.JsonEncodedText.Encode(value).ToString() + "\"";
}

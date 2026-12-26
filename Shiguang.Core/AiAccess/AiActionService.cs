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
/// Directories nest (v23): grants are stored on top-level
/// directories only and every check below resolves the target
/// directory's root ancestor first, so a subdirectory inherits its
/// root's grant and an unauthorized tree is invisible whole (names
/// and counts included). list_directories returns each authorized
/// root with its whole subtree (parentId/path/depth included);
/// create_entry may write into a subdirectory, search covers the
/// authorized readable subtrees.
///
/// Scope: list / search / read / create / append / update / delete
/// (phase 3 slim: update is whole-entry replace with an optimistic
/// version check, delete goes to the recycle bin — no version
/// history, no audit undo, by user ruling). Update/delete need the
/// ReadWrite tier: WriteOnly is a drop box and must never rewrite
/// or remove existing entries, Read cannot write. While the diary
/// is locked every tool refuses with LOCKED (no inbox, by user
/// ruling) — an external process never sees plaintext from a
/// locked book, and never silently writes into it either.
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

    /// <summary>
    /// Verifies a presented token; returns the client or null.
    /// Updates last-used on success. Failures are audited (batch 3:
    /// unknown / revoked / expired tokens are all recorded; the
    /// response stays uniform and never reveals which). An unknown
    /// token audits under <see cref="Guid.Empty"/> with no directory,
    /// so the audit page shows 未知令牌 and no directory name.
    /// </summary>
    public async Task<AiClientRecord?> AuthenticateAsync(
        string? token, CancellationToken cancellationToken = default, string? tool = null)
    {
        var now = _now();
        if (!string.IsNullOrWhiteSpace(token))
        {
            foreach (var client in await _store.ListClientsAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!AiToken.Matches(token, client.TokenHash))
                {
                    continue;
                }

                if (client.IsUsable(now))
                {
                    await _store.TouchClientAsync(client.Id, now, cancellationToken)
                        .ConfigureAwait(false);
                    return client;
                }

                await AuditRawAsync(client.Id, tool ?? "authenticate", "denied", null, null,
                    Detail(("reason", client.RevokedAt is not null
                        ? "revoked_token" : "expired_token")),
                    AiErrorCodes.Unauthorized, cancellationToken).ConfigureAwait(false);
                return null;
            }
        }

        await AuditRawAsync(Guid.Empty, tool ?? "authenticate", "denied", null, null,
            Detail(("reason", "unknown_token")),
            AiErrorCodes.Unauthorized, cancellationToken).ConfigureAwait(false);
        return null;
    }

    /// <summary>
    /// Audits a dispatcher-level refusal (unknown tool, malformed
    /// arguments) for an authenticated client (batch 3).
    /// </summary>
    public Task AuditValidationDeniedAsync(
        AiClientRecord client, string tool, string reason,
        CancellationToken cancellationToken = default) =>
        AuditAsync(client, tool, "denied", null, null,
            Detail(("reason", reason)), AiErrorCodes.ValidationError, cancellationToken);

    public async Task<AiActionResult<IReadOnlyList<AiDirectoryInfo>>> ListDirectoriesAsync(
        AiClientRecord client, CancellationToken cancellationToken = default)
    {
        if (await GateAsync(client, "list_directories", write: false, cancellationToken).ConfigureAwait(false)
            is { } failure)
        {
            return AiActionResult<IReadOnlyList<AiDirectoryInfo>>.Fail(failure.Code, failure.Message);
        }

        var (grants, directories, tree) = await LoadTreeAsync(client, cancellationToken)
            .ConfigureAwait(false);
        var byId = directories.ToDictionary(d => d.Id);
        var order = directories
            .Select((d, index) => (d.Id, index))
            .ToDictionary(x => x.Id, x => x.index);
        var children = DirectoryTree.ChildrenOf(tree);

        // Depth-first from each authorized root, siblings in
        // repository order, so the client reads a coherent tree.
        // A root without a grant contributes nothing at all — its
        // name and its children's names/counts stay hidden.
        var result = new List<AiDirectoryInfo>();
        var stack = new Stack<Guid>();
        foreach (var root in directories
                     .Where(d => tree[d.Id].ParentId is null
                                 && grants.GetValueOrDefault(d.Id) != AiPermissionLevel.Off)
                     .OrderByDescending(d => order[d.Id]))
        {
            stack.Push(root.Id);
        }

        while (stack.Count > 0)
        {
            var id = stack.Pop();
            var directory = byId[id];
            var node = tree[id];
            var level = grants.GetValueOrDefault(node.RootId);
            result.Add(new AiDirectoryInfo(
                directory.Id, directory.Name,
                node.Kind == DirectoryKind.Diary ? "diary" : "knowledge",
                level.ToWire(),
                // Write-only directories report no count: even
                // the number of documents is information.
                level.CanRead() ? directory.EntryCount : null,
                node.ParentId, node.Path, node.Depth));
            if (children.TryGetValue(id, out var childIds))
            {
                foreach (var childId in childIds.OrderByDescending(c => order[c]))
                {
                    stack.Push(childId);
                }
            }
        }

        await AuditAsync(client, "list_directories", "read", null, null,
            Detail(("count", result.Count)), "ok", cancellationToken).ConfigureAwait(false);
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
            await AuditAsync(client, "search_entries", "denied", directoryId, null,
                Detail(("reason", "invalid_query"), ("queryChars", query.Length)),
                AiErrorCodes.ValidationError, cancellationToken).ConfigureAwait(false);
            return AiActionResult<AiSearchResult>.Fail(
                AiErrorCodes.ValidationError, "query 不能为空且不超过 200 字。");
        }

        limit = Math.Clamp(limit, 1, MaxSearchLimit);
        offset = Math.Max(0, offset);

        var (grants, directories, tree) = await LoadTreeAsync(client, cancellationToken)
            .ConfigureAwait(false);
        // Readable = every directory whose ROOT grant can read;
        // the whole authorized subtree is searchable.
        var readableIds = directories
            .Where(d => LevelFor(tree, grants, d.Id).CanRead())
            .Select(d => d.Id)
            .ToHashSet();
        if (directoryId is { } wanted)
        {
            // A directory the client cannot read is indistinguishable
            // from a missing one. Scoping to a directory searches
            // its whole subtree, matching the rollup entry counts.
            readableIds.IntersectWith(DirectoryTree.SubtreeIds(tree, wanted));
            if (readableIds.Count == 0)
            {
                await AuditAsync(client, "search_entries", "denied", wanted, null,
                    Detail(("reason", "directory_not_authorized"),
                        ("level", LevelFor(tree, grants, wanted).ToWire())),
                    AiErrorCodes.NotFound, cancellationToken).ConfigureAwait(false);
                return AiActionResult<AiSearchResult>.Fail(
                    AiErrorCodes.NotFound, "目录不存在或未授权，请先用 list_directories 查看可用目录。");
            }
        }

        var tagNames = _tags is null
            ? new Dictionary<Guid, IReadOnlyList<string>>()
            : await _tags.GetTagNamesByEntryAsync(cancellationToken).ConfigureAwait(false);

        var hits = new List<AiSearchHit>();
        foreach (var directory in directories.Where(d => readableIds.Contains(d.Id)))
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
            Detail(("query", query), ("hits", hits.Count),
                ("dirPath", PathFor(tree, directoryId))),
            "ok", cancellationToken).ConfigureAwait(false);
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
        var (grants, directories, tree) = await LoadTreeAsync(client, cancellationToken)
            .ConfigureAwait(false);
        if (entry is null || entry.DeletedAt is not null
            || !LevelFor(tree, grants, entry.DirectoryId).CanRead())
        {
            await AuditAsync(client, "read_entry", "denied", entry?.DirectoryId, entryId,
                Detail(("reason", entry is null || entry.DeletedAt is not null
                        ? "entry_not_found" : "directory_not_authorized"),
                    ("level", entry is null
                        ? null : LevelFor(tree, grants, entry.DirectoryId).ToWire())),
                AiErrorCodes.NotFound, cancellationToken).ConfigureAwait(false);
            return AiActionResult<AiEntryContent>.Fail(
                AiErrorCodes.NotFound, "文档不存在或所在目录未授权。");
        }

        var directory = directories.FirstOrDefault(d => d.Id == entry.DirectoryId);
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
            Detail(("title", entry.Title), ("chars", content.Length),
                ("dirPath", PathFor(tree, entry.DirectoryId)),
                ("level", LevelFor(tree, grants, entry.DirectoryId).ToWire())), "ok", cancellationToken).ConfigureAwait(false);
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
            await AuditAsync(client, "create_entry", "denied", directoryId, null,
                Detail(("reason", "invalid_title"), ("titleChars", title.Length)),
                AiErrorCodes.ValidationError, cancellationToken).ConfigureAwait(false);
            return AiActionResult<AiCreateResult>.Fail(
                AiErrorCodes.ValidationError, $"title 不能为空且不超过 {MaxTitleChars} 字。");
        }

        if (Encoding.UTF8.GetByteCount(contentMarkdown) > MaxContentBytes)
        {
            await AuditAsync(client, "create_entry", "denied", directoryId, null,
                Detail(("reason", "payload_too_large"), ("chars", contentMarkdown.Length)),
                AiErrorCodes.PayloadTooLarge, cancellationToken).ConfigureAwait(false);
            return AiActionResult<AiCreateResult>.Fail(
                AiErrorCodes.PayloadTooLarge, "正文超过 200KB 上限，请拆分文档。");
        }

        var (grants, directories, tree) = await LoadTreeAsync(client, cancellationToken)
            .ConfigureAwait(false);
        // Writing into a subdirectory is allowed when its root
        // grant can write; the entry lands in that subdirectory.
        var level = LevelFor(tree, grants, directoryId);
        var directory = directories.FirstOrDefault(d => d.Id == directoryId);
        if (directory is null || level == AiPermissionLevel.Off)
        {
            await AuditAsync(client, "create_entry", "denied", directoryId, null,
                Detail(("reason", "directory_not_authorized"), ("level", level.ToWire())),
                AiErrorCodes.NotFound, cancellationToken).ConfigureAwait(false);
            return AiActionResult<AiCreateResult>.Fail(
                AiErrorCodes.NotFound, "目录不存在或未授权，请先用 list_directories 查看可用目录。");
        }

        if (!level.CanWrite())
        {
            await AuditAsync(client, "create_entry", "denied", directoryId, null,
                Detail(("reason", "read_only"), ("dirPath", PathFor(tree, directoryId)),
                    ("level", level.ToWire())),
                AiErrorCodes.PermissionDenied, cancellationToken).ConfigureAwait(false);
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
            Detail(("title", title), ("chars", contentMarkdown.Length),
                ("dirPath", PathFor(tree, directoryId)), ("level", level.ToWire())), "ok",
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
            await AuditAsync(client, "append_entry", "denied", null, entryId,
                Detail(("reason", "empty_content")),
                AiErrorCodes.ValidationError, cancellationToken).ConfigureAwait(false);
            return AiActionResult<AiAppendResult>.Fail(
                AiErrorCodes.ValidationError, "追加内容不能为空。");
        }

        if (Encoding.UTF8.GetByteCount(contentMarkdown) > MaxContentBytes)
        {
            await AuditAsync(client, "append_entry", "denied", null, entryId,
                Detail(("reason", "payload_too_large"), ("chars", contentMarkdown.Length)),
                AiErrorCodes.PayloadTooLarge, cancellationToken).ConfigureAwait(false);
            return AiActionResult<AiAppendResult>.Fail(
                AiErrorCodes.PayloadTooLarge, "追加内容超过 200KB 上限。");
        }

        var entry = await _entries.GetByIdAsync(entryId, cancellationToken).ConfigureAwait(false);
        var (grants, _, tree) = await LoadTreeAsync(client, cancellationToken)
            .ConfigureAwait(false);
        var level = entry is null
            ? AiPermissionLevel.Off
            : LevelFor(tree, grants, entry.DirectoryId);
        if (entry is null || entry.DeletedAt is not null || level == AiPermissionLevel.Off)
        {
            await AuditAsync(client, "append_entry", "denied", entry?.DirectoryId, entryId,
                Detail(("reason", entry is null || entry.DeletedAt is not null
                        ? "entry_not_found" : "directory_not_authorized"),
                    ("level", level.ToWire())),
                AiErrorCodes.NotFound, cancellationToken).ConfigureAwait(false);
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
                Detail(("reason", level == AiPermissionLevel.WriteOnly
                        ? "write_only_not_own" : "read_only"),
                    ("dirPath", PathFor(tree, entry.DirectoryId)), ("level", level.ToWire())),
                AiErrorCodes.PermissionDenied, cancellationToken).ConfigureAwait(false);
            return AiActionResult<AiAppendResult>.Fail(
                AiErrorCodes.PermissionDenied,
                level == AiPermissionLevel.WriteOnly
                    ? "只写投递只能追加到你自己创建的文档。"
                    : "该目录对你是只读的，不能写入。");
        }

        if (entry.DecryptionFailed)
        {
            await AuditAsync(client, "append_entry", "denied", entry.DirectoryId, entryId,
                Detail(("reason", "decryption_failed"),
                    ("dirPath", PathFor(tree, entry.DirectoryId)), ("level", level.ToWire())),
                AiErrorCodes.ValidationError, cancellationToken).ConfigureAwait(false);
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
            Detail(("title", entry.Title), ("chars", contentMarkdown.Length),
                ("dirPath", PathFor(tree, entry.DirectoryId)), ("level", level.ToWire())), "ok",
            cancellationToken).ConfigureAwait(false);
        return AiActionResult<AiAppendResult>.Success(new AiAppendResult(entry.Id, VersionOf(entry)));
    }


    public async Task<AiActionResult<AiUpdateResult>> UpdateEntryAsync(
        AiClientRecord client, Guid entryId, string title, string contentMarkdown,
        string? expectedVersion = null, CancellationToken cancellationToken = default)
    {
        if (await GateAsync(client, "update_entry", write: true, cancellationToken).ConfigureAwait(false)
            is { } failure)
        {
            return AiActionResult<AiUpdateResult>.Fail(failure.Code, failure.Message);
        }

        title = (title ?? string.Empty).Trim();
        contentMarkdown ??= string.Empty;
        if (title.Length is 0 or > MaxTitleChars)
        {
            await AuditAsync(client, "update_entry", "denied", null, entryId,
                Detail(("reason", "invalid_title"), ("titleChars", title.Length)),
                AiErrorCodes.ValidationError, cancellationToken).ConfigureAwait(false);
            return AiActionResult<AiUpdateResult>.Fail(
                AiErrorCodes.ValidationError, $"title 不能为空且不超过 {MaxTitleChars} 字。");
        }

        if (Encoding.UTF8.GetByteCount(contentMarkdown) > MaxContentBytes)
        {
            await AuditAsync(client, "update_entry", "denied", null, entryId,
                Detail(("reason", "payload_too_large"), ("chars", contentMarkdown.Length)),
                AiErrorCodes.PayloadTooLarge, cancellationToken).ConfigureAwait(false);
            return AiActionResult<AiUpdateResult>.Fail(
                AiErrorCodes.PayloadTooLarge, "正文超过 200KB 上限，请拆分文档。");
        }

        var (entry, level, tree, error) = await ResolveWritableEntryAsync(
            client, "update_entry", entryId, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return AiActionResult<AiUpdateResult>.Fail(error.Value.Code, error.Value.Message);
        }

        if (entry!.DecryptionFailed)
        {
            await AuditAsync(client, "update_entry", "denied", entry.DirectoryId, entryId,
                Detail(("reason", "decryption_failed"),
                    ("dirPath", PathFor(tree, entry.DirectoryId)), ("level", level.ToWire())),
                AiErrorCodes.ValidationError, cancellationToken).ConfigureAwait(false);
            return AiActionResult<AiUpdateResult>.Fail(
                AiErrorCodes.ValidationError, "该文档当前无法解密，不能修改。");
        }

        // Optimistic check: the version read_entry/search returned.
        // A mismatch means someone (user or another AI) changed the
        // entry since; refuse instead of silently overwriting.
        if (!string.IsNullOrWhiteSpace(expectedVersion)
            && !string.Equals(expectedVersion.Trim(), VersionOf(entry), StringComparison.Ordinal))
        {
            await AuditAsync(client, "update_entry", "denied", entry.DirectoryId, entryId,
                Detail(("reason", "version_conflict"), ("title", entry.Title),
                    ("dirPath", PathFor(tree, entry.DirectoryId)), ("level", level.ToWire())),
                AiErrorCodes.VersionConflict, cancellationToken).ConfigureAwait(false);
            return AiActionResult<AiUpdateResult>.Fail(
                AiErrorCodes.VersionConflict,
                "文档已被修改（版本不一致），请重新 read_entry 后再改，避免覆盖新内容。");
        }

        var oldChars = PlainText(entry).Length;
        entry.Title = title;
        entry.Content = contentMarkdown;
        entry.EditorMode = EntryEditorMode.Markdown;
        // Badge follows the last AI writer, same as create.
        entry.Source = EntrySources.ForAiClient(client.Id);
        entry.UpdatedAt = _now();
        await _entries.SaveAsync(entry, cancellationToken).ConfigureAwait(false);

        await AuditAsync(client, "update_entry", "update", entry.DirectoryId, entry.Id,
            Detail(("title", title), ("chars", contentMarkdown.Length),
                ("oldChars", oldChars),
                ("dirPath", PathFor(tree, entry.DirectoryId)), ("level", level.ToWire())), "ok",
            cancellationToken).ConfigureAwait(false);
        return AiActionResult<AiUpdateResult>.Success(
            new AiUpdateResult(entry.Id, VersionOf(entry), oldChars, contentMarkdown.Length));
    }

    public async Task<AiActionResult<AiDeleteResult>> DeleteEntryAsync(
        AiClientRecord client, Guid entryId, string? expectedVersion = null,
        CancellationToken cancellationToken = default)
    {
        if (await GateAsync(client, "delete_entry", write: true, cancellationToken).ConfigureAwait(false)
            is { } failure)
        {
            return AiActionResult<AiDeleteResult>.Fail(failure.Code, failure.Message);
        }

        var (entry, level, tree, error) = await ResolveWritableEntryAsync(
            client, "delete_entry", entryId, cancellationToken).ConfigureAwait(false);
        if (error is not null)
        {
            return AiActionResult<AiDeleteResult>.Fail(error.Value.Code, error.Value.Message);
        }

        if (!string.IsNullOrWhiteSpace(expectedVersion)
            && !string.Equals(expectedVersion.Trim(), VersionOf(entry!), StringComparison.Ordinal))
        {
            await AuditAsync(client, "delete_entry", "denied", entry!.DirectoryId, entryId,
                Detail(("reason", "version_conflict"), ("title", entry.Title),
                    ("dirPath", PathFor(tree, entry.DirectoryId)), ("level", level.ToWire())),
                AiErrorCodes.VersionConflict, cancellationToken).ConfigureAwait(false);
            return AiActionResult<AiDeleteResult>.Fail(
                AiErrorCodes.VersionConflict,
                "文档已被修改（版本不一致），请重新确认后再删。");
        }

        var title = entry!.Title;
        var chars = PlainText(entry).Length;
        // Recycle bin only — the user can restore; AI never
        // permanently deletes.
        await _entries.DeleteAsync(entry.Id, cancellationToken).ConfigureAwait(false);

        await AuditAsync(client, "delete_entry", "delete", entry.DirectoryId, entry.Id,
            Detail(("title", title), ("chars", chars),
                ("dirPath", PathFor(tree, entry.DirectoryId)), ("level", level.ToWire())), "ok",
            cancellationToken).ConfigureAwait(false);
        return AiActionResult<AiDeleteResult>.Success(new AiDeleteResult(entry.Id, title));
    }

    /// <summary>
    /// Shared update/delete gate: entry must exist live in a
    /// directory granted ReadWrite to this client. Off (or missing /
    /// already recycled) is uniform NOT_FOUND; Read and WriteOnly
    /// are PERMISSION_DENIED with the reason named — the directory
    /// is already visible to those tiers, so naming it leaks
    /// nothing. Denials are audited here.
    /// </summary>
    private async Task<(
        DiaryEntry? Entry,
        AiPermissionLevel Level,
        IReadOnlyDictionary<Guid, DirectoryTreeNode> Tree,
        (string Code, string Message)? Error)> ResolveWritableEntryAsync(
        AiClientRecord client, string tool, Guid entryId,
        CancellationToken cancellationToken)
    {
        var entry = await _entries.GetByIdAsync(entryId, cancellationToken).ConfigureAwait(false);
        var (grants, _, tree) = await LoadTreeAsync(client, cancellationToken)
            .ConfigureAwait(false);
        var level = entry is null
            ? AiPermissionLevel.Off
            : LevelFor(tree, grants, entry.DirectoryId);
        if (entry is null || entry.DeletedAt is not null || level == AiPermissionLevel.Off)
        {
            await AuditAsync(client, tool, "denied", entry?.DirectoryId, entryId,
                Detail(("reason", entry is null || entry.DeletedAt is not null
                        ? "entry_not_found" : "directory_not_authorized"),
                    ("level", level.ToWire())),
                AiErrorCodes.NotFound, cancellationToken).ConfigureAwait(false);
            return (null, level, tree,
                (AiErrorCodes.NotFound, "文档不存在或所在目录未授权。"));
        }

        if (level != AiPermissionLevel.ReadWrite)
        {
            await AuditAsync(client, tool, "denied", entry.DirectoryId, entryId,
                Detail(("reason", level == AiPermissionLevel.WriteOnly
                        ? "write_only_cannot_modify" : "read_only"),
                    ("title", entry.Title),
                    ("dirPath", PathFor(tree, entry.DirectoryId)), ("level", level.ToWire())),
                AiErrorCodes.PermissionDenied, cancellationToken).ConfigureAwait(false);
            return (null, level, tree,
                (AiErrorCodes.PermissionDenied,
                    level == AiPermissionLevel.WriteOnly
                        ? "只写投递不能修改或删除已有文档，只能新建和追加自己创建的。"
                        : "该目录对你是只读的，不能修改或删除。"));
        }

        return (entry, level, tree, null);
    }

    // ---- pipeline helpers ----

    private sealed record GateFailure(string Code, string Message);

    private async Task<GateFailure?> GateAsync(
        AiClientRecord client, string tool, bool write, CancellationToken cancellationToken)
    {
        if (!await _store.GetMasterEnabledAsync(cancellationToken).ConfigureAwait(false))
        {
            await AuditAsync(client, tool, "denied", null, null,
                Detail(("reason", "master_disabled")),
                AiErrorCodes.Disabled, cancellationToken).ConfigureAwait(false);
            return new GateFailure(AiErrorCodes.Disabled,
                "时光的 AI 接入总开关已关闭。请让用户在时光设置里开启。");
        }

        if (!client.IsUsable(_now()))
        {
            await AuditAsync(client, tool, "denied", null, null,
                Detail(("reason", client.RevokedAt is not null
                    ? "revoked_token" : "expired_token")),
                AiErrorCodes.Unauthorized, cancellationToken).ConfigureAwait(false);
            return new GateFailure(AiErrorCodes.Unauthorized,
                "接入令牌已撤销或过期，请让用户在时光里重新配对。");
        }

        if (!_isUnlocked())
        {
            await AuditAsync(client, tool, "denied", null, null,
                Detail(("reason", "locked")),
                AiErrorCodes.Locked, cancellationToken).ConfigureAwait(false);
            return new GateFailure(AiErrorCodes.Locked,
                "时光当前已锁定。请让用户先解锁时光，再重试。");
        }

        if (!TryConsume(_callWindows, client.Id, limit: 60)
            || (write && !TryConsume(_writeWindows, client.Id, limit: 20)))
        {
            await AuditAsync(client, tool, "denied", null, null,
                Detail(("reason", "rate_limited")),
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

    /// <summary>
    /// Grants + live directories + the normalized tree, loaded
    /// together so every permission check resolves root ancestors
    /// against the same snapshot the listing/search uses.
    /// </summary>
    private async Task<(
        Dictionary<Guid, AiPermissionLevel> Grants,
        IReadOnlyList<DiaryDirectory> Directories,
        IReadOnlyDictionary<Guid, DirectoryTreeNode> Tree)> LoadTreeAsync(
        AiClientRecord client, CancellationToken cancellationToken)
    {
        var grants = await GrantsAsync(client, cancellationToken).ConfigureAwait(false);
        var directories = await _directories.ListAsync(cancellationToken).ConfigureAwait(false);
        var tree = DirectoryTree.Normalize(directories);
        // Normalize drops deleted/duplicate rows; keep the list in
        // step so tree lookups by directory id cannot miss.
        return (grants, directories.Where(d => tree.ContainsKey(d.Id)).ToList(), tree);
    }

    /// <summary>
    /// The effective grant for a directory: its root ancestor's
    /// grant. A grant row stored on a non-root directory (left over
    /// from before it became a subdirectory) never applies, and a
    /// directory missing from the tree (deleted / not yet synced)
    /// is Off.
    /// </summary>
    private static AiPermissionLevel LevelFor(
        IReadOnlyDictionary<Guid, DirectoryTreeNode> tree,
        Dictionary<Guid, AiPermissionLevel> grants, Guid directoryId) =>
        tree.TryGetValue(directoryId, out var node)
            ? grants.GetValueOrDefault(node.RootId)
            : AiPermissionLevel.Off;

    private Task AuditAsync(
        AiClientRecord client, string tool, string action, Guid? directoryId,
        Guid? entryId, string? detail, string result, CancellationToken cancellationToken) =>
        AuditRawAsync(client.Id, tool, action, directoryId, entryId, detail, result,
            cancellationToken);

    private Task AuditRawAsync(
        Guid clientId, string tool, string action, Guid? directoryId,
        Guid? entryId, string? detail, string result, CancellationToken cancellationToken) =>
        _store.AppendAuditAsync(new AiAuditRecord
        {
            ClientId = clientId,
            Tool = tool,
            Action = action,
            DirectoryId = directoryId,
            EntryId = entryId,
            Detail = detail,
            Result = result,
            CreatedAt = _now(),
        }, cancellationToken);

    /// <summary>
    /// Audit detail JSON (batch 3): title/query/counts, directory
    /// path and the grant level at the time — never body text.
    /// Null values are omitted.
    /// </summary>
    private static string Detail(params (string Key, object? Value)[] fields)
    {
        var parts = fields
            .Where(f => f.Value is not null)
            .Select(f => f.Value is int number
                ? "\"" + f.Key + "\":" + number
                : "\"" + f.Key + "\":" + JsonString(f.Value!.ToString()!));
        return "{" + string.Join(",", parts) + "}";
    }

    private static string? PathFor(
        IReadOnlyDictionary<Guid, DirectoryTreeNode> tree, Guid? directoryId) =>
        directoryId is { } id && tree.TryGetValue(id, out var node) ? node.Path : null;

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

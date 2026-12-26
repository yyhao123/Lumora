using System.Text;
using Shiguang.Core.AiAccess;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;

namespace Shiguang.Core.Ai;

/// <summary>One visible step of a directory-tool round (process card).</summary>
public sealed record DirectoryToolStep(string Kind, string Subject, string Detail);

/// <summary>Result of one read-side directory tool, ready to return to the model.</summary>
public sealed record DirectoryToolOutcome(
    string Text,
    IReadOnlyList<DirectoryToolStep> Steps,
    IReadOnlyList<AiSource> Sources,
    int WholeEntriesRead);

/// <summary>
/// A write the model requested, resolved against authorized
/// directories for the user's preview-confirm card. Nothing is
/// stored until the user confirms and
/// <see cref="BuiltinDirectoryTools.ExecuteWriteAsync"/> runs.
/// </summary>
public sealed record DirectoryWritePreview(
    string ToolName,
    Guid? DirectoryId,
    Guid? EntryId,
    string TargetPath,
    string Title,
    string ContentMarkdown,
    bool IsAppend,
    int OldChars = 0,
    string? ExpectedVersion = null)
{
    public bool IsUpdate => ToolName == AiTools.UpdateEntry;
    public bool IsDelete => ToolName == AiTools.DeleteEntry;
    public int NewChars => ContentMarkdown.Length;
}

/// <summary>
/// Adapter between the built-in chat and the directory
/// authorization layer. 时光AI acts as the well-known built-in
/// client; every read/write goes through
/// <see cref="AiActionService"/> — the single permission gate and
/// audit shared with the MCP bridge — so inheritance, invisible
/// ungranted trees, write-only rules and locked refusal are
/// identical for both accessors. This class only formats results
/// for the model / process card and resolves write previews.
/// </summary>
public sealed class BuiltinDirectoryTools
{
    private readonly AiActionService _actions;
    private readonly IAiAccessStore _store;
    private readonly IDiaryRepository _entries;

    public BuiltinDirectoryTools(
        AiActionService actions,
        IAiAccessStore store,
        IDiaryRepository entries)
    {
        _actions = actions;
        _store = store;
        _entries = entries;
    }

    /// <summary>
    /// Ensures the built-in client row and reports whether directory
    /// tools may be offered: master switch on and at least one
    /// non-off grant. No grant = no tools = ungranted names never
    /// reach the model.
    /// </summary>
    public async Task<bool> IsAvailableAsync(
        string? providerName = null,
        CancellationToken cancellationToken = default)
    {
        await BuiltinAiClient.EnsureAsync(_store, providerName, cancellationToken)
            .ConfigureAwait(false);
        return await _store.GetMasterEnabledAsync(cancellationToken)
                   .ConfigureAwait(false)
               && await BuiltinAiClient.HasAnyGrantAsync(_store, cancellationToken)
                   .ConfigureAwait(false);
    }

    private Task<AiClientRecord> ClientAsync(CancellationToken cancellationToken) =>
        BuiltinAiClient.EnsureAsync(_store, providerName: null, cancellationToken);

    public async Task<DirectoryToolOutcome> ExecuteReadAsync(
        string toolName,
        AiTools.DirectoryArguments args,
        CancellationToken cancellationToken = default)
    {
        var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
        switch (toolName)
        {
            case AiTools.ListDirectories:
            {
                var result = await _actions.ListDirectoriesAsync(client, cancellationToken)
                    .ConfigureAwait(false);
                if (!result.Ok)
                {
                    return Denied(toolName, result);
                }

                var text = new StringBuilder("[授权目录]\n");
                foreach (var directory in result.Data!)
                {
                    text.AppendLine(
                        $"- id={directory.Id} path={directory.Path} "
                        + $"permission={directory.Permission} kind={directory.Kind} "
                        + $"entries={(directory.EntryCount?.ToString() ?? "未知")}");
                }

                return new DirectoryToolOutcome(
                    text.ToString().TrimEnd(),
                    [new DirectoryToolStep("list", string.Empty,
                        result.Data!.Count.ToString())],
                    [], 0);
            }
            case AiTools.SearchEntries:
            {
                if (string.IsNullOrWhiteSpace(args.Query))
                {
                    return Invalid(toolName, "query 不能为空。");
                }

                var scope = await ScopePathAsync(client, args.DirectoryId, cancellationToken)
                    .ConfigureAwait(false);
                var result = await _actions.SearchEntriesAsync(
                        client, args.Query, args.DirectoryId,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                if (!result.Ok)
                {
                    return Denied(toolName, result);
                }

                var text = new StringBuilder(
                    $"[搜索结果] 共 {result.Data!.Total} 篇\n");
                var sources = new List<AiSource>();
                foreach (var hit in result.Data.Hits)
                {
                    text.AppendLine(
                        $"- entry_id={hit.EntryId} directory={hit.DirectoryName} "
                        + $"date={hit.Date} title={hit.Title} version={hit.Version}\n  摘要：{hit.Snippet}");
                    if (DateOnly.TryParse(hit.Date, out var date))
                    {
                        sources.Add(new AiSource(hit.EntryId, date, hit.Title));
                    }
                }

                if (scope.Length == 0 && result.Data.Hits.Count > 0)
                {
                    scope = await ScopePathAsync(
                            client, result.Data.Hits[0].DirectoryId,
                            cancellationToken)
                        .ConfigureAwait(false);
                    scope = DisplayPath(scope);
                }
                else if (scope.Length > 0)
                {
                    scope = DisplayPath(scope);
                }

                return new DirectoryToolOutcome(
                    text.ToString().TrimEnd(),
                    [new DirectoryToolStep("search", scope,
                        result.Data.Total.ToString())],
                    sources, 0);
            }
            case AiTools.ReadEntry:
            {
                if (args.EntryId is not { } entryId)
                {
                    return Invalid(toolName, "entry_id 缺失或格式不对。");
                }

                var result = await _actions.ReadEntryAsync(
                        client, entryId, cancellationToken)
                    .ConfigureAwait(false);
                if (!result.Ok)
                {
                    return Denied(toolName, result);
                }

                var entry = result.Data!;
                var rootName = await RootGrantAsync(
                        client, entry.DirectoryId, entry.DirectoryName,
                        cancellationToken)
                    .ConfigureAwait(false);
                var text =
                    $"[条目整篇] title={entry.Title} date={entry.Date} "
                    + $"directory={entry.DirectoryName} version={entry.Version}\n{entry.ContentMarkdown}"
                    + (entry.Truncated ? "\n[内容过长，已截断]" : string.Empty);
                var sources = DateOnly.TryParse(entry.Date, out var date)
                    ? new[] { new AiSource(entry.EntryId, date, entry.Title) }
                    : [];
                return new DirectoryToolOutcome(
                    text,
                    [new DirectoryToolStep("read", entry.Title, rootName)],
                    sources, 1);
            }
            default:
                return Invalid(toolName, $"未知工具 {toolName}。");
        }
    }

    /// <summary>
    /// Resolves a requested write into a preview, or an error text
    /// to return to the model. Unauthorized targets are
    /// indistinguishable from missing ones (NOT_FOUND wording) and
    /// produce no card, so the preview cannot leak names.
    /// </summary>
    public async Task<(DirectoryWritePreview? Preview, string? ErrorText)>
        PrepareWriteAsync(
            string toolName,
            AiTools.DirectoryArguments args,
            CancellationToken cancellationToken = default)
    {
        var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
        var content = args.ContentMarkdown ?? string.Empty;
        if (Encoding.UTF8.GetByteCount(content) > AiActionService.MaxContentBytes)
        {
            return (null, "[工具结果] PAYLOAD_TOO_LARGE：正文超过 200KB 上限，请拆分。");
        }

        var directories = await _actions.ListDirectoriesAsync(client, cancellationToken)
            .ConfigureAwait(false);
        if (!directories.Ok)
        {
            return (null, $"[工具结果] {directories.ErrorCode}：{directories.Message}");
        }

        var authorized = directories.Data!.ToDictionary(d => d.Id);
        if (toolName == AiTools.CreateEntry)
        {
            var title = (args.Title ?? string.Empty).Trim();
            if (title.Length is 0 or > AiActionService.MaxTitleChars)
            {
                return (null,
                    $"[工具结果] VALIDATION_ERROR：title 不能为空且不超过 {AiActionService.MaxTitleChars} 字。");
            }

            if (args.DirectoryId is not { } directoryId
                || !authorized.TryGetValue(directoryId, out var directory))
            {
                return (null,
                    "[工具结果] NOT_FOUND：目录不存在或未授权，请先用 list_directories 查看可用目录。");
            }

            if (!AiPermissionLevelExtensions.FromWire(directory.Permission).CanWrite())
            {
                return (null,
                    $"[工具结果] PERMISSION_DENIED：「{directory.Path}」对时光AI是只读的，不能写入。");
            }

            return (new DirectoryWritePreview(
                toolName, directoryId, null, DisplayPath(directory.Path),
                title, content, IsAppend: false), null);
        }

        if (toolName == AiTools.AppendEntry)
        {
            if (content.Trim().Length == 0)
            {
                return (null, "[工具结果] VALIDATION_ERROR：追加内容不能为空。");
            }

            if (args.EntryId is not { } entryId)
            {
                return (null, "[工具结果] VALIDATION_ERROR：entry_id 缺失或格式不对。");
            }

            var entry = await _entries.GetByIdAsync(entryId, cancellationToken)
                .ConfigureAwait(false);
            if (entry is null || entry.DeletedAt is not null
                || !authorized.TryGetValue(entry.DirectoryId, out var directory))
            {
                return (null, "[工具结果] NOT_FOUND：文档不存在或所在目录未授权。");
            }

            var level = AiPermissionLevelExtensions.FromWire(directory.Permission);
            var ownCreation = EntrySources.TryGetAiClientId(entry.Source, out var creator)
                              && creator == BuiltinAiClient.Id;
            if (!level.CanWrite()
                || (level == AiPermissionLevel.WriteOnly && !ownCreation))
            {
                return (null,
                    "[工具结果] PERMISSION_DENIED：该目录对时光AI不可写，或只写投递只能追加到自己创建的文档。");
            }

            return (new DirectoryWritePreview(
                toolName, entry.DirectoryId, entryId, DisplayPath(directory.Path),
                entry.Title, content, IsAppend: true), null);
        }

        if (toolName is AiTools.UpdateEntry or AiTools.DeleteEntry)
        {
            if (args.EntryId is not { } targetId)
            {
                return (null, "[工具结果] VALIDATION_ERROR：entry_id 缺失或格式不对。");
            }

            var target = await _entries.GetByIdAsync(targetId, cancellationToken)
                .ConfigureAwait(false);
            if (target is null || target.DeletedAt is not null
                || !authorized.TryGetValue(target.DirectoryId, out var targetDirectory))
            {
                return (null, "[工具结果] NOT_FOUND：文档不存在或所在目录未授权。");
            }

            // 改删仅读写档：只写投递不能改删已有，只读不能写。
            if (AiPermissionLevelExtensions.FromWire(targetDirectory.Permission)
                != AiPermissionLevel.ReadWrite)
            {
                return (null,
                    "[工具结果] PERMISSION_DENIED：该目录对时光AI不是读写档，不能修改或删除。");
            }

            var oldChars = target.Content.Length;
            if (toolName == AiTools.DeleteEntry)
            {
                return (new DirectoryWritePreview(
                    toolName, target.DirectoryId, targetId,
                    DisplayPath(targetDirectory.Path), target.Title,
                    string.Empty, IsAppend: false, oldChars,
                    args.ExpectedVersion), null);
            }

            var newTitle = (args.Title ?? string.Empty).Trim();
            if (newTitle.Length is 0 or > AiActionService.MaxTitleChars)
            {
                return (null,
                    $"[工具结果] VALIDATION_ERROR：title 不能为空且不超过 {AiActionService.MaxTitleChars} 字。");
            }

            return (new DirectoryWritePreview(
                toolName, target.DirectoryId, targetId,
                DisplayPath(targetDirectory.Path), newTitle,
                content, IsAppend: false, oldChars,
                args.ExpectedVersion), null);
        }

        return (null, $"[工具结果] VALIDATION_ERROR：未知写入工具 {toolName}。");
    }

    /// <summary>
    /// Executes a user-confirmed write through the gate. The
    /// idempotency key makes a double-tap on 确认写入 store once.
    /// </summary>
    public async Task<(bool Ok, Guid? EntryId, string Text)> ExecuteWriteAsync(
        DirectoryWritePreview preview,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        var client = await ClientAsync(cancellationToken).ConfigureAwait(false);
        if (preview.IsDelete)
        {
            var deleted = await _actions.DeleteEntryAsync(
                    client, preview.EntryId!.Value, preview.ExpectedVersion,
                    cancellationToken)
                .ConfigureAwait(false);
            return deleted.Ok
                ? (true, deleted.Data!.EntryId,
                    $"[工具结果] 已把《{preview.Title}》移入回收站（{preview.TargetPath}），可在回收站恢复。")
                : (false, null, $"[工具结果] {deleted.ErrorCode}：{deleted.Message}");
        }

        if (preview.IsUpdate)
        {
            var updated = await _actions.UpdateEntryAsync(
                    client, preview.EntryId!.Value, preview.Title,
                    preview.ContentMarkdown, preview.ExpectedVersion,
                    cancellationToken)
                .ConfigureAwait(false);
            return updated.Ok
                ? (true, updated.Data!.EntryId,
                    $"[工具结果] 已修改《{preview.Title}》（{preview.TargetPath}），"
                    + $"{updated.Data.OldChars} 字 → {updated.Data.NewChars} 字，"
                    + $"entry_id={updated.Data.EntryId}。")
                : (false, null, $"[工具结果] {updated.ErrorCode}：{updated.Message}");
        }

        if (preview.IsAppend)
        {
            var result = await _actions.AppendEntryAsync(
                    client, preview.EntryId!.Value, preview.ContentMarkdown,
                    cancellationToken)
                .ConfigureAwait(false);
            return result.Ok
                ? (true, result.Data!.EntryId,
                    $"[工具结果] 已追加到《{preview.Title}》（{preview.TargetPath}），"
                    + $"entry_id={result.Data.EntryId}。")
                : (false, null, $"[工具结果] {result.ErrorCode}：{result.Message}");
        }

        var created = await _actions.CreateEntryAsync(
                client, preview.DirectoryId!.Value, preview.Title,
                preview.ContentMarkdown, idempotencyKey: idempotencyKey,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return created.Ok
            ? (true, created.Data!.EntryId,
                $"[工具结果] 已写入「{preview.TargetPath}」《{preview.Title}》，"
                + $"entry_id={created.Data.EntryId}。")
            : (false, null, $"[工具结果] {created.ErrorCode}：{created.Message}");
    }

    private async Task<string> ScopePathAsync(
        AiClientRecord client, Guid? directoryId,
        CancellationToken cancellationToken)
    {
        if (directoryId is not { } id)
        {
            return string.Empty;
        }

        var result = await _actions.ListDirectoriesAsync(client, cancellationToken)
            .ConfigureAwait(false);
        return result.Ok
            ? result.Data!.FirstOrDefault(d => d.Id == id)?.Path ?? string.Empty
            : string.Empty;
    }

    private async Task<string> RootGrantAsync(
        AiClientRecord client, Guid directoryId, string fallback,
        CancellationToken cancellationToken)
    {
        var result = await _actions.ListDirectoriesAsync(client, cancellationToken)
            .ConfigureAwait(false);
        var info = result.Ok
            ? result.Data!.FirstOrDefault(d => d.Id == directoryId)
            : null;
        if (info is null)
        {
            return fallback;
        }

        var root = info.Path.Split('/')[0].Trim();
        var level = AiPermissionLevelExtensions.FromWire(info.Permission) switch
        {
            AiPermissionLevel.Read => "只读",
            AiPermissionLevel.ReadWrite => "读写",
            AiPermissionLevel.WriteOnly => "只写投递",
            _ => "关",
        };
        return $"{root}|{level}";
    }

    private static string DisplayPath(string path) =>
        string.Join(" / ", path.Split('/').Select(part => part.Trim()));

    private static DirectoryToolOutcome Denied<T>(
        string toolName, AiActionResult<T> result) =>
        new(
            $"[工具结果] {result.ErrorCode}：{result.Message}",
            [new DirectoryToolStep("denied", toolName, result.ErrorCode ?? string.Empty)],
            [], 0);

    private static DirectoryToolOutcome Invalid(string toolName, string message) =>
        new(
            $"[工具结果] VALIDATION_ERROR：{message}",
            [new DirectoryToolStep("denied", toolName, "VALIDATION_ERROR")],
            [], 0);
}

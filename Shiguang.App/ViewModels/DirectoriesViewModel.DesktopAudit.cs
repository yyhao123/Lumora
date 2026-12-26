using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.Core.AiAccess;

namespace Shiguang.App.ViewModels;

/// <summary>
/// Desktop batch 3: audit page inside the settings shell (left
/// category AI stays selected). Two entries land on the same page:
/// settings AI bottom 「查看」 and the directory-detail permission
/// row. Near-30-day read/write/denied summary, client / directory /
/// action / time filters + keyword + only-denied, day groups,
/// tap-to-expand detail (tool, directory path, entry title, grant
/// level at the time, denial reason + error code, chars/hits —
/// the audit log never stores body text), load-more paging, and
/// separate no-records / no-filter-results empty states. Undo and
/// diff are a dashed phase-3 placeholder, never a fake button.
/// </summary>
public sealed partial class DirectoriesViewModel
{
    private const int AuditPageSize = 50;

    private readonly List<AiAuditRecord> _desktopAuditRecords = [];
    private bool _desktopAuditHasMore;

    [ObservableProperty]
    private bool _isDesktopAuditOpen;

    [ObservableProperty]
    private string _auditSummaryText = string.Empty;

    [ObservableProperty]
    private string _auditKeyword = string.Empty;

    [ObservableProperty]
    private bool _auditOnlyDenied;

    [ObservableProperty]
    private int _auditClientFilterIndex;

    [ObservableProperty]
    private int _auditDirectoryFilterIndex;

    [ObservableProperty]
    private int _auditActionFilterIndex;

    [ObservableProperty]
    private int _auditTimeFilterIndex;

    public ObservableCollection<AuditFilterOption> AuditClientOptions { get; } = [];
    public ObservableCollection<AuditFilterOption> AuditDirectoryOptions { get; } = [];
    public ObservableCollection<AuditFilterOption> AuditActionOptions { get; } = [];
    public ObservableCollection<AuditFilterOption> AuditTimeOptions { get; } = [];
    public ObservableCollection<DesktopAuditDayGroup> DesktopAuditGroups { get; } = [];

    public bool AuditHasMore => _desktopAuditHasMore && !IsClearedForLock;

    /// <summary>No records at all (distinct from filter-no-results).</summary>
    public bool AuditIsEmpty => _desktopAuditRecords.Count == 0 && !_desktopAuditHasMore;

    public bool AuditNoResults =>
        _desktopAuditRecords.Count > 0 && DesktopAuditGroups.Count == 0;

    partial void OnAuditKeywordChanged(string value) => ApplyDesktopAuditFilter();
    partial void OnAuditOnlyDeniedChanged(bool value) => ApplyDesktopAuditFilter();
    partial void OnAuditClientFilterIndexChanged(int value) => ApplyDesktopAuditFilter();
    partial void OnAuditDirectoryFilterIndexChanged(int value) => ApplyDesktopAuditFilter();
    partial void OnAuditActionFilterIndexChanged(int value) => ApplyDesktopAuditFilter();
    partial void OnAuditTimeFilterIndexChanged(int value) => ApplyDesktopAuditFilter();

    [RelayCommand]
    private async Task OpenDesktopAuditAsync()
    {
        if (IsClearedForLock)
        {
            return;
        }

        IsDesktopAuditOpen = true;
        await ReloadDesktopAuditAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void CloseDesktopAudit() => IsDesktopAuditOpen = false;

    [RelayCommand]
    private async Task LoadMoreDesktopAuditAsync()
    {
        if (!_desktopAuditHasMore || IsClearedForLock)
        {
            return;
        }

        var batch = await _aiStore.ListAuditAsync(
            AuditPageSize, default, _desktopAuditRecords.Count).ConfigureAwait(true);
        _desktopAuditRecords.AddRange(batch);
        _desktopAuditHasMore = batch.Count == AuditPageSize;
        ApplyDesktopAuditFilter();
    }

    private async Task ReloadDesktopAuditAsync()
    {
        var summary = await _aiStore.AuditSummaryAsync(
            DateTimeOffset.UtcNow.AddDays(-30)).ConfigureAwait(true);
        AuditSummaryText = string.Format(CultureInfo.CurrentCulture,
            Localizer.GetString("AiAccess.AuditSummary"),
            summary.Reads, summary.Writes, summary.Denied);

        RebuildAuditFilterOptions();
        _desktopAuditRecords.Clear();
        var batch = await _aiStore.ListAuditAsync(AuditPageSize).ConfigureAwait(true);
        _desktopAuditRecords.AddRange(batch);
        _desktopAuditHasMore = batch.Count == AuditPageSize;
        ApplyDesktopAuditFilter();
    }

    private void RebuildAuditFilterOptions()
    {
        var all = Localizer.GetString("AiAccess.AuditAll");
        ReplaceOptions(AuditClientOptions,
            new[] { new AuditFilterOption("", all) }
                .Concat(_clientData.Select(c =>
                    new AuditFilterOption(c.Id.ToString(), c.DisplayName)))
                .Append(new AuditFilterOption(
                    Guid.Empty.ToString(),
                    Localizer.GetString("AiAccess.AuditUnknownClient"))));
        ReplaceOptions(AuditDirectoryOptions,
            new[] { new AuditFilterOption("", all) }
                .Concat(_directoryData.Select(d =>
                    new AuditFilterOption(d.Id.ToString(), DirectoryPathFor(d.Id)))));
        ReplaceOptions(AuditActionOptions,
        [
            new("", all),
            new("read", Localizer.GetString("AiAccess.AuditActionRead")),
            new("search", Localizer.GetString("AiAccess.AuditActionSearch")),
            new("create", Localizer.GetString("AiAccess.AuditActionCreate")),
            new("append", Localizer.GetString("AiAccess.AuditActionAppend")),
            new("update", Localizer.GetString("AiAccess.AuditActionUpdate")),
            new("delete", Localizer.GetString("AiAccess.AuditActionDelete")),
            new("denied", Localizer.GetString("AiAccess.AuditActionDenied")),
        ]);
        ReplaceOptions(AuditTimeOptions,
        [
            new("", all),
            new("today", Localizer.GetString("AiAccess.AuditTimeToday")),
            new("week", Localizer.GetString("AiAccess.AuditTimeWeek")),
            new("month", Localizer.GetString("AiAccess.AuditTimeMonth")),
        ]);
        AuditClientFilterIndex = Math.Min(
            AuditClientFilterIndex, AuditClientOptions.Count - 1);
        AuditDirectoryFilterIndex = Math.Min(
            AuditDirectoryFilterIndex, AuditDirectoryOptions.Count - 1);
    }

    private static void ReplaceOptions(
        ObservableCollection<AuditFilterOption> target,
        IEnumerable<AuditFilterOption> options)
    {
        target.Clear();
        foreach (var option in options)
        {
            target.Add(option);
        }
    }

    private void ApplyDesktopAuditFilter()
    {
        DesktopAuditGroups.Clear();
        if (IsClearedForLock)
        {
            NotifyAuditDerived();
            return;
        }

        var clientKey = OptionKey(AuditClientOptions, AuditClientFilterIndex);
        var directoryKey = OptionKey(AuditDirectoryOptions, AuditDirectoryFilterIndex);
        var actionKey = OptionKey(AuditActionOptions, AuditActionFilterIndex);
        var timeKey = OptionKey(AuditTimeOptions, AuditTimeFilterIndex);
        var keyword = AuditKeyword.Trim();
        var now = DateTimeOffset.Now;

        var rows = _desktopAuditRecords
            .Where(r => clientKey.Length == 0
                        || r.ClientId.ToString() == clientKey)
            .Where(r => directoryKey.Length == 0
                        || r.DirectoryId?.ToString() == directoryKey)
            .Where(r => actionKey.Length == 0 || r.Action == actionKey)
            .Where(r => !AuditOnlyDenied || r.Result != "ok")
            .Where(r => timeKey switch
            {
                "today" => r.CreatedAt.ToLocalTime().Date == now.Date,
                "week" => r.CreatedAt >= now.AddDays(-7),
                "month" => r.CreatedAt >= now.AddDays(-30),
                _ => true,
            })
            .Select(r => new DesktopAuditRowViewModel(
                r, AuditClientName(r), AuditDirectoryPath(r), Localizer))
            .Where(row => keyword.Length == 0
                          || row.SearchText.Contains(
                              keyword, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (var day in rows.GroupBy(r => r.LocalDate))
        {
            var group = new DesktopAuditDayGroup(
                day.Key.ToString("yyyy-MM-dd dddd", CultureInfo.CurrentCulture));
            foreach (var row in day)
            {
                group.Rows.Add(row);
            }

            DesktopAuditGroups.Add(group);
        }

        NotifyAuditDerived();
    }

    private void NotifyAuditDerived()
    {
        OnPropertyChanged(nameof(AuditHasMore));
        OnPropertyChanged(nameof(AuditIsEmpty));
        OnPropertyChanged(nameof(AuditNoResults));
    }

    private static string OptionKey(
        ObservableCollection<AuditFilterOption> options, int index) =>
        index >= 0 && index < options.Count ? options[index].Key : string.Empty;

    private string AuditClientName(AiAuditRecord record) =>
        record.ClientId == Guid.Empty
            ? Localizer.GetString("AiAccess.AuditUnknownClient")
            : _clientData.FirstOrDefault(c => c.Id == record.ClientId)?.DisplayName
              ?? Localizer.GetString("AiAccess.AuditUnknownClient");

    /// <summary>
    /// Directory path for a row: the path recorded at the time wins;
    /// unknown-token rows never show a directory name.
    /// </summary>
    private string? AuditDirectoryPath(AiAuditRecord record)
    {
        if (record.ClientId == Guid.Empty)
        {
            return null;
        }

        var recorded = DesktopAuditRowViewModel.DetailString(record.Detail, "dirPath");
        if (!string.IsNullOrEmpty(recorded))
        {
            return recorded;
        }

        return record.DirectoryId is { } id
            ? DirectoryPathFor(id) is { Length: > 0 } path ? path : null
            : null;
    }

    /// <summary>Lock cleanup for the audit page (called from ClearForLock).</summary>
    private void ClearDesktopAuditForLock()
    {
        IsDesktopAuditOpen = false;
        _desktopAuditRecords.Clear();
        _desktopAuditHasMore = false;
        DesktopAuditGroups.Clear();
        AuditClientOptions.Clear();
        AuditDirectoryOptions.Clear();
        AuditSummaryText = string.Empty;
        AuditKeyword = string.Empty;
        AuditOnlyDenied = false;
        NotifyAuditDerived();
    }
}

public sealed record AuditFilterOption(string Key, string Text);

public sealed class DesktopAuditDayGroup(string dateText)
{
    public string DateText { get; } = dateText;
    public ObservableCollection<DesktopAuditRowViewModel> Rows { get; } = [];
}

/// <summary>One desktop audit row with expandable detail lines.</summary>
public sealed partial class DesktopAuditRowViewModel : ViewModelBase
{
    public DesktopAuditRowViewModel(
        AiAuditRecord record, string clientName, string? directoryPath,
        IFuXLocalizer localizer)
    {
        LocalDate = record.CreatedAt.ToLocalTime().Date;
        TimeText = record.CreatedAt.ToLocalTime()
            .ToString("HH:mm", CultureInfo.CurrentCulture);
        IsDenied = record.Result != "ok";
        var actionText = localizer.GetString(record.Action switch
        {
            "read" => "AiAccess.AuditActionRead",
            "search" => "AiAccess.AuditActionSearch",
            "create" => "AiAccess.AuditActionCreate",
            "append" => "AiAccess.AuditActionAppend",
            "update" => "AiAccess.AuditActionUpdate",
            "delete" => "AiAccess.AuditActionDelete",
            _ => "AiAccess.AuditActionDenied",
        });
        var title = DetailString(record.Detail, "title");
        var target = title ?? directoryPath;
        Text = target is null
            ? $"{clientName} · {actionText}"
            : $"{clientName} · {actionText} · {target}";
        ResultText = IsDenied
            ? string.Format(CultureInfo.CurrentCulture,
                localizer.GetString("AiAccess.AuditDenied"), record.Result)
            : localizer.GetString("AiAccess.AuditOk");
        SearchText = $"{clientName} {actionText} {title} {directoryPath} "
                     + $"{DetailString(record.Detail, "query")} {record.Tool}";

        var lines = new List<string>
        {
            $"{localizer.GetString("AiAccess.AuditDetailTool")}：{record.Tool}",
        };
        if (directoryPath is not null)
        {
            lines.Add(
                $"{localizer.GetString("AiAccess.AuditDetailDirectory")}：{directoryPath}");
        }

        if (title is not null)
        {
            lines.Add($"{localizer.GetString("AiAccess.AuditDetailEntry")}：{title}");
        }

        if (DetailString(record.Detail, "level") is { } level)
        {
            lines.Add(
                $"{localizer.GetString("AiAccess.AuditDetailLevel")}："
                + localizer.GetString(AiPermissionLevelExtensions.FromWire(level) switch
                {
                    AiPermissionLevel.Read => "Dir.Level.Read",
                    AiPermissionLevel.ReadWrite => "Dir.Level.ReadWrite",
                    AiPermissionLevel.WriteOnly => "Dir.Level.WriteOnly",
                    _ => "Dir.Level.Off",
                }));
        }

        if (DetailString(record.Detail, "reason") is { } reason)
        {
            lines.Add(
                $"{localizer.GetString("AiAccess.AuditDetailReason")}："
                + localizer.GetString("AiAccess.AuditReason." + reason)
                + $"（{record.Result}）");
        }

        if (DetailInt(record.Detail, "chars") is { } chars)
        {
            lines.Add(string.Format(CultureInfo.CurrentCulture,
                localizer.GetString("AiAccess.AuditDetailChars"), chars));
        }

        if (DetailInt(record.Detail, "oldChars") is { } oldChars
            && DetailInt(record.Detail, "chars") is { } newChars)
        {
            lines.Add(string.Format(CultureInfo.CurrentCulture,
                localizer.GetString("Ai.UpdateChars"), oldChars, newChars));
        }

        if (DetailInt(record.Detail, "hits") is { } hits)
        {
            lines.Add(string.Format(CultureInfo.CurrentCulture,
                localizer.GetString("AiAccess.AuditDetailHits"), hits));
        }

        if (DetailInt(record.Detail, "count") is { } count)
        {
            lines.Add(string.Format(CultureInfo.CurrentCulture,
                localizer.GetString("AiAccess.AuditDetailCount"), count));
        }

        if (DetailString(record.Detail, "query") is { } query)
        {
            lines.Add(
                $"{localizer.GetString("AiAccess.AuditDetailQuery")}：{query}");
        }

        DetailText = string.Join("\n", lines);
    }

    public DateTime LocalDate { get; }
    public string TimeText { get; }
    public string Text { get; }
    public string ResultText { get; }
    public string DetailText { get; }
    public string SearchText { get; }
    public bool IsDenied { get; }

    [ObservableProperty]
    private bool _isExpanded;

    [RelayCommand]
    private void ToggleExpanded() => IsExpanded = !IsExpanded;

    internal static string? DetailString(string? detail, string key)
    {
        if (string.IsNullOrEmpty(detail))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(detail);
            return doc.RootElement.TryGetProperty(key, out var value)
                   && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int? DetailInt(string? detail, string key)
    {
        if (string.IsNullOrEmpty(detail))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(detail);
            return doc.RootElement.TryGetProperty(key, out var value)
                   && value.ValueKind == JsonValueKind.Number
                   && value.TryGetInt32(out var number)
                ? number
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

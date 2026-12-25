using CommunityToolkit.Mvvm.Input;
using Shiguang.App.Services;

namespace Shiguang.App.ViewModels;

/// <summary>
/// Opt-in, default-OFF V4 test sync panel wired into the existing
/// sync settings view-model. Uses <see cref="V4TestSyncService"/>
/// exclusively and never alters formal V1–V3 sync, accounting, or vault.
/// </summary>
public sealed partial class SyncSettingsViewModel
{
    private V4TestSyncService? _v4TestSync;
    private V4TestSyncSnapshot _v4TestSnapshot = V4TestSyncSnapshot.Disabled;

    /// <summary>Attaches an isolated V4 test sync service (used by DI or automated tests).</summary>
    public void AttachV4TestSync(V4TestSyncService? service)
    {
        if (_v4TestSync is not null)
        {
            _v4TestSync.SnapshotChanged -= OnV4TestSnapshotChanged;
        }

        _v4TestSync = service;
        if (_v4TestSync is not null)
        {
            _v4TestSnapshot = _v4TestSync.Snapshot;
            _v4TestSync.SnapshotChanged += OnV4TestSnapshotChanged;
        }
        else
        {
            _v4TestSnapshot = V4TestSyncSnapshot.Disabled;
        }

        NotifyV4TestProperties();
    }

    /// <summary>
    /// True only in debug/test builds or when explicitly opted in by the attached service.
    /// Defaults to false so normal users never see the test entry.
    /// </summary>
    // Candidate builds sync diaries through V4 on the normal
    // entry; the isolated test card would be a second entry.
    public bool ShowV4TestEntry =>
        !IsV4Candidate && _v4TestSync?.IsEntryAvailable == true;

    public bool IsV4TestModeEnabled
    {
        get => _v4TestSnapshot.IsTestModeEnabled;
        set
        {
            if (_v4TestSync is null || _v4TestSnapshot.IsTestModeEnabled == value)
            {
                return;
            }

            _v4TestSync.SetTestModeEnabled(value);
            _v4TestSnapshot = _v4TestSync.Snapshot;
            NotifyV4TestProperties();
        }
    }

    public bool IsV4TestRunning => _v4TestSnapshot.IsRunning;

    public bool CanStartV4TestSync =>
        _v4TestSnapshot.IsTestModeEnabled && !_v4TestSnapshot.IsRunning;

    public bool CanCancelV4TestSync =>
        _v4TestSnapshot.IsTestModeEnabled && _v4TestSnapshot.IsRunning;

    public bool CanRetryV4TestSync =>
        _v4TestSnapshot.IsTestModeEnabled
        && !_v4TestSnapshot.IsRunning
        && _v4TestSnapshot.Phase is V4TestSyncPhase.PartialCompleted
            or V4TestSyncPhase.WaitingForRetry
            or V4TestSyncPhase.Cancelled
            or V4TestSyncPhase.Locked
            or V4TestSyncPhase.Error;

    public bool HasV4TestError => !string.IsNullOrEmpty(_v4TestSnapshot.ErrorMessage);

    public bool HasV4TestNextAction => !string.IsNullOrEmpty(_v4TestSnapshot.NextActionHint);

    public bool HasV4TestLastSuccess => _v4TestSnapshot.LastFullSuccessAtUtc is not null;

    public bool HasV4TestRetryWait => _v4TestSnapshot.RetryAfter is { TotalSeconds: > 0 };

    public bool ShowV4TestFullSuccessBadge => _v4TestSnapshot.AllowsFullSuccessBadge
        && _v4TestSnapshot.Phase == V4TestSyncPhase.Completed;

    public string V4TestStageText => _v4TestSnapshot.StageText;

    public string V4TestCountsText =>
        _v4TestSnapshot.TotalItems is { } total
            ? $"已完成 {_v4TestSnapshot.CompletedItems}/{total} 项，剩余 {_v4TestSnapshot.RemainingItems} 项"
            : $"已处理 {_v4TestSnapshot.CompletedItems} 项，剩余 {_v4TestSnapshot.RemainingItems} 项";

    public string V4TestTransferText =>
        $"已上传 {FormatBytes(_v4TestSnapshot.BytesUploaded)} · 已下载 {FormatBytes(_v4TestSnapshot.BytesDownloaded)}";

    public string V4TestMissingAttachmentsText =>
        _v4TestSnapshot.MissingAttachments > 0
            ? $"还有 {_v4TestSnapshot.MissingAttachments} 个附件未上传，补回文件后可重试"
            : string.Empty;

    public bool HasV4TestMissingAttachments => _v4TestSnapshot.MissingAttachments > 0;

    public string V4TestRetryWaitText => _v4TestSnapshot.RetryAfter is { TotalSeconds: > 0 } wait
        ? $"预计约 {Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds))} 秒后可重试"
        : string.Empty;

    public string V4TestLastSuccessText => _v4TestSnapshot.LastFullSuccessAtUtc is { } last
        ? $"上次全部成功：{last.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
        : "尚无全部成功记录";

    public string V4TestErrorText => _v4TestSnapshot.ErrorMessage ?? string.Empty;

    public string V4TestNextActionText => _v4TestSnapshot.NextActionHint ?? string.Empty;

    public string V4TestRootText => string.IsNullOrEmpty(_v4TestSnapshot.TestRootPrefix)
        ? "未配置独立测试目录"
        : $"测试目录：{_v4TestSnapshot.TestRootPrefix}";

    [RelayCommand]
    private async Task StartV4TestSyncAsync()
    {
        if (_v4TestSync is null || !CanStartV4TestSync)
        {
            return;
        }

        await _v4TestSync.StartAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void CancelV4TestSync()
    {
        _v4TestSync?.Cancel();
    }

    [RelayCommand]
    private async Task RetryV4TestSyncAsync()
    {
        if (_v4TestSync is null || !CanRetryV4TestSync)
        {
            return;
        }

        await _v4TestSync.RetryAsync().ConfigureAwait(true);
    }

    private void OnV4TestSnapshotChanged(object? sender, V4TestSyncSnapshot snapshot)
    {
        PostToUiThread(() =>
        {
            _v4TestSnapshot = snapshot;
            NotifyV4TestProperties();
        });
    }

    private void NotifyV4TestProperties()
    {
        OnPropertyChanged(nameof(ShowV4TestEntry));
        OnPropertyChanged(nameof(IsV4TestModeEnabled));
        OnPropertyChanged(nameof(IsV4TestRunning));
        OnPropertyChanged(nameof(CanStartV4TestSync));
        OnPropertyChanged(nameof(CanCancelV4TestSync));
        OnPropertyChanged(nameof(CanRetryV4TestSync));
        OnPropertyChanged(nameof(HasV4TestError));
        OnPropertyChanged(nameof(HasV4TestNextAction));
        OnPropertyChanged(nameof(HasV4TestLastSuccess));
        OnPropertyChanged(nameof(HasV4TestRetryWait));
        OnPropertyChanged(nameof(ShowV4TestFullSuccessBadge));
        OnPropertyChanged(nameof(V4TestStageText));
        OnPropertyChanged(nameof(V4TestCountsText));
        OnPropertyChanged(nameof(V4TestTransferText));
        OnPropertyChanged(nameof(V4TestMissingAttachmentsText));
        OnPropertyChanged(nameof(HasV4TestMissingAttachments));
        OnPropertyChanged(nameof(V4TestRetryWaitText));
        OnPropertyChanged(nameof(V4TestLastSuccessText));
        OnPropertyChanged(nameof(V4TestErrorText));
        OnPropertyChanged(nameof(V4TestNextActionText));
        OnPropertyChanged(nameof(V4TestRootText));
    }
}

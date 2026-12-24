using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.App.Services;
using Shiguang.Core.Sync;

namespace Shiguang.App.ViewModels;

/// <summary>
/// The browser-refresh-style sync button both shells carry
/// (mobile: left of the 日记 segment; desktop: left of the
/// title-bar sync capsule; user request 2026-12-19). One tap
/// runs the same manual path as the sync center's 立即同步
/// (<see cref="UnifiedSyncCoordinator.SyncAllAsync"/> — diary,
/// accounting and vault together, manual trigger, so the
/// push interval never defers it). While a round runs the
/// icon spins and taps are ignored; pending items show as a
/// badge; unconfigured / master-off / not-joined opens the
/// sync center (mobile) or sync settings (desktop) instead
/// of silently doing nothing. A rate-limit backoff still
/// binds manual sync and is reported with its remaining
/// minutes.
/// </summary>
public sealed partial class SyncButtonViewModel : ObservableObject
{
    private readonly SyncCoordinator? _coordinator;
    private readonly UnifiedSyncCoordinator? _unified;
    private readonly IFuXLocalizer _localizer;
    private readonly Action _openSyncSettings;
    private readonly Action<string> _reportMessage;
    private readonly Action<Action> _postToUiThread;

    // Null until the first status read lands (see SyncButtonPolicy).
    private bool? _isJoined;
    private readonly object _refreshLock = new();
    private TaskCompletionSource? _refresh;
    private bool _refreshQueued;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private int _pendingCount;

    public SyncButtonViewModel(
        SyncCoordinator? coordinator,
        UnifiedSyncCoordinator? unified,
        IFuXLocalizer localizer,
        Action openSyncSettings,
        Action<string> reportMessage,
        Action<Action> postToUiThread)
    {
        _coordinator = coordinator;
        _unified = unified;
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _openSyncSettings = openSyncSettings
            ?? throw new ArgumentNullException(nameof(openSyncSettings));
        _reportMessage = reportMessage
            ?? throw new ArgumentNullException(nameof(reportMessage));
        _postToUiThread = postToUiThread
            ?? throw new ArgumentNullException(nameof(postToUiThread));

        // Coordinator events fire off the UI thread after
        // ConfigureAwait(false) chains; marshal before
        // touching bound properties (PR #71 pattern).
        if (_coordinator is not null)
        {
            _coordinator.StateChanged += (_, _) => _postToUiThread(() =>
            {
                NotifySyncingChanged();
                _ = RefreshPendingAsync();
            });
            _ = RefreshPendingAsync();
        }

        if (_unified is not null)
        {
            _unified.StateChanged += (_, _) =>
                _postToUiThread(NotifySyncingChanged);
        }
    }

    /// <summary>Icon spins while any line's round is running.</summary>
    public bool IsSyncing => IsBusy || _coordinator is { IsSyncing: true };

    /// <summary>Repeat taps are dropped while syncing (the command also guards).</summary>
    public bool CanTap => !IsSyncing;

    public bool HasPendingBadge => PendingCount > 0;

    public string PendingBadgeText => SyncButtonPolicy.BadgeText(PendingCount);

    partial void OnIsBusyChanged(bool value) => NotifySyncingChanged();

    partial void OnPendingCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasPendingBadge));
        OnPropertyChanged(nameof(PendingBadgeText));
    }

    private void NotifySyncingChanged()
    {
        OnPropertyChanged(nameof(IsSyncing));
        OnPropertyChanged(nameof(CanTap));
    }

    [RelayCommand]
    private async Task TapAsync()
    {
        var action = SyncButtonPolicy.Resolve(
            IsSyncing,
            _coordinator?.IsConfigured == true,
            _unified?.MasterEnabled ?? _coordinator?.IsEnabled == true,
            _isJoined);
        switch (action)
        {
            case SyncButtonAction.IgnoreWhileSyncing:
                return;
            case SyncButtonAction.OpenSyncSettings:
                _openSyncSettings();
                return;
        }

        IsBusy = true;
        try
        {
            if (_unified is not null)
            {
                await _unified.SyncAllAsync().ConfigureAwait(true);
                if (_unified.LastRoundIncomplete
                    && _coordinator?.LastResult?.Outcome is SyncOutcome.Completed or SyncOutcome.NoChange)
                {
                    _reportMessage(UnifiedSyncIssueText.Detail(_localizer, _unified));
                    return;
                }
            }
            else if (_coordinator is not null)
            {
                await _coordinator.SyncNowAsync(SyncTrigger.Manual)
                    .ConfigureAwait(true);
            }

            ReportOutcome(_coordinator?.LastResult);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("SyncButtonViewModel.TapAsync", ex);
            _reportMessage(_localizer.GetFormatString(
                "Sync.Outcome.Failed", ex.Message));
        }
        finally
        {
            IsBusy = false;
            await RefreshPendingAsync().ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Only outcomes the spinning icon cannot explain are
    /// reported: backoff (with remaining minutes — manual
    /// sync cannot cross it), locked pause, and failures.
    /// A clean round needs no toast; the badge clearing and
    /// the icon stopping are the feedback.
    /// </summary>
    private void ReportOutcome(SyncResult? result)
    {
        switch (result?.Outcome)
        {
            case SyncOutcome.Backoff:
            case SyncOutcome.RateLimited:
                _reportMessage(_localizer.GetFormatString(
                    "Sync.Outcome.Backoff",
                    MinutesUntil(result.NextEligibleAt)));
                break;
            case SyncOutcome.LockedPaused:
                _reportMessage(_localizer.GetFormatString(
                    "Sync.Outcome.Locked", result.PendingCount));
                break;
            case SyncOutcome.Unauthorized:
                _reportMessage(_localizer.GetString("Sync.Outcome.Unauthorized"));
                break;
            case SyncOutcome.CertificateUnsupported:
                _reportMessage(_localizer.GetString("Sync.Outcome.Certificate"));
                break;
            case SyncOutcome.Failed:
            case SyncOutcome.IntegrityStopped:
            case SyncOutcome.UpgradeRequired:
            case SyncOutcome.EncryptionGateBlocked:
                _reportMessage(_localizer.GetFormatString(
                    "Sync.Outcome.Failed", result.Outcome.ToString()));
                break;
        }
    }

    private static int MinutesUntil(DateTimeOffset? when) => when is { } value
        ? Math.Max(1, (int)Math.Ceiling((value - DateTimeOffset.UtcNow).TotalMinutes))
        : 1;

    /// <summary>
    /// Re-reads the pending count (badge) and joined state.
    /// Coalesced: StateChanged can fire in bursts during a
    /// round, and one trailing re-read settles the badge.
    /// </summary>
    public Task RefreshPendingAsync()
    {
        if (_coordinator is null) return Task.CompletedTask;

        TaskCompletionSource completion;
        lock (_refreshLock)
        {
            if (_refresh is not null)
            {
                _refreshQueued = true;
                return _refresh.Task;
            }

            completion = _refresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _ = RefreshUntilCurrentAsync(completion);
        return completion.Task;
    }

    private async Task RefreshUntilCurrentAsync(TaskCompletionSource completion)
    {
        while (true)
        {
            try
            {
                var status = await _coordinator!.GetStatusAsync().ConfigureAwait(true);
                PendingCount = status?.PendingCount ?? 0;
                _isJoined = status?.LibraryId is not null;
            }
            catch (Exception ex)
            {
                CrashLog.WriteCrash("SyncButtonViewModel.RefreshPendingAsync", ex);
            }

            lock (_refreshLock)
            {
                if (!_refreshQueued)
                {
                    _refresh = null;
                    completion.SetResult();
                    return;
                }
                _refreshQueued = false;
            }
        }
    }
}

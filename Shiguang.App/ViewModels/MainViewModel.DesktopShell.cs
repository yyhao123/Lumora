using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.App.Diagnostics;

namespace Shiguang.App.ViewModels;

/// <summary>The desktop main window's resident pages (PC 五模块入主窗，
/// approved mockup shi-guang-pcduan-ce-bian-lan-gai-ban-xiao-guo-tu).
/// The first five are the 62px module rail; Report / AiChat are
/// in-window pages reached from the Tools menu / accounting page and
/// left via the rail (their in-page back button returns to the page
/// they were opened from). No module main page opens a window any
/// more; small edit/confirm dialogs are unaffected.</summary>
public enum DesktopModule
{
    Diary,
    Accounting,
    Vault,
    Ssh,
    Reader,
    Report,
    AiChat,
}

public sealed partial class MainViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDiaryModule))]
    [NotifyPropertyChangedFor(nameof(IsAccountingModule))]
    [NotifyPropertyChangedFor(nameof(IsVaultModule))]
    [NotifyPropertyChangedFor(nameof(IsSshModule))]
    [NotifyPropertyChangedFor(nameof(IsReaderModule))]
    [NotifyPropertyChangedFor(nameof(IsReportModule))]
    [NotifyPropertyChangedFor(nameof(IsAiChatModule))]
    [NotifyPropertyChangedFor(nameof(CurrentModuleTitle))]
    [NotifyPropertyChangedFor(nameof(HasUnsavedDiaryDraft))]
    private DesktopModule _currentModule = DesktopModule.Diary;

    /// <summary>SSH page sub-state: false = host list, true = terminal.
    /// The terminal view stays resident either way, so flipping this
    /// (or leaving the SSH module entirely) never disposes a live
    /// session; only 断开 / the terminal's own back ends it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSshHostListPage))]
    [NotifyPropertyChangedFor(nameof(ShowSshHostPane))]
    [NotifyPropertyChangedFor(nameof(ShowSshTerminalPane))]
    private bool _isSshTerminalPage;

    public bool IsSshHostListPage => !IsSshTerminalPage;

    /// <summary>Narrow window: host list and terminal take turns
    /// full-width instead of sitting side by side (mockup SSH page
    /// is two-pane at 1440, single-pane at 860). The view sets this
    /// from the window width; the session is untouched either way.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSshHostPane))]
    [NotifyPropertyChangedFor(nameof(ShowSshTerminalPane))]
    private bool _isSshNarrowLayout;

    public bool ShowSshHostPane => !IsSshNarrowLayout || IsSshHostListPage;
    public bool ShowSshTerminalPane => !IsSshNarrowLayout || IsSshTerminalPage;

    /// <summary>Host pane width: 320 beside the terminal, full
    /// content width when narrow on the list page (view-computed).</summary>
    [ObservableProperty]
    private double _sshHostPaneWidth = 380;

    /// <summary>Novel page sub-state: false = bookshelf, true = reading.
    /// Both views stay resident; leaving the module keeps the open
    /// book and its position.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReaderShelfPage))]
    private bool _isReaderReadingPage;

    public bool IsReaderShelfPage => !IsReaderReadingPage;

    /// <summary>Where Report / AiChat's back button returns to.</summary>
    private DesktopModule _moduleBeforeOverlayPage = DesktopModule.Diary;

    /// <summary>True only for the vault → SSH host-edit jump: the vault
    /// session stays unlocked while editing that host in the SSH page,
    /// and locks when the user then leaves SSH for anywhere but the
    /// vault. Every other way of leaving the vault page locks at once.</summary>
    private bool _vaultUnlockCarriedToSsh;

    private bool _moduleSwitchInFlight;

    public bool IsDiaryModule => CurrentModule == DesktopModule.Diary;
    public bool IsAccountingModule => CurrentModule == DesktopModule.Accounting;
    public bool IsVaultModule => CurrentModule == DesktopModule.Vault;
    public bool IsSshModule => CurrentModule == DesktopModule.Ssh;
    public bool IsReaderModule => CurrentModule == DesktopModule.Reader;
    public bool IsReportModule => CurrentModule == DesktopModule.Report;
    public bool IsAiChatModule => CurrentModule == DesktopModule.AiChat;

    /// <summary>Title-bar module name; follows the rail selection.</summary>
    public string CurrentModuleTitle => Localizer.GetString(CurrentModule switch
    {
        DesktopModule.Accounting => "Desktop.Module.Accounting",
        DesktopModule.Vault => "Desktop.Module.Vault",
        DesktopModule.Ssh => "Desktop.Module.Ssh",
        DesktopModule.Reader => "Desktop.Module.Reader",
        DesktopModule.Report => "Desktop.Module.Report",
        DesktopModule.AiChat => "Desktop.Module.AiChat",
        _ => "Desktop.Module.Diary",
    });

    /// <summary>Amber dot on the rail's diary item: unsaved draft
    /// while another module is showing. Leaving the diary saves
    /// first, so this only appears when that save could not land
    /// (the switch is then refused) or a later autosave is pending.</summary>
    public bool HasUnsavedDiaryDraft => DiaryEditor.IsDirty && !IsDiaryModule;

    /// <summary>Green dot on the rail's SSH item while a session is up.</summary>
    public bool IsSshConnected => Terminal.IsConnected;

    /// <summary>Rail / Ctrl+1..5 entry. Parameter is the module name
    /// ("Diary".."Reader") so axaml needs no enum converter.</summary>
    [RelayCommand]
    private async Task SwitchModuleAsync(string? moduleName)
    {
        if (Enum.TryParse<DesktopModule>(moduleName, ignoreCase: true, out var module))
        {
            await SwitchToModuleAsync(module);
        }
    }

    /// <summary>
    /// The one module-switch path. Leaving the diary first saves to
    /// disk and runs the exit-edit sync round exactly once (the
    /// coordinator itself sends nothing when nothing is pending);
    /// a failed save keeps the user on the diary page with the
    /// content intact and a visible status. Leaving the vault
    /// re-locks it (except the host-edit carry into SSH). Entering
    /// a module runs the same Prepare the old dialog open ran.
    /// Returns false when the switch was refused (save failure).
    /// </summary>
    public async Task<bool> SwitchToModuleAsync(DesktopModule target)
    {
        if (target == CurrentModule || _moduleSwitchInFlight)
        {
            return target == CurrentModule;
        }

        _moduleSwitchInFlight = true;
        try
        {
            var leaving = CurrentModule;

            if (leaving == DesktopModule.Diary && target != DesktopModule.Diary)
            {
                if (!await SaveDiaryBeforeLeavingAsync())
                {
                    StatusMessage = Localizer.GetString("Desktop.Module.SaveFailedStay");
                    return false;
                }
            }

            // Vault relock: leaving the vault page locks the shared
            // vault session, so coming back needs the master password
            // again. The single exception is the vault-initiated SSH
            // host edit (flag set by that jump, consumed here); the
            // carry then locks on the way out of SSH instead. An
            // established SSH terminal is unaffected by the lock
            // (existing D1 semantics), only reconnect needs unlock.
            var carryToSsh = leaving == DesktopModule.Vault
                && target == DesktopModule.Ssh
                && _vaultUnlockCarriedToSsh;
            if (leaving == DesktopModule.Vault && !carryToSsh)
            {
                await LockVaultAsync();
            }
            else if (leaving == DesktopModule.Ssh
                     && _vaultUnlockCarriedToSsh
                     && target != DesktopModule.Vault)
            {
                await LockVaultAsync();
            }

            if (!carryToSsh && target != DesktopModule.Ssh)
            {
                _vaultUnlockCarriedToSsh = false;
            }

            if (target is DesktopModule.Report or DesktopModule.AiChat
                && leaving is not (DesktopModule.Report or DesktopModule.AiChat))
            {
                _moduleBeforeOverlayPage = leaving;
            }

            CurrentModule = target;
            await PrepareModuleAsync(target);
            return true;
        }
        finally
        {
            _moduleSwitchInFlight = false;
        }
    }

    /// <summary>Back from Report / AiChat to the page they opened from.</summary>
    public async Task ReturnFromOverlayPageAsync()
    {
        if (CurrentModule is DesktopModule.Report or DesktopModule.AiChat)
        {
            await SwitchToModuleAsync(_moduleBeforeOverlayPage);
        }
    }

    private async Task<bool> SaveDiaryBeforeLeavingAsync()
    {
        try
        {
            if (DiaryEditor.IsDirty)
            {
                // RequestSave routes through the editor surface when
                // one is attached (the WebView flushes its latest
                // content first); with no surface it saves directly.
                DiaryEditor.RequestSave();
            }

            await DiaryEditor.WaitForPendingSavesAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CrashLog.WriteCrash("MainViewModel.SaveDiaryBeforeLeavingAsync", ex);
            return false;
        }

        if (DiaryEditor.IsDirty)
        {
            // Save was refused or failed (locked book, decrypt
            // failure, IO): stay on the diary page, keep everything.
            return false;
        }

        // Exit-edit sync, once: NotifyEditorExitedAsync ends the
        // editing session and only sends requests when local work
        // is actually pending (编辑静默 / 退出同步 rule unchanged).
        if (_syncCoordinator is { IsEditingSession: true })
        {
            try
            {
                await _syncCoordinator.NotifyEditorExitedAsync();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Sync failure must not trap the user on the page;
                // the capsule/status already carry the outcome and
                // the pending work retries on the normal schedule.
                CrashLog.WriteCrash("MainViewModel.SwitchModule sync", ex);
            }
        }

        return true;
    }

    private async Task LockVaultAsync()
    {
        _vaultUnlockCarriedToSsh = false;
        if (Vault is not null)
        {
            // Same command as the vault page's 立即锁定 button:
            // best-effort publish, then session lock wipes plaintext.
            await Vault.LockCommand.ExecuteAsync(null);
        }
    }

    private async Task PrepareModuleAsync(DesktopModule module)
    {
        try
        {
            switch (module)
            {
                case DesktopModule.Accounting when Accounting is not null:
                    await Accounting.PrepareAsync();
                    break;
                case DesktopModule.Vault when Vault is not null:
                    await Vault.PrepareAsync();
                    break;
                case DesktopModule.Ssh:
                    // Returning to a live terminal must not reset the
                    // page to the host list under it; Prepare only
                    // runs for the list page (it also re-decides
                    // locked vs list from the vault session).
                    if (!IsSshTerminalPage && !Servers.IsEditPage)
                    {
                        await Servers.PrepareAsync();
                    }

                    break;
                case DesktopModule.Reader:
                    await Reader.LoadAsync();
                    break;
                case DesktopModule.Report when Report is not null:
                    await Report.PrepareAsync(_pendingReportMonth);
                    _pendingReportMonth = null;
                    break;
                case DesktopModule.AiChat when AiChat is not null:
                    await AiChat.PrepareAsync();
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            CrashLog.WriteCrash($"MainViewModel.PrepareModule {module}", ex);
        }
    }

    private string? _pendingReportMonth;

    /// <summary>Accounting page's report entry carries its month.</summary>
    public async Task OpenReportPageAsync(string? presetMonth)
    {
        _pendingReportMonth = presetMonth;
        await SwitchToModuleAsync(DesktopModule.Report);
    }

    /// <summary>Host row tap in the SSH page: show the terminal page
    /// in-window and start connecting (the old stacked window).</summary>
    public async Task OpenTerminalPageAsync(SshHostItemViewModel host)
    {
        IsSshTerminalPage = true;
        if (CurrentModule != DesktopModule.Ssh)
        {
            await SwitchToModuleAsync(DesktopModule.Ssh);
        }

        await Terminal.ConnectAsync(host);
    }

    /// <summary>Terminal back / close: return to the host list. The
    /// terminal VM's Close already ended the session (existing
    /// semantics); switching modules never calls this.</summary>
    public void CloseTerminalPage()
    {
        IsSshTerminalPage = false;
        _ = Servers.PrepareAsync();
    }

    /// <summary>Bookshelf tap: reading page in-window, book opens in
    /// the resident ReaderView; position survives module switches.</summary>
    public async Task OpenReadingPageAsync(Guid bookId)
    {
        IsReaderReadingPage = true;
        if (CurrentModule != DesktopModule.Reader)
        {
            await SwitchToModuleAsync(DesktopModule.Reader);
        }

        await ReaderSession.OpenBookAsync(bookId);
    }

    /// <summary>Reader back: shelf again, session closed like the old
    /// reading window's close (progress flush inside CloseBookAsync).</summary>
    public async Task CloseReadingPageAsync()
    {
        // SessionClosed (wired in the constructor) flips back to
        // the shelf and reloads it, whichever path closed the book.
        if (ReaderSession.IsBookOpen)
        {
            await ReaderSession.CloseBookAsync();
        }
        else
        {
            IsReaderReadingPage = false;
        }
    }

    /// <summary>Vault ssh-host 编辑 jump: switch to SSH carrying the
    /// unlock, land on that host's edit form. False = host missing.</summary>
    public async Task<bool> EditSshHostFromVaultAsync(Guid hostId)
    {
        _vaultUnlockCarriedToSsh = true;
        if (!await SwitchToModuleAsync(DesktopModule.Ssh))
        {
            _vaultUnlockCarriedToSsh = false;
            return false;
        }

        IsSshTerminalPage = false;
        var edited = await Servers.EditHostByIdAsync(hostId);
        if (!edited)
        {
            StatusMessage = Localizer.GetString("Vault.HostMissing");
        }

        return edited;
    }

    /// <summary>Report / AI source-entry tap: back to the diary page
    /// with that entry open (the old close-window-then-open).</summary>
    public async Task OpenEntryInDiaryAsync(Guid entryId)
    {
        if (await SwitchToModuleAsync(DesktopModule.Diary))
        {
            await OpenEntryByIdAsync(entryId);
        }
    }
}

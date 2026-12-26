using CommunityToolkit.Mvvm.ComponentModel;
using Shiguang.Core.Services;
using CommunityToolkit.Mvvm.Input;

namespace Shiguang.App.ViewModels;

/// <summary>
/// Desktop directory tab + 「只看日记」 switch (batch 1, final form
/// after the three-column layout was rejected on device): the
/// diary page stays two columns — the 320px list column and the
/// editor. 目录 is the fourth list-column tab （列表/归档/时间线/目录）;
/// the directory list and the drilled-in detail (breadcrumb, AI
/// permission card, direct entries) live in that same column, and
/// clicking an entry opens it in the editor on the right. No tree
/// column, no inspector column, no drawer.
///
/// 「只看日记」 (default on, persisted): on = list / archive /
/// timeline / calendar / entry counts cover diary-kind directories
/// only; off = knowledge entries mix in carrying a directory
/// badge. Streak, writing reminder and the annual report always
/// count diary-kind only; search always spans every directory and
/// labels hits with their directory.
/// </summary>
public sealed partial class MainViewModel
{
    [ObservableProperty]
    private bool _isDirectoriesMode;

    [ObservableProperty]
    private bool _isDiaryOnly = SettingKeys.DefaultDesktopDiaryOnly;

    /// <summary>The directory list/detail surface shows only in 目录 mode.</summary>
    public bool ShowDirectories => IsDirectoriesMode;

    partial void OnIsDirectoriesModeChanged(bool value)
    {
        NotifyListSurfacesChanged();
        OnPropertyChanged(nameof(ShowDirectories));
    }

    partial void OnIsDiaryOnlyChanged(bool value)
    {
        DiaryList.DiaryOnly = value;
        if (!_layoutPreferencesLoaded)
        {
            return;
        }

        PersistLayoutPreference(SettingKeys.DesktopDiaryOnly, value);
        if (CanLoadBookSurfaces)
        {
            // List / archive / timeline / calendar / counts all
            // re-scope from one shared snapshot pair.
            QueueSurfaceRefresh(full: true);
        }
    }

    /// <summary>
    /// 目录 tab: enter (or, re-tapped from a detail, return to) the
    /// directory list in the list column. The editor stays resident
    /// on the right exactly as in every other tab.
    /// </summary>
    [RelayCommand]
    private async Task ShowDirectoriesModeAsync()
    {
        if (IsDirectoriesMode)
        {
            Directories?.BackToDirectoryList();
            return;
        }

        SetListMode("Directories");
        if (Directories is not null)
        {
            Directories.DesktopActive = true;
            if (CanLoadBookSurfaces)
            {
                await Directories.LoadAsync();
            }
        }
    }

    /// <summary>
    /// Leave the 目录 tab for another mode: no directory stays
    /// selected/highlighted behind the original list.
    /// </summary>
    public void ExitDirectoryTab()
    {
        if (Directories is not null)
        {
            Directories.DesktopActive = false;
            Directories.ClearDesktopSelection();
        }

        if (DiaryList.CurrentDirectoryId is not null)
        {
            // Opening a directory entry scoped the shared list to
            // that directory; leaving the tab restores the scoped
            // (只看日记) all-entries list, keeping the open entry
            // selected in the editor.
            _ = DiaryList.LoadAsync(DiaryList.SelectedEntry?.Id);
        }
    }

    /// <summary>
    /// Settings → AI entries （操作记录 / AI 接入与令牌， batch 2/3
    /// surfaces live there): jump to settings → AI as-is.
    /// </summary>
    [RelayCommand]
    private void OpenSettingsAi()
    {
        EnsureDesktopSettings().SelectCategoryCommand.Execute(
            DesktopSettingsCategory.Ai);
        DesktopSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Directory-detail permission row → 操作记录： same audit page
    /// as settings AI bottom 查看 (batch 3), inside the settings
    /// shell with AI selected.
    /// </summary>
    [RelayCommand]
    private async Task OpenSettingsAuditAsync()
    {
        EnsureDesktopSettings().SelectCategoryCommand.Execute(
            DesktopSettingsCategory.Ai);
        if (Directories is not null)
        {
            await Directories.OpenDesktopAuditCommand.ExecuteAsync(null);
        }

        DesktopSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Directory-editor AI row (desktop overlay): close the editor
    /// card and show the directory detail's permission card instead
    /// of the mobile AI-permission page.
    /// </summary>
    [RelayCommand]
    private async Task CloseDirectoryEditorShowPermissionsAsync()
    {
        if (Directories is null)
        {
            return;
        }

        if (!IsDirectoriesMode)
        {
            SetListMode("Directories");
            Directories.DesktopActive = true;
        }

        await Directories.CloseEditorShowPermissionsAsync();
    }

    /// <summary>
    /// Entry opened/created from the directory detail: highlight it
    /// in the detail list; the editor on the right is already the
    /// destination (two columns, nothing to collapse).
    /// </summary>
    private void EnterDirectoryEditing(Guid entryId) =>
        Directories?.SetSelectedEntry(entryId);

    /// <summary>
    /// Editor header directory label: the open entry's directory
    /// path, so a knowledge article never reads as a diary entry.
    /// </summary>
    public string CurrentEntryDirectoryText =>
        DiaryList.SelectedEntry is { } entry && Directories is not null
            ? Directories.DirectoryPathFor(entry.DirectoryId)
            : string.Empty;

    public bool HasCurrentEntryDirectory =>
        CurrentEntryDirectoryText.Length > 0;

    private void NotifyCurrentEntryDirectory()
    {
        OnPropertyChanged(nameof(CurrentEntryDirectoryText));
        OnPropertyChanged(nameof(HasCurrentEntryDirectory));
    }
}

using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Shiguang.App.ViewModels;

/// <summary>
/// Desktop directory workspace (batch 1, mockup
/// shi-guang-zhuo-mian-mu-lu-yu-aiquan-xian-xiao-guo-tu): the diary
/// page gains a 228px directory tree (left), the entry column
/// (~320px, middle) and a 308px AI-permission inspector (right,
/// directory-centred axis, same rows as mobile).
///
/// States:
/// - Non-directory mode （全部/收藏/日历/时间线/归档/全局搜索）:
///   tree + original entry list + editor, exactly the old behaviour
///   with the tree added on the left.
/// - Directory browse: tree + directory entries + inspector; the
///   editor is hidden, never unloaded (WebView/cursor survive).
/// - Directory edit (entry clicked / created here): tree + entries
///   + editor; the inspector closes and can be reopened as its own
///   column — it never overlays the native WebView (airspace),
///   except in the narrow-window drawer, which suppresses the
///   native surface while open (MainView code-behind).
///
/// Column widths are fixed constants (never copy-driven); the
/// middle column is the flexible one only while browsing, with a
/// 320px floor. The sidebar toggle folds tree + entries together
/// (its old semantics: fold the diary list column).
/// </summary>
public sealed partial class MainViewModel
{
    public const double DirectoryTreeWidth = 228;
    public const double DirectoryInspectorWidth = 308;
    public const double DirectoryEntriesWidth = 320;

    /// <summary>Below this the inspector becomes a drawer while browsing.</summary>
    public const double InspectorDrawerBelowWidth = 960;

    /// <summary>
    /// Below this the inspector becomes a drawer while editing —
    /// as a column it would squeeze the editor under ~360px
    /// (62 rail + 228 tree + 320 entries + 308 inspector).
    /// </summary>
    public const double InspectorDrawerBelowWidthEditing = 1280;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirectoryBrowseState))]
    [NotifyPropertyChangedFor(nameof(ShowDirectoryEditor))]
    [NotifyPropertyChangedFor(nameof(ShowInspectorColumn))]
    [NotifyPropertyChangedFor(nameof(ShowInspectorDrawer))]
    [NotifyPropertyChangedFor(nameof(TreeColumnWidth))]
    [NotifyPropertyChangedFor(nameof(EntriesColumnWidth))]
    [NotifyPropertyChangedFor(nameof(EditorColumnWidth))]
    [NotifyPropertyChangedFor(nameof(InspectorColumnWidth))]
    private bool _isDirectoryWorkspace;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirectoryBrowseState))]
    [NotifyPropertyChangedFor(nameof(ShowDirectoryEditor))]
    [NotifyPropertyChangedFor(nameof(ShowInspectorColumn))]
    [NotifyPropertyChangedFor(nameof(ShowInspectorDrawer))]
    [NotifyPropertyChangedFor(nameof(EntriesColumnWidth))]
    [NotifyPropertyChangedFor(nameof(EditorColumnWidth))]
    [NotifyPropertyChangedFor(nameof(InspectorColumnWidth))]
    private bool _isDirectoryEditing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowInspectorColumn))]
    [NotifyPropertyChangedFor(nameof(ShowInspectorDrawer))]
    [NotifyPropertyChangedFor(nameof(InspectorColumnWidth))]
    private bool _isInspectorOpen;

    /// <summary>Window width, fed by MainView on resize (drawer decision).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowInspectorColumn))]
    [NotifyPropertyChangedFor(nameof(ShowInspectorDrawer))]
    [NotifyPropertyChangedFor(nameof(InspectorColumnWidth))]
    private double _desktopWindowWidth = 1280;

    /// <summary>Browse state: three columns, editor hidden not unloaded.</summary>
    public bool IsDirectoryBrowseState => IsDirectoryWorkspace && !IsDirectoryEditing;

    /// <summary>Editor column shows outside browse state (non-directory or editing).</summary>
    public bool ShowDirectoryEditor => !IsDirectoryBrowseState;

    private bool InspectorAsDrawer => DesktopWindowWidth
        < (IsDirectoryEditing
            ? InspectorDrawerBelowWidthEditing
            : InspectorDrawerBelowWidth);

    /// <summary>Inspector as its own 308px column (never over the WebView).</summary>
    public bool ShowInspectorColumn =>
        IsDirectoryWorkspace && IsInspectorOpen && !InspectorAsDrawer;

    /// <summary>
    /// Narrow-window inspector drawer. While open the editor's
    /// native surface is suppressed (airspace), restored on close.
    /// </summary>
    public bool ShowInspectorDrawer =>
        IsDirectoryWorkspace && IsInspectorOpen && InspectorAsDrawer;

    public GridLength TreeColumnWidth => IsSidebarVisible
        ? new GridLength(DirectoryTreeWidth)
        : new GridLength(0);

    public GridLength EntriesColumnWidth => IsDirectoryBrowseState
        ? new GridLength(1, GridUnitType.Star)
        : new GridLength(DirectoryEntriesWidth);

    public GridLength EditorColumnWidth => IsDirectoryBrowseState
        ? new GridLength(0)
        : new GridLength(1, GridUnitType.Star);

    public GridLength InspectorColumnWidth => ShowInspectorColumn
        ? new GridLength(DirectoryInspectorWidth)
        : new GridLength(0);

    /// <summary>Tree row tap: enter (or stay in) the workspace, browse state.</summary>
    [RelayCommand]
    private async Task SelectDirectoryWorkspaceAsync(DirectoryRowViewModel? row)
    {
        if (row is null || Directories is null)
        {
            return;
        }

        IsDirectoryWorkspace = true;
        IsDirectoryEditing = false;
        IsInspectorOpen = true;
        Directories.DesktopWorkspaceActive = true;
        ShowEntryListMode();
        await Directories.SelectDirectoryAsync(row.Id);
    }

    /// <summary>
    /// Leave the workspace for a non-directory mode. The original
    /// list + editor behaviour resumes untouched; no directory
    /// stays selected/highlighted behind it.
    /// </summary>
    public void ExitDirectoryWorkspace()
    {
        if (!IsDirectoryWorkspace)
        {
            return;
        }

        IsDirectoryWorkspace = false;
        IsDirectoryEditing = false;
        IsInspectorOpen = false;
        if (Directories is not null)
        {
            Directories.DesktopWorkspaceActive = false;
            Directories.ClearDesktopSelection();
        }
    }

    [RelayCommand]
    private void ToggleInspector() => IsInspectorOpen = !IsInspectorOpen;

    [RelayCommand]
    private void CloseInspector() => IsInspectorOpen = false;

    /// <summary>Left-column archive entry: jump to the existing archive mode.</summary>
    [RelayCommand]
    private void OpenArchiveFromTree()
    {
        ExitDirectoryWorkspace();
        ShowArchiveMode();
    }

    /// <summary>
    /// Inspector 操作记录 / AI 接入与令牌 entries (batch 2/3 surfaces
    /// live there): jump to settings → AI, pairing/audit as-is.
    /// </summary>
    [RelayCommand]
    private void OpenSettingsAi()
    {
        EnsureDesktopSettings().SelectCategoryCommand.Execute(
            DesktopSettingsCategory.Ai);
        DesktopSettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Directory-editor AI row (desktop overlay): close the editor
    /// panel and show the inspector instead of the mobile
    /// AI-permission page.
    /// </summary>
    [RelayCommand]
    private void CloseDirectoryEditorShowInspector()
    {
        Directories?.CloseEditorCommand.Execute(null);
        if (IsDirectoryWorkspace)
        {
            IsInspectorOpen = true;
        }
    }

    /// <summary>
    /// Entry opened/created from the directory column: browse →
    /// edit (inspector closes, reopenable as a column). Clicking
    /// another entry while already editing keeps the inspector as
    /// the user left it.
    /// </summary>
    private void EnterDirectoryEditing(Guid entryId)
    {
        if (!IsDirectoryWorkspace)
        {
            return;
        }

        if (!IsDirectoryEditing)
        {
            IsInspectorOpen = false;
        }

        IsDirectoryEditing = true;
        Directories?.SetSelectedEntry(entryId);
    }
}

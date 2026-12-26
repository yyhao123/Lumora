using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
using Shiguang.Core.Ai;
using Shiguang.Core.AiAccess;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;

namespace Shiguang.App.ViewModels;

/// <summary>
/// Directories + AI access management, shared by the mobile 目录
/// segment and the desktop settings AI page. One view-model owns:
/// directory CRUD, per-directory entry lists, entry move (user-only),
/// the AI master switch, client pairing (token minting; only the hash
/// is stored, plaintext goes solely into the bridge config file),
/// directory x client grants with the diary-directory second
/// confirmation, and the audit list. Pairing controls are desktop
/// only (<see cref="ShowPairing"/>); the phone can view/change grants
/// and flip the master switch.
/// </summary>
public sealed partial class DirectoriesViewModel : LocalizedViewModelBase
{
    private readonly IDirectoryRepository _directories;
    private readonly IAiAccessStore _aiStore;
    private readonly ISecureClipboardService? _clipboard;
    private readonly IAiCredentialCustodyService? _aiCustody;
    private readonly string _dataDirectory;
    private bool _builtinConfigured;
    private string _builtinProviderName = string.Empty;
    private string _builtinModelName = string.Empty;

    // Summary cache for the detail entry cards: hydrated summaries
    // survive row rebuilds without re-decrypting bodies.
    private readonly Dictionary<Guid, string> _summaryCache = [];
    private Guid? _selectedEntryId;

    private IReadOnlyList<DiaryDirectory> _directoryData = [];
    private IReadOnlyList<AiClientRecord> _clientData = [];
    private IReadOnlyList<AiDirectoryPermission> _permissionData = [];

    [ObservableProperty]
    private bool _masterEnabled;

    [ObservableProperty]
    private bool _isEntriesOpen;

    /// <summary>
    /// Desktop detail: AI permission is a one-line summary at the
    /// bottom (content first); expanding reveals the four-level
    /// grant cards. Reset on every directory change.
    /// </summary>
    [ObservableProperty]
    private bool _isDesktopPermissionExpanded;

    [RelayCommand]
    private void ToggleDesktopPermission() =>
        IsDesktopPermissionExpanded = !IsDesktopPermissionExpanded;

    /// <summary>One-line permission summary for the desktop detail bottom.</summary>
    public string DesktopPermissionSummaryText
    {
        get
        {
            var title = Localizer.GetString("Dir.Desktop.InspectorTitle");
            if (SelectedIsChild)
            {
                return InheritBarText;
            }

            var grants = ClientGrants
                .Where(g => g.Level != AiPermissionLevel.Off)
                .Select(g => string.Format(
                    CultureInfo.CurrentCulture,
                    Localizer.GetString("Dir.AiBadge"), g.Name, LevelText(g.Level)))
                .ToList();
            if (grants.Count == 0)
            {
                return $"{title} · {Localizer.GetString("Dir.AiOff")}";
            }

            var text = $"{title} · {string.Join(" · ", grants)}";
            return MasterEnabled
                ? text
                : $"{text} · {Localizer.GetString("AiAccess.Master")}{LevelText(AiPermissionLevel.Off)}";
        }
    }

    [ObservableProperty]
    private string _selectedDirectoryName = string.Empty;

    [ObservableProperty]
    private bool _isEditorOpen;

    [ObservableProperty]
    private string _editorName = string.Empty;

    [ObservableProperty]
    private string _editorPurpose = string.Empty;

    [ObservableProperty]
    private bool _editorCountsAsDiary;

    [ObservableProperty]
    private bool _editorIsLifeDiary;

    [ObservableProperty]
    private string _customClientName = string.Empty;

    [ObservableProperty]
    private string _configSnippet = string.Empty;

    [ObservableProperty]
    private string _configCommand = string.Empty;

    [ObservableProperty]
    private string _statusText = string.Empty;

    /// <summary>Pairing success banner (desktop settings): shown after
    /// pairing/regenerating, with a jump straight to the 目录 tab
    /// to open grants. Dismissed by the user or on lock.</summary>
    [ObservableProperty]
    private string _pairingBannerText = string.Empty;

    public bool HasPairingBanner => PairingBannerText.Length > 0;

    partial void OnPairingBannerTextChanged(string value) =>
        OnPropertyChanged(nameof(HasPairingBanner));

    /// <summary>Raised by the banner button: shell closes settings
    /// and shows the diary page 目录 tab.</summary>
    public event EventHandler? PairingGoDirectoriesRequested;

    [RelayCommand]
    private void PairingGoDirectories()
    {
        PairingBannerText = string.Empty;
        PairingGoDirectoriesRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void DismissPairingBanner() => PairingBannerText = string.Empty;

    [ObservableProperty]
    private string _confirmText = string.Empty;

    [ObservableProperty]
    private string _confirmTitle = string.Empty;

    [ObservableProperty]
    private bool _isAiPermissionOpen;

    [ObservableProperty]
    private bool _isAuditOpen;

    [ObservableProperty]
    private string _editorIcon = "folder";

    [ObservableProperty]
    private string _editorColor = "blue";

    [ObservableProperty]
    private bool _isConfirmOpen;

    [ObservableProperty]
    private bool _isMenuOpen;

    [ObservableProperty]
    private string _moveErrorText = string.Empty;

    [ObservableProperty]
    private string _editorErrorText = string.Empty;

    private Guid? _editingDirectoryId;
    private Guid? _selectedDirectoryId;
    private Guid? _selectedClientId;
    private Guid? _moveEntryId;
    private Guid? _aiDirectoryId;
    private bool _aiReturnToEditor;
    private bool _editorReturnToEntries;
    private Func<Task>? _confirmAction;

    // Nested directories (max 3 levels): expansion state lives here,
    // top-level rows start expanded so level 2 is visible, level 3
    // stays folded until its parent row is opened.
    private readonly HashSet<Guid> _expandedIds = [];
    private readonly HashSet<Guid> _knownDirectoryIds = [];
    private Guid? _menuDirectoryId;
    private Guid? _editorParentId;
    private Guid? _aiInheritedFromId;

    private enum MovePickerMode { None, Entry, Directory, Parent }

    private MovePickerMode _moveMode;
    private Guid? _moveDirectoryId;
    private string _moveEntryTitle = string.Empty;
    private Guid? _moveSourceDirectoryId;
    private Guid? _moveSelectedId;
    private bool _moveHasSelection;

    public DirectoriesViewModel(
        IDirectoryRepository directories,
        IAiAccessStore aiStore,
        string dataDirectory,
        ISecureClipboardService? clipboard = null,
        IFuXLocalizer? localizer = null,
        IAiCredentialCustodyService? aiCustody = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _directories = directories;
        _aiStore = aiStore;
        _dataDirectory = dataDirectory;
        _clipboard = clipboard;
        _aiCustody = aiCustody;
    }

    /// <summary>Desktop settings shows pairing/token controls; mobile hides them.</summary>
    public bool ShowPairing { get; set; }

    /// <summary>AI section expanded (desktop settings) or collapsed behind its header (mobile 目录 segment).</summary>
    [ObservableProperty]
    private bool _isAiSectionOpen;

    /// <summary>True after ClearForLock until an explicit unlock reload.</summary>
    [ObservableProperty]
    private bool _isClearedForLock;

    /// <summary>
    /// The desktop 目录 tab is showing (set by the shell). While
    /// active, selection drives the detail permission card, editor
    /// close keeps the detail, and breadcrumb root returns to the
    /// directory list. Mobile never sets it.
    /// </summary>
    public bool DesktopActive { get; set; }

    public bool ShowChildHints => ChildHints.Count > 0;

    public bool HasSelectedDirectory => SelectedDirectory is not null;

    public Guid? SelectedDirectoryId => _selectedDirectoryId;

    public bool SelectedIsChild => SelectedDirectory is { } d && DepthOf(d) > 1;

    public string SelectedDirectoryKindText => SelectedDirectory is { } d
        ? Localizer.GetString(d.Kind == DirectoryKind.Diary
            ? "Dir.KindDiary" : "Dir.KindKnowledge")
        : string.Empty;

    /// <summary>Dashed 新建子目录 under the selected directory (desktop detail).</summary>
    public bool ShowNewChildOfSelected =>
        SelectedDirectory is { IsLifeDiary: false };

    public bool CanNewChildOfSelected =>
        SelectedDirectory is { IsLifeDiary: false } d && DepthOf(d) < 3;

    [RelayCommand]
    private void NewChildOfSelected()
    {
        if (CanNewChildOfSelected && _selectedDirectoryId is { } id)
        {
            NewChildDirectory(id);
        }
    }

    /// <summary>去顶层修改: select the root the grants live on.</summary>
    [RelayCommand]
    private async Task SelectRootOfSelectedAsync()
    {
        if (SelectedDirectory is { } directory)
        {
            await SelectDirectoryAsync(RootOf(directory).Id).ConfigureAwait(true);
        }
    }

    /// <summary>Highlight the entry open in the desktop editor.</summary>
    public void SetSelectedEntry(Guid? entryId)
    {
        _selectedEntryId = entryId;
        foreach (var row in Entries)
        {
            row.IsSelected = row.EntryId == entryId;
        }
    }

    /// <summary>
    /// Leaving the desktop 目录 tab for another mode
    /// （列表/归档/时间线/全局搜索）: no directory stays selected or
    /// highlighted behind the original list.
    /// </summary>
    public void ClearDesktopSelection()
    {
        _selectedDirectoryId = null;
        _selectedEntryId = null;
        SelectedDirectoryName = string.Empty;
        Entries.Clear();
        _aiDirectoryId = null;
        _aiInheritedFromId = null;
        IsEntriesOpen = false;
        IsDesktopPermissionExpanded = false;
        RebuildRows();
        NotifySelectedDirectory();
    }

    /// <summary>Raised when breadcrumb root is tapped on desktop: back to the directory list.</summary>
    public event EventHandler? DirectoryListRequested;

    [RelayCommand]
    private void ToggleAiSection() => IsAiSectionOpen = !IsAiSectionOpen;

    /// <summary>Every directory, depth-first; desktop chips bind this flat list.</summary>
    public ObservableCollection<DirectoryRowViewModel> Directories { get; } = [];

    /// <summary>Rows visible in the mobile tree given expansion state.</summary>
    public ObservableCollection<DirectoryRowViewModel> VisibleDirectories { get; } = [];

    /// <summary>
    /// Desktop 目录 tab groups: 生活日记 pinned first, then diary-kind
    /// directories, then knowledge directories — each depth-first
    /// with the same expansion state as the mobile tree. Mobile
    /// keeps binding <see cref="VisibleDirectories"/> untouched.
    /// </summary>
    public ObservableCollection<DirectoryRowViewModel> DesktopDiaryDirectories { get; } = [];

    public ObservableCollection<DirectoryRowViewModel> DesktopKnowledgeDirectories { get; } = [];

    [ObservableProperty]
    private DirectoryRowViewModel? _lifeDiaryRow;

    public bool HasDesktopDiaryDirectories => DesktopDiaryDirectories.Count > 0;

    public bool HasDesktopKnowledgeDirectories => DesktopKnowledgeDirectories.Count > 0;

    public ObservableCollection<MoveTargetRowViewModel> MoveTargets { get; } = [];

    public ObservableCollection<BreadcrumbItemViewModel> BreadcrumbItems { get; } = [];

    public ObservableCollection<ChildDirectoryHintViewModel> ChildHints { get; } = [];

    public ObservableCollection<DirectoryEntryRowViewModel> Entries { get; } = [];

    public ObservableCollection<AiClientRowViewModel> Clients { get; } = [];

    public ObservableCollection<AiPermissionRowViewModel> Permissions { get; } = [];

    public ObservableCollection<AiAuditRowViewModel> Audit { get; } = [];

    /// <summary>Directory-centred grants (mockup screen 3, mobile): one row per paired client.</summary>
    public ObservableCollection<AiClientGrantRowViewModel> ClientGrants { get; } = [];

    public ObservableCollection<DirectoryIconOptionViewModel> EditorIconOptions { get; } = [];

    public ObservableCollection<DirectoryColorOptionViewModel> EditorColorOptions { get; } = [];

    /// <summary>
    /// True only on the directory list page. The mobile shell hides
    /// the archive block below while a sub-page (entries / editor /
    /// AI permission) is open, so the sub-page reads as its own page.
    /// </summary>
    public Geometry LockPath => DirectoryVisuals.LockGeometry;

    public bool IsListPage => !IsEntriesOpen && !IsEditorOpen && !IsAiPermissionOpen;

    public bool IsEntriesPage => IsEntriesOpen && !IsEditorOpen && !IsAiPermissionOpen;

    public bool IsEditorPage => IsEditorOpen && !IsAiPermissionOpen;

    /// <summary>Desktop settings form (client-centred axis, unchanged this round).</summary>
    public bool IsDesktopAiSection => IsAiSectionOpen && !IsEditorOpen && !IsAiPermissionOpen;

    private void NotifyPages()
    {
        OnPropertyChanged(nameof(IsListPage));
        OnPropertyChanged(nameof(IsEntriesPage));
        OnPropertyChanged(nameof(IsEditorPage));
        OnPropertyChanged(nameof(IsDesktopAiSection));
    }

    partial void OnIsEntriesOpenChanged(bool value) => NotifyPages();

    partial void OnMasterEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(DesktopPermissionSummaryText));
        OnPropertyChanged(nameof(PairingStatusText));
    }

    partial void OnIsAiSectionOpenChanged(bool value) => NotifyPages();

    partial void OnIsEditorOpenChanged(bool value)
    {
        NotifyPages();
        NotifyEditorDerived();
        OnPropertyChanged(nameof(HasDesktopOverlayOpen));
    }

    partial void OnEditorNameChanged(string value) =>
        OnPropertyChanged(nameof(EditorParentPathText));

    public bool HasEditorError => EditorErrorText.Length > 0;

    public bool HasMoveError => MoveErrorText.Length > 0;

    partial void OnEditorErrorTextChanged(string value) =>
        OnPropertyChanged(nameof(HasEditorError));

    partial void OnMoveErrorTextChanged(string value) =>
        OnPropertyChanged(nameof(HasMoveError));

    public bool ShowEmptyEntriesHint => HasNoEntries && ChildHints.Count == 0;

    private void NotifyEditorDerived()
    {
        OnPropertyChanged(nameof(EditorTitle));
        OnPropertyChanged(nameof(EditorCanOpenAi));
        OnPropertyChanged(nameof(EditorAiStatusText));
        OnPropertyChanged(nameof(EditorIsChild));
        OnPropertyChanged(nameof(EditorLevelText));
        OnPropertyChanged(nameof(EditorParentName));
        OnPropertyChanged(nameof(EditorParentPathText));
        OnPropertyChanged(nameof(EditorKindLocked));
        OnPropertyChanged(nameof(EditorKindNoteText));
        OnPropertyChanged(nameof(EditorDeleteNoteText));
        OnPropertyChanged(nameof(ShowEditorDelete));
        OnPropertyChanged(nameof(EditorAiInheritedNoteText));
    }

    partial void OnIsAiPermissionOpenChanged(bool value) => NotifyPages();

    partial void OnEditorIconChanged(string value) => RefreshEditorOptions();

    partial void OnEditorColorChanged(string value) => RefreshEditorOptions();

    public string EditorTitle => Localizer.GetString(
        _editingDirectoryId is not null ? "Dir.EditTitle"
        : _editorParentId is not null ? "Dir.NewChildTitle"
        : "Dir.NewTitle");

    /// <summary>
    /// The editor AI row opens the root directory's permission page:
    /// a saved directory grants on itself, a child (even unsaved)
    /// inherits its root, a brand-new top level must save first.
    /// </summary>
    public bool EditorCanOpenAi => _editingDirectoryId is not null || EditorIsChild;

    /// <summary>Grant summary on the editor AI row; children show the inherited root badge.</summary>
    public string EditorAiStatusText
    {
        get
        {
            if (EditorIsChild && EditorRoot is { } root)
            {
                return Fmt("Dir.InheritBadge", BadgeText(root));
            }

            return _editingDirectoryId is { } id && ById(id) is { } directory
                ? BadgeText(directory)
                : Localizer.GetString("Dir.SaveFirstForAi");
        }
    }

    public bool EditorIsChild => _editorParentId is not null;

    private DiaryDirectory? EditorParent => ById(_editorParentId);

    /// <summary>Root the edited/created directory will belong to under the chosen parent.</summary>
    private DiaryDirectory? EditorRoot => EditorParent is { } parent
        ? RootOf(parent)
        : ById(_editingDirectoryId);

    private int EditorDepth => EditorParent is { } parent ? DepthOf(parent) + 1 : 1;

    public string EditorLevelText => Fmt("Dir.LevelN", EditorDepth);

    public string EditorParentName =>
        EditorParent?.Name ?? Localizer.GetString("Dir.TopLevelShort");

    public string EditorParentPathText
    {
        get
        {
            var parts = EditorParent is { } parent
                ? PathOf(parent).Select(d => d.Name).ToList()
                : [Localizer.GetString("Dir.TopLevelShort")];
            if (EditorName.Trim() is { Length: > 0 } name)
            {
                parts.Add(name);
            }

            var canAdd = 3 - EditorDepth;
            var tail = canAdd > 0
                ? Fmt("Dir.ParentCanAdd", canAdd)
                : Localizer.GetString("Dir.MaxDepthNote");
            return Fmt("Dir.ParentPath", string.Join("/", parts)) + " · " + tail;
        }
    }

    /// <summary>Kind is inherited for children and fixed for the life diary.</summary>
    public bool EditorKindLocked => EditorIsLifeDiary || EditorIsChild;

    public string EditorKindNoteText => EditorIsChild && EditorRoot is { } root
        ? Fmt("Dir.KindInheritedNote", root.Name, Localizer.GetString(
            root.Kind == DirectoryKind.Diary
                ? "Dir.KindDiaryShort"
                : "Dir.KindKnowledgeShort"))
        : Localizer.GetString("Dir.CountsAsDiaryDesc");

    public string EditorAiInheritedNoteText => EditorIsChild
        ? Localizer.GetString("Dir.AiInheritedNote")
        : string.Empty;

    public bool ShowEditorDelete =>
        _editingDirectoryId is not null && !EditorIsLifeDiary;

    public string EditorDeleteNoteText
    {
        get
        {
            if (EditorParent is { } parent)
            {
                return Fmt("Dir.DeleteNoteChild", parent.Name);
            }

            return _editingDirectoryId is { } id && ChildrenOf(id).Count > 0
                ? Localizer.GetString("Dir.DeleteNoteTop")
                : Localizer.GetString("Dir.DeleteNote");
        }
    }

    private DiaryDirectory? SelectedDirectory => _selectedDirectoryId is { } id
        ? _directoryData.FirstOrDefault(d => d.Id == id)
        : null;

    public string SelectedDirectoryCountText => SelectedDirectory is { } directory
        ? ChildrenOf(directory.Id).Count > 0
            ? Fmt("Dir.EntryCountWithChildren", Entries.Count, directory.EntryCount)
            : Fmt("Dir.EntryCount", directory.EntryCount)
        : Fmt("Dir.EntryCount", Entries.Count);

    /// <summary>Breadcrumb only below the top level; top level keeps the plain header.</summary>
    public bool ShowBreadcrumb => SelectedDirectory is { } d && DepthOf(d) > 1;

    public string SelectedLevelText => SelectedDirectory is { } d
        ? Fmt("Dir.LevelN", DepthOf(d))
        : string.Empty;

    /// <summary>
    /// Inheritance bar on a child directory's entries page. Always
    /// shown for children; amber when the root holds a grant, muted
    /// when AI is off, so the state is never a mystery.
    /// </summary>
    public bool ShowInheritBar => ShowBreadcrumb;

    public bool InheritBarHasGrant => SelectedDirectory is { } d
        && BadgeKindOf(RootOf(d)) != DirectoryBadgeKind.Off;

    public string InheritBarText => SelectedDirectory is { } d
        ? Fmt("Dir.InheritAi", RootOf(d).Name, BadgeText(RootOf(d)))
        : string.Empty;

    [RelayCommand]
    private async Task OpenInheritAiAsync()
    {
        if (SelectedDirectory is { } directory)
        {
            await OpenAiPermissionAsync(
                RootOf(directory).Id, returnToEditor: false)
                .ConfigureAwait(true);
        }
    }

    public Geometry SelectedDirectoryIconPath => SelectedDirectory is { } directory
        ? DirectoryVisuals.IconGeometry(DirectoryVisuals.ResolveIconKey(directory))
        : DirectoryVisuals.IconGeometry("folder");

    public IBrush SelectedDirectoryIconBrush => SelectedDirectory is { } directory
        ? DirectoryVisuals.IconBrush(DirectoryVisuals.ResolveColorKey(directory))
        : DirectoryVisuals.IconBrush("blue");

    public IBrush SelectedDirectoryTileBrush => SelectedDirectory is { } directory
        ? DirectoryVisuals.TileBrush(DirectoryVisuals.ResolveColorKey(directory))
        : DirectoryVisuals.TileBrush("blue");

    /// <summary>Weak centred hint while the directory has almost nothing in it.</summary>
    public bool ShowFewEntriesHint =>
        Entries.Count is >= 1 and <= 2 && ChildHints.Count == 0;

    public string FewEntriesHintText => string.Format(
        CultureInfo.CurrentCulture,
        Localizer.GetString("Dir.FewEntriesHint"), Entries.Count);

    private void NotifySelectedDirectory()
    {
        RebuildBreadcrumbAndHints();
        OnPropertyChanged(nameof(SelectedDirectoryCountText));
        OnPropertyChanged(nameof(ShowBreadcrumb));
        OnPropertyChanged(nameof(SelectedLevelText));
        OnPropertyChanged(nameof(ShowInheritBar));
        OnPropertyChanged(nameof(InheritBarHasGrant));
        OnPropertyChanged(nameof(InheritBarText));
        OnPropertyChanged(nameof(SelectedDirectoryIconPath));
        OnPropertyChanged(nameof(SelectedDirectoryIconBrush));
        OnPropertyChanged(nameof(SelectedDirectoryTileBrush));
        OnPropertyChanged(nameof(ShowFewEntriesHint));
        OnPropertyChanged(nameof(FewEntriesHintText));
        OnPropertyChanged(nameof(HasNoEntries));
        OnPropertyChanged(nameof(ShowEmptyEntriesHint));
        OnPropertyChanged(nameof(HasSelectedDirectory));
        OnPropertyChanged(nameof(SelectedIsLifeDiary));
        OnPropertyChanged(nameof(SelectedIsChild));
        OnPropertyChanged(nameof(SelectedDirectoryKindText));
        OnPropertyChanged(nameof(ShowNewChildOfSelected));
        OnPropertyChanged(nameof(CanNewChildOfSelected));
        OnPropertyChanged(nameof(ShowChildHints));
        OnPropertyChanged(nameof(DesktopPermissionSummaryText));
    }

    private DiaryDirectory? AiDirectory => _aiDirectoryId is { } id
        ? _directoryData.FirstOrDefault(d => d.Id == id)
        : null;

    public string AiDirectoryName => AiDirectory?.Name ?? string.Empty;

    public string AiDirectoryCountText => AiDirectory is { } directory
        ? string.Format(CultureInfo.CurrentCulture,
            Localizer.GetString("Dir.EntryCount"), directory.EntryCount)
        : string.Empty;

    public string AiDirectoryKindNote => AiDirectory is { Kind: DirectoryKind.Knowledge }
        ? Localizer.GetString("Dir.NotCounted")
        : string.Empty;

    public Geometry AiDirectoryIconPath => AiDirectory is { } directory
        ? DirectoryVisuals.IconGeometry(DirectoryVisuals.ResolveIconKey(directory))
        : DirectoryVisuals.IconGeometry("folder");

    public IBrush AiDirectoryIconBrush => AiDirectory is { } directory
        ? DirectoryVisuals.IconBrush(DirectoryVisuals.ResolveColorKey(directory))
        : DirectoryVisuals.IconBrush("blue");

    public IBrush AiDirectoryTileBrush => AiDirectory is { } directory
        ? DirectoryVisuals.TileBrush(DirectoryVisuals.ResolveColorKey(directory))
        : DirectoryVisuals.TileBrush("blue");

    /// <summary>Grant badge on the permission page header card (mockup).</summary>
    public string AiDirectoryBadgeText => AiDirectory is { } directory
        ? BadgeText(directory)
        : string.Empty;

    public DirectoryBadgeKind AiDirectoryBadgeKind => AiDirectory is { } directory
        ? BadgeKindOf(directory)
        : DirectoryBadgeKind.Off;

    public bool AiBadgeIsReadWrite =>
        AiDirectoryBadgeKind == DirectoryBadgeKind.ReadWrite;
    public bool AiBadgeIsRead => AiDirectoryBadgeKind == DirectoryBadgeKind.Read;
    public bool AiBadgeIsWriteOnly =>
        AiDirectoryBadgeKind == DirectoryBadgeKind.WriteOnly;
    public bool AiBadgeIsWarning =>
        AiDirectoryBadgeKind == DirectoryBadgeKind.Warning;

    /// <summary>时光AI grant level on the open directory (glossary highlight).</summary>
    public AiPermissionLevel BuiltinLevelForAiDirectory => _aiDirectoryId is { } id
        ? _permissionData
            .FirstOrDefault(p => p.ClientId == BuiltinAiClient.Id
                                 && p.DirectoryId == id)
            ?.Level ?? AiPermissionLevel.Off
        : AiPermissionLevel.Off;

    public bool BuiltinIsOff => BuiltinLevelForAiDirectory == AiPermissionLevel.Off;
    public bool BuiltinIsRead => BuiltinLevelForAiDirectory == AiPermissionLevel.Read;
    public bool BuiltinIsReadWrite =>
        BuiltinLevelForAiDirectory == AiPermissionLevel.ReadWrite;
    public bool BuiltinIsWriteOnly =>
        BuiltinLevelForAiDirectory == AiPermissionLevel.WriteOnly;

    /// <summary>
    /// Amber disclosure on the permission page: whole granted
    /// entries go to the user's own provider, ungranted stay at
    /// snippets, vault never enters, grants are local-only.
    /// </summary>
    public string AiDisclosureText => string.Format(
        CultureInfo.CurrentCulture,
        Localizer.GetString("AiAccess.DisclosureBuiltin"),
        _builtinProviderName.Length > 0
            ? _builtinProviderName
            : Localizer.GetString("AiAccess.ProviderGeneric"));

    private void RefreshEditorOptions()
    {
        EditorIconOptions.Clear();
        foreach (var icon in DirectoryVisuals.Icons)
        {
            EditorIconOptions.Add(new DirectoryIconOptionViewModel(
                icon, icon.Key == EditorIcon, key => EditorIcon = key));
        }

        EditorColorOptions.Clear();
        foreach (var color in DirectoryVisuals.Colors)
        {
            EditorColorOptions.Add(new DirectoryColorOptionViewModel(
                color, color.Key == EditorColor, key => EditorColor = key));
        }
    }

    public bool HasNoClients => _clientData.All(c => BuiltinAiClient.IsBuiltin(c));

    public bool HasOnlyLifeDiary => _directoryData.Count <= 1;

    public bool HasNoEntries => Entries.Count == 0;

    public bool HasNoAudit => Audit.Count == 0;

    public bool HasConfigSnippet => ConfigSnippet.Length > 0;

    /// <summary>Test seam: point at a fake bridge file (or a
    /// missing path) instead of beside the app.</summary>
    public string? BridgePathOverride { get; set; }

    private string BridgePath => BridgePathOverride ?? Path.Combine(
        AppContext.BaseDirectory,
        OperatingSystem.IsWindows() ? "shiguang-mcp.exe" : "shiguang-mcp");

    /// <summary>Bridge executable missing beside the app: pairing
    /// cannot work until it is restored (snippet still shown).</summary>
    public bool IsBridgeMissing => ShowPairing && !File.Exists(BridgePath);

    private List<AiClientRecord> ExternalClients => _clientData
        .Where(c => !BuiltinAiClient.IsBuiltin(c)).ToList();

    private List<AiClientRecord> UsableExternalClients => ExternalClients
        .Where(c => c.IsUsable(DateTimeOffset.UtcNow)).ToList();

    /// <summary>One-line pairing status (desktop settings card):
    /// bridge missing / master off / unpaired / expiring soon /
    /// paired with last-used. Never claims a live connection —
    /// the bridge is spawned by the client, not held by us.</summary>
    public string PairingStatusText
    {
        get
        {
            if (IsBridgeMissing)
            {
                return Localizer.GetString("AiAccess.StatusBridgeMissing");
            }
            if (!MasterEnabled)
            {
                return Localizer.GetString("AiAccess.StatusMasterOff");
            }
            var usable = UsableExternalClients;
            if (usable.Count == 0)
            {
                return Localizer.GetString("AiAccess.StatusUnpaired");
            }
            var expiring = usable
                .Where(c => c.ExpiresAt is { } e
                    && e <= DateTimeOffset.UtcNow.AddDays(14))
                .OrderBy(c => c.ExpiresAt).FirstOrDefault();
            if (expiring is not null)
            {
                return string.Format(CultureInfo.CurrentCulture,
                    Localizer.GetString("AiAccess.StatusExpiring"),
                    expiring.DisplayName,
                    expiring.ExpiresAt!.Value.ToLocalTime()
                        .ToString("yyyy-MM-dd", CultureInfo.CurrentCulture));
            }
            var lastUsed = usable.Where(c => c.LastUsedAt is not null)
                .OrderByDescending(c => c.LastUsedAt).FirstOrDefault();
            return lastUsed is null
                ? string.Format(CultureInfo.CurrentCulture,
                    Localizer.GetString("AiAccess.StatusPaired"), usable.Count)
                : string.Format(CultureInfo.CurrentCulture,
                    Localizer.GetString("AiAccess.StatusPairedUsed"),
                    usable.Count, lastUsed.DisplayName,
                    lastUsed.LastUsedAt!.Value.ToLocalTime()
                        .ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture));
        }
    }

    public string SelectedClientName => _clientData
        .FirstOrDefault(c => c.Id == _selectedClientId)?.DisplayName
        ?? string.Empty;

    public string SnippetTitleText => SelectedClientName.Length == 0
        ? string.Empty
        : string.Format(CultureInfo.CurrentCulture,
            Localizer.GetString("AiAccess.SnippetFor"), SelectedClientName);

    public bool IsMoveOpen => _moveMode != MovePickerMode.None;

    /// <summary>
    /// Desktop overlay cards (menu / move / editor / confirm). The
    /// overlay host binds IsVisible to this so a closed overlay
    /// never sits over the diary page eating clicks.
    /// </summary>
    public bool HasDesktopOverlayOpen =>
        IsMenuOpen || IsMoveOpen || IsEditorOpen || IsConfirmOpen;

    partial void OnIsMenuOpenChanged(bool value) =>
        OnPropertyChanged(nameof(HasDesktopOverlayOpen));

    partial void OnIsConfirmOpenChanged(bool value) =>
        OnPropertyChanged(nameof(HasDesktopOverlayOpen));

    public string MoveTitle => Localizer.GetString(_moveMode switch
    {
        MovePickerMode.Directory => "Dir.MoveDirectoryTitle",
        MovePickerMode.Parent => "Dir.SelectParent",
        _ => "Dir.MoveEntry",
    });

    public string MoveSubtitle => _moveMode switch
    {
        MovePickerMode.Entry => Fmt("Dir.MoveEntrySubtitle", _moveEntryTitle),
        MovePickerMode.Directory => ById(_moveDirectoryId) is { } d
            ? Fmt("Dir.MoveDirectorySubtitle", d.Name)
            : string.Empty,
        _ => string.Empty,
    };

    public bool ShowMoveSubtitle => MoveSubtitle.Length > 0;

    public bool ShowMoveRule => _moveMode is MovePickerMode.Entry or MovePickerMode.Directory;

    public bool CanConfirmMove => _moveHasSelection;

    public string MoveConfirmText
    {
        get
        {
            if (_moveMode == MovePickerMode.Parent)
            {
                return Localizer.GetString("Common.Confirm");
            }

            var targetName = _moveHasSelection
                ? ById(_moveSelectedId)?.Name
                    ?? Localizer.GetString("Dir.TopLevelShort")
                : null;
            return targetName is null
                ? Localizer.GetString("Dir.Move")
                : Fmt("Dir.MoveConfirmTo", targetName);
        }
    }

    private void NotifyMove()
    {
        OnPropertyChanged(nameof(IsMoveOpen));
        OnPropertyChanged(nameof(HasDesktopOverlayOpen));
        OnPropertyChanged(nameof(MoveTitle));
        OnPropertyChanged(nameof(MoveSubtitle));
        OnPropertyChanged(nameof(ShowMoveSubtitle));
        OnPropertyChanged(nameof(ShowMoveRule));
        OnPropertyChanged(nameof(CanConfirmMove));
        OnPropertyChanged(nameof(MoveConfirmText));
    }

    // ---- Row menu (⋯ on a tree row) ----

    private DiaryDirectory? MenuDirectory => ById(_menuDirectoryId);

    public string MenuTitle => MenuDirectory?.Name ?? string.Empty;

    public bool MenuShowNewChild => MenuDirectory is { IsLifeDiary: false };

    public bool MenuCanNewChild =>
        MenuDirectory is { } d && !d.IsLifeDiary && DepthOf(d) < 3;

    public bool MenuShowMaxDepthNote =>
        MenuDirectory is { } d && !d.IsLifeDiary && DepthOf(d) >= 3;

    public bool MenuShowDelete => MenuDirectory is { IsLifeDiary: false };

    /// <summary>Desktop ⋯ menu: the life diary cannot be renamed/moved/deleted.</summary>
    public bool MenuShowRename => MenuDirectory is { IsLifeDiary: false };

    private void NotifyMenu()
    {
        OnPropertyChanged(nameof(MenuTitle));
        OnPropertyChanged(nameof(MenuShowNewChild));
        OnPropertyChanged(nameof(MenuCanNewChild));
        OnPropertyChanged(nameof(MenuShowMaxDepthNote));
        OnPropertyChanged(nameof(MenuShowDelete));
        OnPropertyChanged(nameof(MenuShowRename));
    }

    public string AiInheritedNoteText =>
        ById(_aiInheritedFromId) is { } child && AiDirectory is { } root
            ? Fmt("Dir.AiInheritedFrom", child.Name, root.Name)
            : string.Empty;

    public bool ShowAiInheritedNote => AiInheritedNoteText.Length > 0;

    public string PermissionsTitle => _selectedClientId is { } id
        && _clientData.FirstOrDefault(c => c.Id == id) is { } client
            ? string.Format(CultureInfo.CurrentCulture,
                Localizer.GetString("AiAccess.PermissionsFor"), client.DisplayName)
            : Localizer.GetString("AiAccess.SelectClient");

    /// <summary>Selected directory is the life diary (detail hides edit/delete/move).</summary>
    public bool SelectedIsLifeDiary => SelectedDirectory is { IsLifeDiary: true };

    /// <summary>Full directory path (「文档 / STM32」) for the editor header; empty when unknown/locked.</summary>
    public string DirectoryPathFor(Guid directoryId) =>
        ById(directoryId) is { } directory
            ? string.Join(" / ", PathOf(directory).Select(d => d.Name))
            : string.Empty;

    /// <summary>
    /// Badge for a knowledge entry mixed into desktop lists: its
    /// directory name. Diary-kind (and unknown) directories get no
    /// badge — the mixed list only needs knowledge marked.
    /// </summary>
    public string? KnowledgeBadgeFor(Guid directoryId) =>
        ById(directoryId) is { } directory
        && RootOf(directory).Kind == DirectoryKind.Knowledge
            ? directory.Name
            : null;

    /// <summary>Desktop detail → directory list (breadcrumb root / 目录 tab re-tap).</summary>
    public void BackToDirectoryList()
    {
        IsEntriesOpen = false;
        _selectedDirectoryId = null;
        _selectedEntryId = null;
        SelectedDirectoryName = string.Empty;
        Entries.Clear();
        _aiDirectoryId = null;
        _aiInheritedFromId = null;
        CloseMovePicker();
        IsMenuOpen = false;
        _menuDirectoryId = null;
        RebuildRows();
        NotifySelectedDirectory();
    }

    /// <summary>Display name of a paired client (for source badges in other lists).</summary>
    public string? ClientDisplayName(Guid clientId) =>
        _clientData.FirstOrDefault(c => c.Id == clientId)?.DisplayName;

    /// <summary>Raised when the user taps an entry; the shell opens the editor.</summary>
    public event EventHandler<Guid>? EntryOpenRequested;

    /// <summary>Raised for "new entry in this directory"; the shell creates + opens it.</summary>
    public event EventHandler<Guid>? CreateEntryRequested;

    /// <summary>
    /// Unlock reload: the only path that repopulates after
    /// ClearForLock. Plain LoadAsync while cleared is a no-op, so
    /// opening settings AI while locked cannot bring directory
    /// names back into memory.
    /// </summary>
    public async Task UnlockReloadAsync(CancellationToken cancellationToken = default)
    {
        IsClearedForLock = false;
        await LoadAsync(cancellationToken).ConfigureAwait(true);
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (IsClearedForLock)
        {
            return;
        }

        await RefreshBuiltinStateAsync(cancellationToken).ConfigureAwait(true);
        MasterEnabled = await _aiStore.GetMasterEnabledAsync(cancellationToken).ConfigureAwait(true);
        _directoryData = await _directories.ListAsync(cancellationToken).ConfigureAwait(true);
        _clientData = await _aiStore.ListClientsAsync(cancellationToken).ConfigureAwait(true);
        _permissionData = await _aiStore.ListAllPermissionsAsync(cancellationToken).ConfigureAwait(true);

        if (_selectedClientId is null || _clientData.All(c => c.Id != _selectedClientId))
        {
            _selectedClientId = _clientData.FirstOrDefault(c => c.RevokedAt is null)?.Id
                ?? _clientData.FirstOrDefault()?.Id;
        }

        if (_selectedDirectoryId is { } selectedId
            && _directoryData.All(d => d.Id != selectedId))
        {
            _selectedDirectoryId = null;
            SelectedDirectoryName = string.Empty;
            IsEntriesOpen = false;
            Entries.Clear();
        }

        if (DesktopActive)
        {
            SyncPermissionCardToSelected();
        }

        RebuildRows();
        await LoadAuditAsync(cancellationToken).ConfigureAwait(true);
        if (_selectedDirectoryId is { } selected && IsEntriesOpen)
        {
            await LoadEntriesAsync(selected, cancellationToken).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Point the directory-centred grant rows (ClientGrants) at the
    /// selected directory's root — the desktop detail permission
    /// card edits the same rows the mobile AI-permission page does,
    /// without opening that page. Children inherit: the target is
    /// always the root.
    /// </summary>
    private void SyncPermissionCardToSelected()
    {
        if (SelectedDirectory is { } directory)
        {
            var root = RootOf(directory);
            _aiDirectoryId = root.Id;
            _aiInheritedFromId = root.Id != directory.Id ? directory.Id : null;
        }
        else
        {
            _aiDirectoryId = null;
            _aiInheritedFromId = null;
        }
    }

    /// <summary>
    /// The built-in 时光AI client always exists as a grant target;
    /// whether it can actually run depends on a configured model
    /// channel. No key = card shows 未配置模型 and its segmented
    /// control is disabled (no fake switch).
    /// </summary>
    private async Task RefreshBuiltinStateAsync(CancellationToken cancellationToken)
    {
        _builtinConfigured = false;
        _builtinProviderName = string.Empty;
        _builtinModelName = string.Empty;
        if (_aiCustody is not null)
        {
            var stored = await _aiCustody.TryRetrieveAsync(cancellationToken)
                .ConfigureAwait(true);
            if (stored.Outcome == AiCredentialRetrieveOutcome.Retrieved
                && stored.Credentials is { } credentials)
            {
                _builtinConfigured = true;
                _builtinProviderName = credentials.ProviderDisplayName;
                _builtinModelName = credentials.Model;
            }
        }

        await BuiltinAiClient.EnsureAsync(
            _aiStore,
            _builtinProviderName.Length > 0 ? _builtinProviderName : null,
            cancellationToken).ConfigureAwait(true);
    }

    /// <summary>
    /// Re-reads the built-in AI channel configuration without a
    /// full directory reload. The channel is configured on a
    /// different page (AI通道), so returning to the directory /
    /// AI-permission page must not keep showing the stale
    /// 未配置 state captured by the last LoadAsync. Page state
    /// (open permission/editor page) is preserved across the
    /// row rebuild.
    /// </summary>
    public async Task RefreshBuiltinConfigurationAsync(
        CancellationToken cancellationToken = default)
    {
        if (IsClearedForLock)
        {
            return;
        }

        await RefreshBuiltinStateAsync(cancellationToken).ConfigureAwait(true);
        _clientData = await _aiStore.ListClientsAsync(cancellationToken)
            .ConfigureAwait(true);
        var aiDirectoryId = _aiDirectoryId;
        var aiInheritedFromId = _aiInheritedFromId;
        var aiReturnToEditor = _aiReturnToEditor;
        var isAiPermissionOpen = IsAiPermissionOpen;
        var isAuditOpen = IsAuditOpen;
        var editorName = EditorName;
        var editorPurpose = EditorPurpose;
        var editorError = EditorErrorText;
        var editorParentId = _editorParentId;
        RebuildRows();
        _aiDirectoryId = aiDirectoryId;
        _aiInheritedFromId = aiInheritedFromId;
        _aiReturnToEditor = aiReturnToEditor;
        EditorName = editorName;
        EditorPurpose = editorPurpose;
        EditorErrorText = editorError;
        _editorParentId = editorParentId;
        if (isAiPermissionOpen)
        {
            // RebuildRows ran with the permission target cleared by
            // NotifySelectedDirectory, so ClientGrants is empty;
            // rebuild once more now that the target is restored.
            RebuildRows();
            _aiDirectoryId = aiDirectoryId;
            _aiInheritedFromId = aiInheritedFromId;
            _aiReturnToEditor = aiReturnToEditor;
            EditorName = editorName;
            EditorPurpose = editorPurpose;
            EditorErrorText = editorError;
            _editorParentId = editorParentId;
            IsAiPermissionOpen = true;
            IsAuditOpen = isAuditOpen;
        }
    }

    private void RebuildRows()
    {
        // New top-level directories start expanded (level 2 visible);
        // expansion choices survive reloads, dead ids are pruned.
        var liveIds = _directoryData.Select(d => d.Id).ToHashSet();
        _expandedIds.IntersectWith(liveIds);
        _knownDirectoryIds.IntersectWith(liveIds);
        foreach (var directory in _directoryData)
        {
            if (_knownDirectoryIds.Add(directory.Id)
                && EffectiveParentId(directory) is null)
            {
                _expandedIds.Add(directory.Id);
            }
        }

        if (_aiDirectoryId is { } aiId
            && _directoryData.All(d => d.Id != aiId))
        {
            _aiDirectoryId = null;
            _aiInheritedFromId = null;
        }

        Directories.Clear();
        VisibleDirectories.Clear();
        DesktopDiaryDirectories.Clear();
        DesktopKnowledgeDirectories.Clear();
        LifeDiaryRow = null;
        void Visit(Guid? parentId, int depth, bool parentVisible)
        {
            foreach (var directory in ChildrenOf(parentId))
            {
                var hasChildren = ChildrenOf(directory.Id).Count > 0;
                var isTop = depth == 1;
                var row = new DirectoryRowViewModel(
                    directory,
                    // Badges live on the top level only; a child row
                    // carries just the neutral 继承 chip.
                    isTop ? BadgeText(directory)
                        : Localizer.GetString("Dir.InheritedShort"),
                    isTop ? BadgeKindOf(directory) : DirectoryBadgeKind.None,
                    isTop && hasChildren
                        ? Fmt("Dir.CountWithChildren", directory.EntryCount)
                        : Fmt("Dir.EntryCount", directory.EntryCount),
                    depth,
                    hasChildren,
                    _expandedIds.Contains(directory.Id),
                    Localizer,
                    onSelect: row => _ = SelectDirectoryAsync(row.Id),
                    onEdit: row => OpenEditor(row.Id),
                    onToggle: row => ToggleExpanded(row.Id),
                    onMenu: row => OpenMenu(row.Id),
                    desktopBadgeText: isTop
                        ? DesktopBadgeText(directory)
                        : Localizer.GetString("Dir.InheritedShort"))
                {
                    IsSelected = directory.Id == _selectedDirectoryId,
                };
                Directories.Add(row);
                if (parentVisible)
                {
                    VisibleDirectories.Add(row);
                }

                Visit(directory.Id, depth + 1,
                    parentVisible && _expandedIds.Contains(directory.Id));
            }
        }

        Visit(null, 1, parentVisible: true);

        // Desktop groups project the same visible rows: life diary
        // pinned, diary-kind next, knowledge last. Children stay
        // under their root's group (kind is inherited).
        LifeDiaryRow = VisibleDirectories.FirstOrDefault(r => r.IsLifeDiary);
        DesktopDiaryDirectories.Clear();
        DesktopKnowledgeDirectories.Clear();
        foreach (var row in VisibleDirectories)
        {
            if (row.IsLifeDiary)
            {
                continue;
            }

            (row.Kind == DirectoryKind.Diary
                ? DesktopDiaryDirectories
                : DesktopKnowledgeDirectories).Add(row);
        }

        OnPropertyChanged(nameof(HasDesktopDiaryDirectories));
        OnPropertyChanged(nameof(HasDesktopKnowledgeDirectories));

        Clients.Clear();
        foreach (var client in _clientData)
        {
            Clients.Add(new AiClientRowViewModel(
                client,
                client.Id == _selectedClientId,
                Localizer,
                builtinDetail: BuiltinAiClient.IsBuiltin(client)
                    ? BuiltinDetailText()
                    : null,
                onSelect: row =>
                {
                    _selectedClientId = row.Id;
                    RebuildRows();
                },
                onRevoke: row => AskConfirm(
                    string.Format(CultureInfo.CurrentCulture,
                        Localizer.GetString("AiAccess.RevokeConfirm"), row.Name),
                    () => RevokeClientAsync(row.Id),
                    titleKey: "AiAccess.Revoke"),
                onRegenerate: row => AskConfirm(
                    string.Format(CultureInfo.CurrentCulture,
                        Localizer.GetString("AiAccess.RegenerateConfirm"), row.Name),
                    () => RegenerateClientAsync(row.Id),
                    titleKey: "AiAccess.Regenerate")));
        }

        Permissions.Clear();
        if (_selectedClientId is { } clientId)
        {
            // Grants exist on top-level directories only; children
            // inherit and never appear as settable rows.
            foreach (var directory in _directoryData
                .Where(d => EffectiveParentId(d) is null))
            {
                var level = _permissionData
                    .FirstOrDefault(p => p.ClientId == clientId && p.DirectoryId == directory.Id)
                    ?.Level ?? AiPermissionLevel.Off;
                Permissions.Add(new AiPermissionRowViewModel(
                    directory, level, Localizer,
                    (row, newLevel) => _ = SetPermissionAsync(row.DirectoryId, clientId, newLevel)));
            }
        }

        ClientGrants.Clear();
        if (_aiDirectoryId is { } aiDirectoryId)
        {
            foreach (var client in _clientData
                         .OrderByDescending(c => BuiltinAiClient.IsBuiltin(c)))
            {
                var level = _permissionData
                    .FirstOrDefault(p => p.ClientId == client.Id && p.DirectoryId == aiDirectoryId)
                    ?.Level ?? AiPermissionLevel.Off;
                ClientGrants.Add(new AiClientGrantRowViewModel(
                    client, level, Localizer,
                    (row, newLevel) => _ = SetPermissionAsync(aiDirectoryId, row.ClientId, newLevel),
                    builtinConfigured: _builtinConfigured,
                    builtinDetail: BuiltinDetailText()));
            }
        }

        RefreshConfigSnippet();
        OnPropertyChanged(nameof(HasNoClients));
        OnPropertyChanged(nameof(PairingStatusText));
        OnPropertyChanged(nameof(IsBridgeMissing));
        OnPropertyChanged(nameof(SelectedClientName));
        OnPropertyChanged(nameof(SnippetTitleText));
        OnPropertyChanged(nameof(DesktopPermissionSummaryText));
        OnPropertyChanged(nameof(HasOnlyLifeDiary));
        OnPropertyChanged(nameof(PermissionsTitle));
        OnPropertyChanged(nameof(IsMoveOpen));
        OnPropertyChanged(nameof(HasDesktopOverlayOpen));
        OnPropertyChanged(nameof(AiDirectoryName));
        OnPropertyChanged(nameof(AiDirectoryCountText));
        OnPropertyChanged(nameof(AiDirectoryKindNote));
        OnPropertyChanged(nameof(AiDirectoryIconPath));
        OnPropertyChanged(nameof(AiDirectoryIconBrush));
        OnPropertyChanged(nameof(AiDirectoryTileBrush));
        OnPropertyChanged(nameof(AiInheritedNoteText));
        OnPropertyChanged(nameof(AiDirectoryBadgeText));
        OnPropertyChanged(nameof(AiDirectoryBadgeKind));
        OnPropertyChanged(nameof(AiBadgeIsReadWrite));
        OnPropertyChanged(nameof(AiBadgeIsRead));
        OnPropertyChanged(nameof(AiBadgeIsWriteOnly));
        OnPropertyChanged(nameof(AiBadgeIsWarning));
        OnPropertyChanged(nameof(AiDisclosureText));
        OnPropertyChanged(nameof(BuiltinIsOff));
        OnPropertyChanged(nameof(BuiltinIsRead));
        OnPropertyChanged(nameof(BuiltinIsReadWrite));
        OnPropertyChanged(nameof(BuiltinIsWriteOnly));
        OnPropertyChanged(nameof(ShowAiInheritedNote));
        NotifySelectedDirectory();
        NotifyEditorDerived();
        NotifyMenu();
    }

    private void ToggleExpanded(Guid directoryId)
    {
        if (!_expandedIds.Remove(directoryId))
        {
            _expandedIds.Add(directoryId);
        }

        RebuildRows();
    }

    private void RebuildBreadcrumbAndHints()
    {
        BreadcrumbItems.Clear();
        ChildHints.Clear();
        if (SelectedDirectory is not { } selected)
        {
            return;
        }

        {
            // Items are always built (the desktop detail shows the
            // path at every depth); the mobile entries page gates
            // visibility on ShowBreadcrumb (depth > 1) as before.
            BreadcrumbItems.Add(new BreadcrumbItemViewModel(
                Localizer.GetString("Dir.BreadcrumbRoot"), isCurrent: false,
                () =>
                {
                    if (DesktopActive)
                    {
                        DirectoryListRequested?.Invoke(this, EventArgs.Empty);
                    }
                    else
                    {
                        BackToDirectories();
                    }
                }));
            foreach (var ancestor in PathOf(selected))
            {
                var id = ancestor.Id;
                BreadcrumbItems.Add(new BreadcrumbItemViewModel(
                    ancestor.Name,
                    isCurrent: id == selected.Id,
                    () =>
                    {
                        if (id != selected.Id)
                        {
                            _ = SelectDirectoryAsync(id);
                        }
                    }));
            }
        }

        foreach (var child in ChildrenOf(selected.Id))
        {
            var id = child.Id;
            ChildHints.Add(new ChildDirectoryHintViewModel(
                Fmt("Dir.ChildHint", child.Name, child.EntryCount),
                Localizer.GetString("Dir.ChildHintSub"),
                () => _ = SelectDirectoryAsync(id)));
        }
    }

    // ---- Tree helpers (core returns normalised parents; guards
    // here only keep a stale local snapshot from looping) ----

    private string Fmt(string key, params object[] args) => string.Format(
        CultureInfo.CurrentCulture, Localizer.GetString(key), args);

    private DiaryDirectory? ById(Guid? id) => id is { } value
        ? _directoryData.FirstOrDefault(d => d.Id == value)
        : null;

    private Guid? EffectiveParentId(DiaryDirectory directory) =>
        directory.ParentId is { } parentId
        && parentId != directory.Id
        && _directoryData.Any(d => d.Id == parentId)
            ? parentId
            : null;

    private List<DiaryDirectory> ChildrenOf(Guid? parentId) => _directoryData
        .Where(d => EffectiveParentId(d) == parentId)
        .ToList();

    private List<DiaryDirectory> PathOf(DiaryDirectory directory)
    {
        var path = new List<DiaryDirectory>();
        var seen = new HashSet<Guid>();
        for (var current = directory;
             current is not null && seen.Add(current.Id);
             current = ById(EffectiveParentId(current)))
        {
            path.Add(current);
        }

        path.Reverse();
        return path;
    }

    private int DepthOf(DiaryDirectory directory) => PathOf(directory).Count;

    private DiaryDirectory RootOf(DiaryDirectory directory) => PathOf(directory)[0];

    private HashSet<Guid> SubtreeIds(Guid rootId)
    {
        var ids = new HashSet<Guid>();
        void Walk(Guid id)
        {
            if (!ids.Add(id))
            {
                return;
            }

            foreach (var child in ChildrenOf(id))
            {
                Walk(child.Id);
            }
        }

        Walk(rootId);
        return ids;
    }

    private int SubtreeHeight(Guid rootId)
    {
        var children = ChildrenOf(rootId);
        return children.Count == 0
            ? 1
            : 1 + children.Max(c => SubtreeHeight(c.Id));
    }

    private void ExpandAncestorsOf(Guid? directoryId)
    {
        if (ById(directoryId) is { } directory)
        {
            foreach (var ancestor in PathOf(directory))
            {
                _expandedIds.Add(ancestor.Id);
            }
        }
    }

    private string BuiltinDetailText() => _builtinConfigured
        ? string.Format(CultureInfo.CurrentCulture,
            Localizer.GetString("AiAccess.BuiltinConfigured"),
            _builtinProviderName, _builtinModelName)
        : Localizer.GetString("AiAccess.BuiltinNotConfigured");

    private DirectoryBadgeKind BadgeKindOf(DiaryDirectory directory) =>
        DirectoryVisuals.BadgeKind(
            directory,
            _permissionData
                .Where(p => p.DirectoryId == directory.Id)
                .Where(p => _clientData.Any(c => c.Id == p.ClientId && c.RevokedAt is null))
                .Select(p => p.Level));

    private string BadgeText(DiaryDirectory directory)
    {
        var grants = _permissionData
            .Where(p => p.DirectoryId == directory.Id && p.Level != AiPermissionLevel.Off)
            .Select(p => (Client: _clientData.FirstOrDefault(c => c.Id == p.ClientId), p.Level))
            .Where(g => g.Client is not null && g.Client.RevokedAt is null)
            .ToList();
        if (grants.Count == 0)
        {
            return Localizer.GetString("Dir.AiOff");
        }

        var text = string.Join(" · ", grants.Select(g => string.Format(
            CultureInfo.CurrentCulture, Localizer.GetString("Dir.AiBadge"),
            g.Client!.DisplayName, LevelText(g.Level))));
        return HasWarningGrant(directory)
            ? string.Format(CultureInfo.CurrentCulture,
                Localizer.GetString("Dir.AiWarning"), text)
            : text;
    }

    /// <summary>
    /// Desktop list badge: several grants collapse to
    /// 「2个AI·读写」 (count + highest level) so the badge never
    /// clips in the 320px list column; the detail permission card
    /// shows each accessor's exact level. Mobile keeps the
    /// per-client <see cref="BadgeText"/>.
    /// </summary>
    private string DesktopBadgeText(DiaryDirectory directory)
    {
        var grants = _permissionData
            .Where(p => p.DirectoryId == directory.Id && p.Level != AiPermissionLevel.Off)
            .Where(p => _clientData.Any(c => c.Id == p.ClientId && c.RevokedAt is null))
            .ToList();
        if (grants.Count <= 1)
        {
            return BadgeText(directory);
        }

        var highest = grants.Any(g => g.Level == AiPermissionLevel.ReadWrite)
            ? AiPermissionLevel.ReadWrite
            : grants.Any(g => g.Level == AiPermissionLevel.Read)
                ? AiPermissionLevel.Read
                : AiPermissionLevel.WriteOnly;
        var text = Fmt("Dir.AiBadgeMulti", grants.Count, LevelText(highest));
        return HasWarningGrant(directory)
            ? string.Format(CultureInfo.CurrentCulture,
                Localizer.GetString("Dir.AiWarning"), text)
            : text;
    }

    private bool HasWarningGrant(DiaryDirectory directory) =>
        directory.Kind == DirectoryKind.Diary
        && _permissionData.Any(p => p.DirectoryId == directory.Id && p.Level.CanRead()
            && _clientData.Any(c => c.Id == p.ClientId && c.RevokedAt is null));

    private string LevelText(AiPermissionLevel level) => Localizer.GetString(level switch
    {
        AiPermissionLevel.Read => "Dir.Level.Read",
        AiPermissionLevel.ReadWrite => "Dir.Level.ReadWrite",
        AiPermissionLevel.WriteOnly => "Dir.Level.WriteOnly",
        _ => "Dir.Level.Off",
    });

    // ---- Directory entries ----

    public async Task SelectDirectoryAsync(Guid directoryId)
    {
        _selectedDirectoryId = directoryId;
        IsDesktopPermissionExpanded = false;
        SelectedDirectoryName = _directoryData.FirstOrDefault(d => d.Id == directoryId)?.Name
            ?? string.Empty;
        IsEntriesOpen = true;
        ExpandAncestorsOf(directoryId);
        SyncPermissionCardToSelected();
        RebuildRows();
        NotifySelectedDirectory();
        await LoadEntriesAsync(directoryId).ConfigureAwait(true);
    }

    private async Task LoadEntriesAsync(Guid directoryId, CancellationToken cancellationToken = default)
    {
        // Rows render title/date/badge only — metadata, no body decryption.
        var entries = await _directories.ListEntryMetadataAsync(directoryId, cancellationToken)
            .ConfigureAwait(true);
        Entries.Clear();
        foreach (var entry in entries)
        {
            var row = new DirectoryEntryRowViewModel(
                entry, SourceBadgeText(entry), Localizer,
                onOpen: r => EntryOpenRequested?.Invoke(this, r.EntryId),
                onMove: r => OpenMoveEntry(r.EntryId, r.Title),
                directoryName: ById(entry.DirectoryId)?.Name ?? string.Empty)
            {
                IsSelected = entry.Id == _selectedEntryId,
            };
            if (_summaryCache.TryGetValue(entry.Id, out var cached))
            {
                row.ApplySummary(cached);
            }

            Entries.Add(row);
        }

        NotifySelectedDirectory();
        _ = HydrateSummariesAsync(directoryId, Entries.Take(12).ToList());
    }

    /// <summary>
    /// Summary hydration for the first screen of entry cards: each
    /// body is read + decrypted individually (never the whole
    /// directory), stopping as soon as the page is left or locked.
    /// </summary>
    private async Task HydrateSummariesAsync(
        Guid directoryId, IReadOnlyList<DirectoryEntryRowViewModel> rows)
    {
        foreach (var row in rows)
        {
            if (IsClearedForLock || !IsEntriesOpen
                || _selectedDirectoryId != directoryId
                || !Entries.Contains(row))
            {
                return;
            }

            try
            {
                var entry = await _directories.GetEntryAsync(row.EntryId)
                    .ConfigureAwait(true);
                if (entry is not null && Entries.Contains(row)
                    && !IsClearedForLock)
                {
                    var summary = MobileEntryCardViewModel.SnippetFor(entry);
                    _summaryCache[row.EntryId] = summary;
                    row.ApplySummary(summary);
                }
            }
            catch (Exception ex)
            {
                CrashLog.WriteCrash("DirectoriesViewModel.HydrateSummaries", ex);
                return;
            }
        }
    }

    private string SourceBadgeText(DiaryEntry entry)
    {
        if (!EntrySources.TryGetAiClientId(entry.Source, out var clientId))
        {
            return string.Empty;
        }

        var name = _clientData.FirstOrDefault(c => c.Id == clientId)?.DisplayName;
        return name is null
            ? Localizer.GetString("Dir.SourceAiUnknown")
            : string.Format(CultureInfo.CurrentCulture,
                Localizer.GetString("Dir.SourceAi"), name);
    }

    [RelayCommand]
    private void BackToDirectories()
    {
        IsEntriesOpen = false;
        CloseMovePicker();
        IsMenuOpen = false;
        _menuDirectoryId = null;
    }

    /// <summary>
    /// Lock cleanup: directory names, entry titles/summaries, audit
    /// text, editor drafts, search text and pairing snippets all
    /// leave memory — the login page / locked settings page never
    /// cover plaintext. LoadAsync stays a no-op until
    /// UnlockReloadAsync (unlock path) repopulates.
    /// </summary>
    public void ClearForLock()
    {
        IsClearedForLock = true;
        _directoryData = [];
        _clientData = [];
        _permissionData = [];
        _summaryCache.Clear();
        _expandedIds.Clear();
        _knownDirectoryIds.Clear();
        Directories.Clear();
        VisibleDirectories.Clear();
        DesktopDiaryDirectories.Clear();
        DesktopKnowledgeDirectories.Clear();
        LifeDiaryRow = null;
        MoveTargets.Clear();
        BreadcrumbItems.Clear();
        ChildHints.Clear();
        Entries.Clear();
        Clients.Clear();
        Permissions.Clear();
        Audit.Clear();
        ClearDesktopAuditForLock();
        ClientGrants.Clear();
        EditorIconOptions.Clear();
        EditorColorOptions.Clear();
        _selectedDirectoryId = null;
        _selectedClientId = null;
        _selectedEntryId = null;
        _editingDirectoryId = null;
        _moveEntryId = null;
        _aiDirectoryId = null;
        _aiInheritedFromId = null;
        _menuDirectoryId = null;
        _editorParentId = null;
        _confirmAction = null;
        _builtinConfigured = false;
        _builtinProviderName = string.Empty;
        _builtinModelName = string.Empty;
        MasterEnabled = false;
        SelectedDirectoryName = string.Empty;
        EditorName = string.Empty;
        EditorPurpose = string.Empty;
        EditorErrorText = string.Empty;
        MoveErrorText = string.Empty;
        CustomClientName = string.Empty;
        ConfigSnippet = string.Empty;
        ConfigCommand = string.Empty;
        StatusText = string.Empty;
        PairingBannerText = string.Empty;
        ConfirmText = string.Empty;
        ConfirmTitle = string.Empty;
        ConfirmYesText = string.Empty;
        IsEntriesOpen = false;
        IsEditorOpen = false;
        IsAiPermissionOpen = false;
        IsAiSectionOpen = false;
        IsDesktopPermissionExpanded = false;
        IsConfirmOpen = false;
        IsAuditOpen = false;
        IsMenuOpen = false;
        CloseMovePicker();
        NotifyPages();
        NotifySelectedDirectory();
        NotifyEditorDerived();
        NotifyMenu();
        OnPropertyChanged(nameof(HasNoClients));
        OnPropertyChanged(nameof(HasOnlyLifeDiary));
        OnPropertyChanged(nameof(HasNoEntries));
        OnPropertyChanged(nameof(HasNoAudit));
        OnPropertyChanged(nameof(HasConfigSnippet));
        OnPropertyChanged(nameof(AiDirectoryName));
        OnPropertyChanged(nameof(PermissionsTitle));
    }

    [RelayCommand]
    private void EditSelectedDirectory()
    {
        if (_selectedDirectoryId is { } id)
        {
            OpenEditor(id, fromEntries: true);
        }
    }

    [RelayCommand]
    private async Task OpenSelectedAiPermissionAsync()
    {
        if (_selectedDirectoryId is { } id)
        {
            await OpenAiPermissionAsync(id, returnToEditor: false)
                .ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private void CreateEntryHere()
    {
        if (_selectedDirectoryId is { } id)
        {
            CreateEntryRequested?.Invoke(this, id);
        }
    }

    // ---- Move picker (bottom drawer, shared by entry move,
    // directory move and the editor's parent chooser) ----

    private void OpenMoveEntry(Guid entryId, string title)
    {
        _moveMode = MovePickerMode.Entry;
        _moveEntryId = entryId;
        _moveEntryTitle = title;
        _moveSourceDirectoryId = _selectedDirectoryId;
        _moveDirectoryId = null;
        _moveHasSelection = false;
        _moveSelectedId = null;
        MoveErrorText = string.Empty;
        BuildMoveTargets();
        NotifyMove();
    }

    private void OpenMoveDirectory(Guid directoryId)
    {
        _moveMode = MovePickerMode.Directory;
        _moveDirectoryId = directoryId;
        _moveEntryId = null;
        _moveHasSelection = false;
        _moveSelectedId = null;
        MoveErrorText = string.Empty;
        BuildMoveTargets();
        NotifyMove();
    }

    [RelayCommand]
    private void OpenParentPicker()
    {
        if (EditorIsLifeDiary)
        {
            return;
        }

        _moveMode = MovePickerMode.Parent;
        _moveDirectoryId = _editingDirectoryId;
        _moveEntryId = null;
        // Preselect the current parent so 更换 reads as adjusting it.
        _moveHasSelection = true;
        _moveSelectedId = _editorParentId;
        MoveErrorText = string.Empty;
        BuildMoveTargets();
        NotifyMove();
    }

    private void BuildMoveTargets()
    {
        MoveTargets.Clear();
        var subject = ById(_moveDirectoryId);
        var subjectSubtree = subject is null
            ? new HashSet<Guid>()
            : SubtreeIds(subject.Id);
        var subjectHeight = subject is null ? 1 : SubtreeHeight(subject.Id);
        var currentParentId = _moveMode switch
        {
            MovePickerMode.Directory => subject is null
                ? null
                : EffectiveParentId(subject),
            MovePickerMode.Parent => _editorParentId,
            _ => null,
        };

        if (_moveMode is MovePickerMode.Directory or MovePickerMode.Parent)
        {
            var isCurrentTop = currentParentId is null;
            MoveTargets.Add(new MoveTargetRowViewModel(
                id: null,
                Localizer.GetString("Dir.TopLevel"),
                countText: string.Empty,
                badgeText: string.Empty,
                badgeKind: DirectoryBadgeKind.None,
                depth: 1,
                isCurrent: isCurrentTop,
                disabledReason: isCurrentTop
                    ? Localizer.GetString("Dir.CurrentDirectory")
                    : string.Empty,
                isSelected: _moveHasSelection && _moveSelectedId is null,
                directory: null,
                onSelect: SelectMoveTarget));
        }

        void Visit(Guid? parentId, int depth)
        {
            foreach (var directory in ChildrenOf(parentId))
            {
                var reason = string.Empty;
                var isCurrent = false;
                if (_moveMode == MovePickerMode.Entry)
                {
                    // Entries may land anywhere, level 3 included;
                    // only the current directory is a no-op.
                    if (directory.Id == _moveSourceDirectoryId)
                    {
                        isCurrent = true;
                        reason = Localizer.GetString("Dir.CurrentDirectory");
                    }
                }
                else if (subjectSubtree.Contains(directory.Id))
                {
                    reason = Localizer.GetString("Dir.CannotMoveIntoSelf");
                }
                else if (directory.IsLifeDiary)
                {
                    reason = Localizer.GetString("Dir.LifeNoChildren");
                }
                else if (directory.Id == currentParentId)
                {
                    isCurrent = true;
                    reason = Localizer.GetString("Dir.CurrentDirectory");
                }
                else if (depth + subjectHeight > 3)
                {
                    reason = Localizer.GetString("Dir.MaxDepthShort");
                }

                MoveTargets.Add(new MoveTargetRowViewModel(
                    directory.Id,
                    directory.Name,
                    depth == 1 && ChildrenOf(directory.Id).Count > 0
                        ? Fmt("Dir.CountWithChildren", directory.EntryCount)
                        : Fmt("Dir.EntryCount", directory.EntryCount),
                    depth == 1 ? BadgeText(directory) : string.Empty,
                    depth == 1 ? BadgeKindOf(directory) : DirectoryBadgeKind.None,
                    depth,
                    isCurrent,
                    reason,
                    isSelected: _moveHasSelection
                        && _moveSelectedId == directory.Id,
                    directory,
                    onSelect: SelectMoveTarget));
                Visit(directory.Id, depth + 1);
            }
        }

        Visit(null, 1);
    }

    private void SelectMoveTarget(MoveTargetRowViewModel row)
    {
        if (row.IsDisabled)
        {
            return;
        }

        _moveHasSelection = true;
        _moveSelectedId = row.Id;
        foreach (var target in MoveTargets)
        {
            target.IsSelected = target == row;
        }

        NotifyMove();
    }

    private void CloseMovePicker()
    {
        _moveMode = MovePickerMode.None;
        _moveEntryId = null;
        _moveDirectoryId = null;
        _moveHasSelection = false;
        _moveSelectedId = null;
        NotifyMove();
    }

    [RelayCommand]
    private void CancelMove() => CloseMovePicker();

    [RelayCommand]
    private async Task ConfirmMoveAsync()
    {
        if (!_moveHasSelection)
        {
            return;
        }

        switch (_moveMode)
        {
            case MovePickerMode.Parent:
                _editorParentId = _moveSelectedId;
                if (EditorRoot is { } root)
                {
                    EditorCountsAsDiary = root.Kind == DirectoryKind.Diary;
                }

                CloseMovePicker();
                NotifyEditorDerived();
                return;

            case MovePickerMode.Entry:
                if (_moveEntryId is not { } entryId
                    || _moveSelectedId is not { } targetId)
                {
                    return;
                }

                if (targetId == DirectoryDefaults.LifeDiaryId
                    && _moveSourceDirectoryId != DirectoryDefaults.LifeDiaryId)
                {
                    AskConfirm(
                        Localizer.GetString("Dir.EntryToLifeWarn"),
                        () => DoMoveEntryAsync(entryId, targetId),
                        titleKey: "Dir.EntryToLifeTitle");
                    return;
                }

                await DoMoveEntryAsync(entryId, targetId).ConfigureAwait(true);
                return;

            case MovePickerMode.Directory:
                if (ById(_moveDirectoryId) is not { } subject)
                {
                    return;
                }

                var newParent = ById(_moveSelectedId);
                var newRoot = newParent is null ? subject : RootOf(newParent);
                if (newRoot.Id != RootOf(subject).Id)
                {
                    var parentId = _moveSelectedId;
                    AskConfirm(
                        Fmt("Dir.CrossRootWarn", newRoot.Name),
                        () => DoMoveDirectoryAsync(subject.Id, parentId),
                        titleKey: "Dir.CrossRootTitle");
                    return;
                }

                await DoMoveDirectoryAsync(subject.Id, _moveSelectedId)
                    .ConfigureAwait(true);
                return;
        }
    }

    private async Task DoMoveEntryAsync(Guid entryId, Guid targetId)
    {
        await _directories.MoveEntryAsync(entryId, targetId).ConfigureAwait(true);
        CloseMovePicker();
        await LoadAsync().ConfigureAwait(true);
    }

    private async Task DoMoveDirectoryAsync(Guid directoryId, Guid? parentId)
    {
        if (ById(directoryId) is not { } directory)
        {
            return;
        }

        directory.ParentId = parentId;
        try
        {
            await _directories.UpdateAsync(directory).ConfigureAwait(true);
        }
        catch (InvalidOperationException ex)
        {
            // Core validation speaks Chinese already; show it in the
            // drawer and resync local state from the store.
            await LoadAsync().ConfigureAwait(true);
            BuildMoveTargets();
            MoveErrorText = ex.Message;
            NotifyMove();
            return;
        }

        ExpandAncestorsOf(parentId);
        CloseMovePicker();
        await LoadAsync().ConfigureAwait(true);
    }

    // ---- Tree-row menu ----

    private void OpenMenu(Guid directoryId)
    {
        _menuDirectoryId = directoryId;
        IsMenuOpen = true;
        NotifyMenu();
    }

    [RelayCommand]
    private void CloseMenu()
    {
        IsMenuOpen = false;
        _menuDirectoryId = null;
        NotifyMenu();
    }

    [RelayCommand]
    private void MenuNewChild()
    {
        if (MenuCanNewChild && _menuDirectoryId is { } id)
        {
            CloseMenu();
            NewChildDirectory(id);
        }
    }

    [RelayCommand]
    private void MenuRename()
    {
        if (_menuDirectoryId is { } id)
        {
            CloseMenu();
            OpenEditor(id);
        }
    }

    [RelayCommand]
    private void MenuMove()
    {
        if (_menuDirectoryId is { } id)
        {
            CloseMenu();
            OpenMoveDirectory(id);
        }
    }

    [RelayCommand]
    private void MenuDelete()
    {
        if (MenuDirectory is { } directory)
        {
            CloseMenu();
            AskDeleteDirectory(directory);
        }
    }

    private void AskDeleteDirectory(DiaryDirectory directory)
    {
        if (directory.IsLifeDiary)
        {
            return;
        }

        var parent = ById(EffectiveParentId(directory));
        var text = parent is not null
            ? Fmt("Dir.DeleteChildConfirm", directory.Name, parent.Name)
            : ChildrenOf(directory.Id).Count > 0
                ? Fmt("Dir.DeleteTopConfirm", directory.Name)
                : Fmt("Dir.DeleteConfirm", directory.Name, directory.EntryCount);
        var id = directory.Id;
        AskConfirm(
            text,
            async () =>
            {
                await _directories.DeleteAsync(id).ConfigureAwait(true);
                if (_editingDirectoryId == id)
                {
                    IsEditorOpen = false;
                }

                var wasSelected = _selectedDirectoryId == id;
                if (wasSelected)
                {
                    IsEntriesOpen = false;
                    _selectedDirectoryId = null;
                    SelectedDirectoryName = string.Empty;
                            }

                await LoadAsync().ConfigureAwait(true);
                // Desktop: deleting the open directory returns to
                // the directory list (IsEntriesOpen already false).
            },
            titleKey: "Dir.DeleteTitle");
    }

    // ---- Directory editor ----

    [RelayCommand]
    private void NewDirectory()
    {
        _editingDirectoryId = null;
        _editorParentId = null;
        _editorReturnToEntries = false;
        EditorName = string.Empty;
        EditorPurpose = string.Empty;
        EditorCountsAsDiary = false;
        EditorIsLifeDiary = false;
        EditorIcon = "folder";
        EditorColor = "blue";
        EditorErrorText = string.Empty;
        RefreshEditorOptions();
        IsEditorOpen = true;
        NotifyEditorDerived();
    }

    private void NewChildDirectory(Guid parentId)
    {
        var parent = ById(parentId);
        if (parent is null || parent.IsLifeDiary || DepthOf(parent) >= 3)
        {
            return;
        }

        _editingDirectoryId = null;
        _editorParentId = parentId;
        _editorReturnToEntries = false;
        EditorName = string.Empty;
        EditorPurpose = string.Empty;
        // Kind (and colour, as a starting point) inherit from the root/parent.
        EditorCountsAsDiary = RootOf(parent).Kind == DirectoryKind.Diary;
        EditorIsLifeDiary = false;
        EditorIcon = "folder";
        EditorColor = DirectoryVisuals.ResolveColorKey(parent);
        EditorErrorText = string.Empty;
        RefreshEditorOptions();
        IsEditorOpen = true;
        NotifyEditorDerived();
    }

    private void OpenEditor(Guid directoryId, bool fromEntries = false)
    {
        var directory = _directoryData.FirstOrDefault(d => d.Id == directoryId);
        if (directory is null)
        {
            return;
        }

        _editingDirectoryId = directoryId;
        _editorParentId = EffectiveParentId(directory);
        _editorReturnToEntries = fromEntries;
        EditorErrorText = string.Empty;
        EditorName = directory.Name;
        EditorPurpose = directory.Purpose ?? string.Empty;
        EditorCountsAsDiary = directory.Kind == DirectoryKind.Diary;
        EditorIsLifeDiary = directory.IsLifeDiary;
        EditorIcon = DirectoryVisuals.ResolveIconKey(directory);
        EditorColor = DirectoryVisuals.ResolveColorKey(directory);
        RefreshEditorOptions();
        IsEditorOpen = true;
        NotifyEditorDerived();
    }

    /// <summary>
    /// Desktop editor-card AI row: close the card and drill into
    /// the edited directory's detail, where the permission card
    /// lives (the mobile AI-permission page is not used on desktop).
    /// </summary>
    public async Task CloseEditorShowPermissionsAsync()
    {
        var targetId = _editingDirectoryId ?? _selectedDirectoryId;
        CloseEditor();
        if (targetId is { } id && ById(id) is not null)
        {
            await SelectDirectoryAsync(id).ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private void CloseEditor()
    {
        IsEditorOpen = false;
        if (!_editorReturnToEntries && !DesktopActive)
        {
            IsEntriesOpen = false;
        }
    }

    [RelayCommand]
    private async Task OpenEditorAiPermissionAsync()
    {
        // Children grant on the root; OpenAiPermission redirects and
        // notes the inheritance. Unsaved child: root already exists.
        var targetId = EditorIsChild
            ? EditorRoot?.Id
            : _editingDirectoryId;
        if (targetId is { } id)
        {
            await OpenAiPermissionAsync(id, returnToEditor: true)
                .ConfigureAwait(true);
        }
    }

    private async Task OpenAiPermissionAsync(
        Guid directoryId, bool returnToEditor)
    {
        // The model channel is configured elsewhere (AI通道);
        // re-read it on every open so a just-saved key shows
        // 已接入 immediately instead of the stale 未配置 state
        // from the last full load.
        await RefreshBuiltinStateAsync(default).ConfigureAwait(true);
        _clientData = await _aiStore.ListClientsAsync().ConfigureAwait(true);
        // Grants live on the top level only: opening a child's AI
        // page lands on its root, with a note saying whose
        // inheritance is being edited. Never a fake child grant.
        var directory = ById(directoryId);
        var root = directory is null ? null : RootOf(directory);
        _aiInheritedFromId = root is not null && directory is not null
            && root.Id != directory.Id
                ? directory.Id
                : null;
        _aiDirectoryId = root?.Id ?? directoryId;
        _aiReturnToEditor = returnToEditor;
        IsAuditOpen = false;
        RebuildRows();
        IsAiPermissionOpen = true;
    }

    [RelayCommand]
    private void BackFromAiPermission()
    {
        IsAiPermissionOpen = false;
        _aiDirectoryId = null;
        _aiInheritedFromId = null;
        if (!_aiReturnToEditor)
        {
            // Came from the entries page; it is still open underneath.
        }
    }

    [RelayCommand]
    private void ToggleAudit() => IsAuditOpen = !IsAuditOpen;

    [RelayCommand]
    private async Task SaveDirectoryAsync()
    {
        var name = EditorName.Trim();
        if (name.Length == 0)
        {
            return;
        }

        var savedDirectoryId = _editingDirectoryId;

        // Children inherit the root kind; the life diary stays diary.
        var kind = EditorIsChild && EditorRoot is { } root
            ? root.Kind
            : EditorCountsAsDiary ? DirectoryKind.Diary : DirectoryKind.Knowledge;
        try
        {
            if (_editingDirectoryId is { } id
                && _directoryData.FirstOrDefault(d => d.Id == id) is { } existing)
            {
                existing.Name = name;
                existing.Purpose = EditorPurpose.Trim() is { Length: > 0 } purpose ? purpose : null;
                existing.Icon = EditorIcon;
                existing.Color = EditorColor;
                existing.Kind = existing.IsLifeDiary ? DirectoryKind.Diary : kind;
                existing.ParentId = existing.IsLifeDiary ? null : _editorParentId;
                await _directories.UpdateAsync(existing).ConfigureAwait(true);
            }
            else
            {
                var created = await _directories.CreateAsync(
                    name, kind,
                    EditorPurpose.Trim() is { Length: > 0 } purpose ? purpose : null,
                    EditorIcon, EditorColor, _editorParentId)
                    .ConfigureAwait(true);
                savedDirectoryId = created.Id;
            }
        }
        catch (InvalidOperationException ex)
        {
            EditorErrorText = ex.Message;
            await LoadAsync().ConfigureAwait(true);
            EditorErrorText = ex.Message;
            return;
        }

        EditorErrorText = string.Empty;
        ExpandAncestorsOf(_editorParentId);

        IsEditorOpen = false;
        if (!_editorReturnToEntries && !DesktopActive)
        {
            IsEntriesOpen = false;
        }

        await LoadAsync().ConfigureAwait(true);
        if (DesktopActive && savedDirectoryId is { } savedId
            && _directoryData.Any(d => d.Id == savedId))
        {
            // Desktop: the just-created/renamed directory is what
            // the user is looking at — drill into its detail
            // instead of leaving a stale list behind.
            await SelectDirectoryAsync(savedId).ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private void DeleteDirectory()
    {
        if (_editingDirectoryId is { } id && ById(id) is { } directory)
        {
            AskDeleteDirectory(directory);
        }
    }

    // ---- Master switch + grants ----

    [RelayCommand]
    private async Task ToggleMasterAsync()
    {
        MasterEnabled = !MasterEnabled;
        await _aiStore.SetMasterEnabledAsync(MasterEnabled).ConfigureAwait(true);
    }

    private async Task SetPermissionAsync(
        Guid directoryId, Guid clientId, AiPermissionLevel level)
    {

        var directory = _directoryData.FirstOrDefault(d => d.Id == directoryId);
        var client = _clientData.FirstOrDefault(c => c.Id == clientId);
        if (directory is null || client is null)
        {
            return;
        }

        // Grants are stored on the top level only. A child target
        // (stale row, desktop list) must never produce a fake grant:
        // refuse and open the root's page instead.
        if (EffectiveParentId(directory) is not null)
        {
            var root = RootOf(directory);
            StatusText = Fmt("Dir.AiOnlyTopLevel", root.Name);
            await OpenAiPermissionAsync(directory.Id, _aiReturnToEditor)
                .ConfigureAwait(true);
            return;
        }

        // Opening a diary directory to reading needs the second
        // confirmation; write-only drop-box does not (nothing can be
        // read back), and closing a grant never asks.
        if (directory.Kind == DirectoryKind.Diary && level.CanRead())
        {
            AskConfirm(
                string.Format(CultureInfo.CurrentCulture,
                    Localizer.GetString("AiAccess.LifeConfirm"),
                    directory.Name, client.DisplayName, LevelText(level)),
                () => ApplyPermissionAsync(directoryId, clientId, level),
                confirmKey: "AiAccess.LifeConfirmYes",
                titleKey: "AiAccess.LifeConfirmTitle");
            return;
        }

        await ApplyPermissionAsync(directoryId, clientId, level).ConfigureAwait(true);
    }

    /// <summary>
    /// Stores a grant; opening any grant also flips the master
    /// switch on (like pairing does), so a level the user just set
    /// never silently does nothing behind a second switch.
    /// </summary>
    private async Task ApplyPermissionAsync(
        Guid directoryId, Guid clientId, AiPermissionLevel level)
    {
        if (level != AiPermissionLevel.Off && !MasterEnabled)
        {
            MasterEnabled = true;
            await _aiStore.SetMasterEnabledAsync(true).ConfigureAwait(true);
        }

        await _aiStore.SetPermissionAsync(directoryId, clientId, level)
            .ConfigureAwait(true);
        await LoadAsync().ConfigureAwait(true);
    }

    // ---- Pairing ----

    [RelayCommand]
    private Task PairCodexAsync() => PairClientAsync("Codex", "OpenAI");

    [RelayCommand]
    private Task PairCustomAsync() =>
        PairClientAsync(
            CustomClientName.Trim() is { Length: > 0 } name ? name : "AI",
            providerName: null);

    private async Task PairClientAsync(string displayName, string? providerName)
    {
        var token = AiToken.Mint();
        var client = new AiClientRecord
        {
            DisplayName = displayName,
            ProviderName = providerName,
            TokenHash = AiToken.Hash(token),
            TokenPrefix = AiToken.DisplayPrefix(token),
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(180),
        };
        await _aiStore.SaveClientAsync(client).ConfigureAwait(true);
        WriteBridgeConfig(client.Id, token);
        _selectedClientId = client.Id;
        if (!MasterEnabled)
        {
            MasterEnabled = true;
            await _aiStore.SetMasterEnabledAsync(true).ConfigureAwait(true);
        }

        StatusText = string.Format(CultureInfo.CurrentCulture,
            Localizer.GetString("AiAccess.Paired"), displayName);
        PairingBannerText = StatusText;
        await LoadAsync().ConfigureAwait(true);
    }

    private async Task RegenerateClientAsync(Guid clientId)
    {
        if (BuiltinAiClient.IsBuiltin(clientId))
        {
            return; // built-in client has no token to regenerate
        }

        var client = _clientData.FirstOrDefault(c => c.Id == clientId);
        if (client is null)
        {
            return;
        }

        var token = AiToken.Mint();
        client.TokenHash = AiToken.Hash(token);
        client.TokenPrefix = AiToken.DisplayPrefix(token);
        client.RevokedAt = null;
        client.ExpiresAt = DateTimeOffset.UtcNow.AddDays(180);
        await _aiStore.SaveClientAsync(client).ConfigureAwait(true);
        WriteBridgeConfig(clientId, token);
        _selectedClientId = clientId;
        StatusText = Localizer.GetString("AiAccess.Regenerated");
        PairingBannerText = StatusText;
        await LoadAsync().ConfigureAwait(true);
    }

    private async Task RevokeClientAsync(Guid clientId)
    {
        if (BuiltinAiClient.IsBuiltin(clientId))
        {
            return; // turn 时光AI off per-directory or via the master switch
        }

        var client = _clientData.FirstOrDefault(c => c.Id == clientId);
        if (client is null)
        {
            return;
        }

        client.RevokedAt = DateTimeOffset.UtcNow;
        await _aiStore.SaveClientAsync(client).ConfigureAwait(true);
        try
        {
            var configPath = AiIpcEndpoint.BridgeConfigPath(_dataDirectory, clientId);
            if (File.Exists(configPath))
            {
                File.Delete(configPath);
            }
        }
        catch (Exception)
        {
            // The hash-side revocation already cut access; a leftover
            // config file holds a dead token.
        }

        await LoadAsync().ConfigureAwait(true);
    }

    private void WriteBridgeConfig(Guid clientId, string token)
    {
        var (transport, endpoint) = AiIpcEndpoint.ForDataDirectory(_dataDirectory);
        var config = new AiBridgeConfig(token, transport, endpoint);
        var path = AiIpcEndpoint.BridgeConfigPath(_dataDirectory, clientId);
        Directory.CreateDirectory(_dataDirectory);
        File.WriteAllText(
            path, JsonSerializer.Serialize(config, AiIpcJsonContext.Default.AiBridgeConfig));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /// <summary>
    /// Persistent config snippet for the selected external client:
    /// visible whenever an existing client is selected (not only
    /// in the pairing moment), so finding it again never forces a
    /// token reset. The snippet carries only the bridge path and
    /// the bridge-config path — never the plaintext token (that
    /// lives solely in the bridge config file, shown nowhere).
    /// </summary>
    private void RefreshConfigSnippet()
    {
        var client = _clientData.FirstOrDefault(c =>
            c.Id == _selectedClientId && !BuiltinAiClient.IsBuiltin(c));
        if (client is null || IsClearedForLock)
        {
            ConfigSnippet = string.Empty;
            ConfigCommand = string.Empty;
            OnPropertyChanged(nameof(HasConfigSnippet));
            return;
        }
        var bridgePath = BridgePath;
        var configPath = AiIpcEndpoint.BridgeConfigPath(_dataDirectory, client.Id);
        // TOML basic strings: escape backslashes for Windows paths.
        var tomlBridge = bridgePath.Replace("\\", "\\\\", StringComparison.Ordinal);
        var tomlConfig = configPath.Replace("\\", "\\\\", StringComparison.Ordinal);
        ConfigSnippet =
            "[mcp_servers.shiguang]\n"
            + $"command = \"{tomlBridge}\"\n"
            + $"args = [\"--config\", \"{tomlConfig}\"]";
        ConfigCommand =
            $"codex mcp add shiguang -- \"{bridgePath}\" --config \"{configPath}\"";
        OnPropertyChanged(nameof(HasConfigSnippet));
    }

    [RelayCommand]
    private async Task CopySnippetAsync()
    {
        if (_clipboard is not null && ConfigSnippet.Length > 0)
        {
            await _clipboard.CopyTextAsync(ConfigSnippet).ConfigureAwait(true);
            StatusText = Localizer.GetString("AiAccess.Copied");
        }
    }

    [RelayCommand]
    private async Task CopyCommandAsync()
    {
        if (_clipboard is not null && ConfigCommand.Length > 0)
        {
            await _clipboard.CopyTextAsync(ConfigCommand).ConfigureAwait(true);
            StatusText = Localizer.GetString("AiAccess.Copied");
        }
    }

    // ---- Audit ----

    private async Task LoadAuditAsync(CancellationToken cancellationToken = default)
    {
        var summary = await _aiStore.AuditSummaryAsync(
            DateTimeOffset.UtcNow.AddDays(-30), cancellationToken).ConfigureAwait(true);
        AuditSummaryText = string.Format(CultureInfo.CurrentCulture,
            Localizer.GetString("AiAccess.AuditSummary"),
            summary.Reads, summary.Writes, summary.Denied);
        var records = await _aiStore.ListAuditAsync(100, cancellationToken).ConfigureAwait(true);
        Audit.Clear();
        foreach (var record in records)
        {
            var clientName = _clientData.FirstOrDefault(c => c.Id == record.ClientId)?.DisplayName
                ?? "?";
            var directoryName = record.DirectoryId is { } directoryId
                ? _directoryData.FirstOrDefault(d => d.Id == directoryId)?.Name
                : null;
            Audit.Add(new AiAuditRowViewModel(record, clientName, directoryName, Localizer));
        }

        OnPropertyChanged(nameof(HasNoAudit));
    }

    // ---- Inline confirmation (no platform dialog dependency) ----

    [ObservableProperty]
    private string _confirmYesText = string.Empty;

    private void AskConfirm(
        string text, Func<Task> action,
        string confirmKey = "Common.Confirm", string titleKey = "Common.Confirm")
    {
        ConfirmTitle = Localizer.GetString(titleKey);
        ConfirmText = text;
        ConfirmYesText = Localizer.GetString(confirmKey);
        _confirmAction = action;
        IsConfirmOpen = true;
    }

    [RelayCommand]
    private async Task ConfirmYesAsync()
    {
        IsConfirmOpen = false;
        var action = _confirmAction;
        _confirmAction = null;
        if (action is not null)
        {
            await action().ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private void ConfirmNo()
    {
        IsConfirmOpen = false;
        _confirmAction = null;
        // Rebuild so a refused grant change snaps the selector back.
        RebuildRows();
    }
}

public sealed partial class DirectoryRowViewModel : ViewModelBase
{
    private readonly Action<DirectoryRowViewModel> _onSelect;
    private readonly Action<DirectoryRowViewModel> _onEdit;
    private readonly Action<DirectoryRowViewModel> _onToggle;
    private readonly Action<DirectoryRowViewModel> _onMenu;

    public DirectoryRowViewModel(
        DiaryDirectory directory, string badgeText, DirectoryBadgeKind badgeKind,
        string countText, int depth, bool hasChildren, bool isExpanded,
        IFuXLocalizer localizer,
        Action<DirectoryRowViewModel> onSelect,
        Action<DirectoryRowViewModel> onEdit,
        Action<DirectoryRowViewModel> onToggle,
        Action<DirectoryRowViewModel> onMenu,
        string? desktopBadgeText = null)
    {
        Id = directory.Id;
        Name = directory.Name;
        CountText = countText;
        BadgeText = badgeText;
        DesktopBadgeText = desktopBadgeText ?? badgeText;
        Kind = directory.Kind;
        BadgeKind = badgeKind;
        Depth = depth;
        HasChildren = hasChildren;
        IsExpanded = isExpanded;
        IconPath = DirectoryVisuals.IconGeometry(DirectoryVisuals.ResolveIconKey(directory));
        IconBrush = DirectoryVisuals.IconBrush(DirectoryVisuals.ResolveColorKey(directory));
        TileBrush = DirectoryVisuals.TileBrush(DirectoryVisuals.ResolveColorKey(directory));
        IsLifeDiary = directory.IsLifeDiary;
        KindText = localizer.GetString(directory.Kind == DirectoryKind.Diary
            ? "Dir.KindDiary"
            : "Dir.KindKnowledge");
        _onSelect = onSelect;
        _onEdit = onEdit;
        _onToggle = onToggle;
        _onMenu = onMenu;
    }

    public Guid Id { get; }

    public string Name { get; }

    public string CountText { get; }

    public string BadgeText { get; }

    /// <summary>Desktop list badge (multi-grant summary, never clipped).</summary>
    public string DesktopBadgeText { get; }

    public DirectoryKind Kind { get; }

    /// <summary>Desktop ⋯ menu: hidden for the life diary (no rename/move/delete).</summary>
    public bool ShowMenu => !IsLifeDiary;

    public DirectoryBadgeKind BadgeKind { get; }

    public int Depth { get; }

    public bool HasChildren { get; }

    public bool IsExpanded { get; }

    public bool IsTopLevel => Depth == 1;

    /// <summary>AI badge only on top-level rows; children inherit silently.</summary>
    public bool ShowBadge => IsTopLevel;

    /// <summary>Life diary never has children, so never an arrow.</summary>
    public bool ShowExpandArrow => HasChildren && !IsLifeDiary;

    public string ExpandGlyph => IsExpanded ? "⌄" : "›";

    /// <summary>20x20 drawn chevron for the 44x44 tree-arrow hit zone.</summary>
    public Geometry ExpandChevronPath => DirectoryVisuals.ChevronGeometry(IsExpanded);

    public Thickness IndentMargin => new((Depth - 1) * 26, 0, 0, 0);

    /// <summary>Desktop list indent: tighter step so depth 3 still fits 320px.</summary>
    public Thickness DesktopIndentMargin => new((Depth - 1) * 14, 0, 0, 0);

    /// <summary>Selected in the desktop tree / mobile entries page.</summary>
    [ObservableProperty]
    private bool _isSelected;

    public bool ShowGuideLine => Depth > 1;

    public double TileSize => IsTopLevel ? 42 : 30;

    public double TileCornerRadius => IsTopLevel ? 12 : 9;

    public double IconSize => IsTopLevel ? 23 : 17;

    public double NameFontSize => IsTopLevel ? 16 : 14.5;

    public double RowMinHeight => IsTopLevel ? 64 : 46;

    /// <summary>Child rows read "name  N 篇" on one line (mockup screen 1).</summary>
    public bool ShowInlineCount => !IsTopLevel;

    public bool ShowCountBelow => IsTopLevel;

    public bool HasWarning => BadgeKind == DirectoryBadgeKind.Warning;

    public Geometry LockPath => DirectoryVisuals.LockGeometry;

    public bool IsBadgeOff => BadgeKind == DirectoryBadgeKind.Off;

    public bool IsBadgeRead => BadgeKind == DirectoryBadgeKind.Read;

    public bool IsBadgeReadWrite => BadgeKind == DirectoryBadgeKind.ReadWrite;

    public bool IsBadgeWriteOnly => BadgeKind == DirectoryBadgeKind.WriteOnly;

    public Geometry IconPath { get; }

    public IBrush IconBrush { get; }

    public IBrush TileBrush { get; }

    public bool IsLifeDiary { get; }

    public string KindText { get; }

    [RelayCommand]
    private void Select() => _onSelect(this);

    [RelayCommand]
    private void Edit() => _onEdit(this);

    [RelayCommand]
    private void Toggle() => _onToggle(this);

    [RelayCommand]
    private void Menu() => _onMenu(this);
}

/// <summary>One row of the move/parent tree picker drawer.</summary>
public sealed partial class MoveTargetRowViewModel : ViewModelBase
{
    private readonly Action<MoveTargetRowViewModel> _onSelect;

    public MoveTargetRowViewModel(
        Guid? id, string name, string countText, string badgeText,
        DirectoryBadgeKind badgeKind, int depth, bool isCurrent,
        string disabledReason, bool isSelected,
        DiaryDirectory? directory,
        Action<MoveTargetRowViewModel> onSelect)
    {
        Id = id;
        Name = name;
        CountText = countText;
        BadgeText = badgeText;
        BadgeKind = badgeKind;
        Depth = depth;
        IsCurrent = isCurrent;
        DisabledReason = disabledReason;
        _isSelected = isSelected;
        IconPath = DirectoryVisuals.IconGeometry(directory is null
            ? "folder"
            : DirectoryVisuals.ResolveIconKey(directory));
        IconBrush = DirectoryVisuals.IconBrush(directory is null
            ? "blue"
            : DirectoryVisuals.ResolveColorKey(directory));
        TileBrush = DirectoryVisuals.TileBrush(directory is null
            ? "blue"
            : DirectoryVisuals.ResolveColorKey(directory));
        _onSelect = onSelect;
    }

    /// <summary>Null = the top-level (no parent) option.</summary>
    public Guid? Id { get; }

    public string Name { get; }

    public string CountText { get; }

    public string BadgeText { get; }

    public DirectoryBadgeKind BadgeKind { get; }

    public int Depth { get; }

    public bool IsCurrent { get; }

    public string DisabledReason { get; }

    public bool HasDisabledReason => DisabledReason.Length > 0;

    public bool IsDisabled => HasDisabledReason;

    [ObservableProperty]
    private bool _isSelected;

    public Thickness IndentMargin => new((Depth - 1) * 26, 0, 0, 0);

    public bool ShowGuideLine => Depth > 1;

    public bool ShowBadge => Depth == 1 && BadgeKind != DirectoryBadgeKind.None;

    public bool HasWarning => BadgeKind == DirectoryBadgeKind.Warning;

    public Geometry LockPath => DirectoryVisuals.LockGeometry;

    public bool IsBadgeOff => BadgeKind == DirectoryBadgeKind.Off;

    public bool IsBadgeRead => BadgeKind == DirectoryBadgeKind.Read;

    public bool IsBadgeReadWrite => BadgeKind == DirectoryBadgeKind.ReadWrite;

    public bool IsBadgeWriteOnly => BadgeKind == DirectoryBadgeKind.WriteOnly;

    public Geometry IconPath { get; }

    public IBrush IconBrush { get; }

    public IBrush TileBrush { get; }

    [RelayCommand]
    private void Select() => _onSelect(this);
}

/// <summary>One breadcrumb segment on a child directory's entries page.</summary>
public sealed partial class BreadcrumbItemViewModel : ViewModelBase
{
    private readonly Action _onTap;

    public BreadcrumbItemViewModel(string name, bool isCurrent, Action onTap)
    {
        Name = name;
        IsCurrent = isCurrent;
        _onTap = onTap;
    }

    public string Name { get; }

    public bool IsCurrent { get; }

    [RelayCommand]
    private void Tap() => _onTap();
}

/// <summary>Weak "子目录 X 里还有 N 篇" hint under the direct entries.</summary>
public sealed partial class ChildDirectoryHintViewModel : ViewModelBase
{
    private readonly Action _onOpen;

    public ChildDirectoryHintViewModel(string hintText, string subText, Action onOpen)
    {
        HintText = hintText;
        SubText = subText;
        _onOpen = onOpen;
    }

    public string HintText { get; }

    public string SubText { get; }

    [RelayCommand]
    private void Open() => _onOpen();
}

public sealed partial class DirectoryEntryRowViewModel : ViewModelBase
{
    private readonly Action<DirectoryEntryRowViewModel> _onOpen;
    private readonly Action<DirectoryEntryRowViewModel> _onMove;

    public DirectoryEntryRowViewModel(
        DiaryEntry entry, string sourceBadge, IFuXLocalizer localizer,
        Action<DirectoryEntryRowViewModel> onOpen,
        Action<DirectoryEntryRowViewModel> onMove,
        string directoryName = "")
    {
        DirectoryName = directoryName;
        EntryId = entry.Id;
        Title = string.IsNullOrWhiteSpace(entry.Title)
            ? localizer.GetString("Mobile.Diary.Empty")
            : entry.Title;
        DateText = entry.DiaryDate.ToString("yyyy-MM-dd", CultureInfo.CurrentCulture);
        SourceBadge = sourceBadge;
        _onOpen = onOpen;
        _onMove = onMove;
    }

    public Guid EntryId { get; }

    public string Title { get; }

    public string DateText { get; }

    public string SourceBadge { get; }

    public bool HasSourceBadge => SourceBadge.Length > 0;

    /// <summary>Owning directory (search results span subdirectories).</summary>
    public string DirectoryName { get; }

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private string _summary = string.Empty;

    public bool HasSummary => Summary.Length > 0;

    partial void OnSummaryChanged(string value) =>
        OnPropertyChanged(nameof(HasSummary));

    internal void ApplySummary(string summary) => Summary = summary;

    [RelayCommand]
    private void Open() => _onOpen(this);

    [RelayCommand]
    private void Move() => _onMove(this);
}

public sealed partial class AiClientRowViewModel : ViewModelBase
{
    private readonly Action<AiClientRowViewModel> _onSelect;
    private readonly Action<AiClientRowViewModel> _onRevoke;
    private readonly Action<AiClientRowViewModel> _onRegenerate;

    public AiClientRowViewModel(
        AiClientRecord client, bool isSelected, IFuXLocalizer localizer,
        Action<AiClientRowViewModel> onSelect,
        Action<AiClientRowViewModel> onRevoke,
        Action<AiClientRowViewModel> onRegenerate,
        string? builtinDetail = null)
    {
        Id = client.Id;
        Name = client.DisplayName;
        IsSelected = isSelected;
        IsBuiltin = BuiltinAiClient.IsBuiltin(client);
        IsRevoked = client.RevokedAt is not null;
        IsExpiringSoon = !IsRevoked && !IsBuiltin
            && client.ExpiresAt is { } exp
            && exp > DateTimeOffset.UtcNow
            && exp <= DateTimeOffset.UtcNow.AddDays(14);
        if (IsBuiltin)
        {
            DetailText = builtinDetail ?? string.Empty;
            _onSelect = onSelect;
            _onRevoke = onRevoke;
            _onRegenerate = onRegenerate;
            return;
        }
        var parts = new List<string>
        {
            string.Format(CultureInfo.CurrentCulture,
                localizer.GetString("AiAccess.TokenPrefix"), client.TokenPrefix),
        };
        if (IsRevoked)
        {
            parts.Add(localizer.GetString("AiAccess.Revoked"));
        }
        else if (client.ExpiresAt is { } expires)
        {
            parts.Add(string.Format(CultureInfo.CurrentCulture,
                localizer.GetString(IsExpiringSoon
                    ? "AiAccess.ExpiresSoon" : "AiAccess.Expires"),
                expires.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.CurrentCulture)));
        }

        parts.Add(client.LastUsedAt is { } used
            ? string.Format(CultureInfo.CurrentCulture,
                localizer.GetString("AiAccess.LastUsed"),
                used.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture))
            : localizer.GetString("AiAccess.NeverUsed"));
        DetailText = string.Join(" · ", parts);
        _onSelect = onSelect;
        _onRevoke = onRevoke;
        _onRegenerate = onRegenerate;
    }

    public Guid Id { get; }

    public string Name { get; }

    public string DetailText { get; }

    public bool IsSelected { get; }

    public bool IsRevoked { get; }

    public bool IsExpiringSoon { get; }

    public bool IsBuiltin { get; }

    public bool IsUsable => !IsRevoked && !IsBuiltin;

    [RelayCommand]
    private void Select() => _onSelect(this);

    [RelayCommand]
    private void Revoke() => _onRevoke(this);

    [RelayCommand]
    private void Regenerate() => _onRegenerate(this);
}

public sealed partial class AiPermissionRowViewModel : ViewModelBase
{
    private readonly Action<AiPermissionRowViewModel, AiPermissionLevel> _onSet;

    public AiPermissionRowViewModel(
        DiaryDirectory directory, AiPermissionLevel level, IFuXLocalizer localizer,
        Action<AiPermissionRowViewModel, AiPermissionLevel> onSet)
    {
        DirectoryId = directory.Id;
        Name = directory.Name;
        Level = level;
        IsDiaryKind = directory.Kind == DirectoryKind.Diary;
        Description = localizer.GetString(level switch
        {
            AiPermissionLevel.Read => "Dir.Level.ReadDesc",
            AiPermissionLevel.ReadWrite => "Dir.Level.ReadWriteDesc",
            AiPermissionLevel.WriteOnly => "Dir.Level.WriteOnlyDesc",
            _ => "Dir.Level.OffDesc",
        });
        _onSet = onSet;
    }

    public Guid DirectoryId { get; }

    public string Name { get; }

    public AiPermissionLevel Level { get; }

    public bool IsDiaryKind { get; }

    public string Description { get; }

    public bool IsOff => Level == AiPermissionLevel.Off;

    public bool IsRead => Level == AiPermissionLevel.Read;

    public bool IsReadWrite => Level == AiPermissionLevel.ReadWrite;

    public bool IsWriteOnly => Level == AiPermissionLevel.WriteOnly;

    [RelayCommand]
    private void SetOff() => _onSet(this, AiPermissionLevel.Off);

    [RelayCommand]
    private void SetRead() => _onSet(this, AiPermissionLevel.Read);

    [RelayCommand]
    private void SetReadWrite() => _onSet(this, AiPermissionLevel.ReadWrite);

    [RelayCommand]
    private void SetWriteOnly() => _onSet(this, AiPermissionLevel.WriteOnly);
}

public sealed class AiAuditRowViewModel
{
    public AiAuditRowViewModel(
        AiAuditRecord record, string clientName, string? directoryName,
        IFuXLocalizer localizer)
    {
        TimeText = record.CreatedAt.ToLocalTime()
            .ToString("MM-dd HH:mm", CultureInfo.CurrentCulture);
        var result = record.Result == "ok"
            ? localizer.GetString("AiAccess.AuditOk")
            : string.Format(CultureInfo.CurrentCulture,
                localizer.GetString("AiAccess.AuditDenied"), record.Result);
        Text = directoryName is null
            ? $"{clientName} · {record.Tool} · {result}"
            : $"{clientName} · {record.Tool} · {directoryName} · {result}";
    }

    public string TimeText { get; }

    public string Text { get; }
}


/// <summary>One icon choice in the directory editor (mockup screen 2).</summary>
public sealed partial class DirectoryIconOptionViewModel : ViewModelBase
{
    private readonly Action<string> _onSelect;

    public DirectoryIconOptionViewModel(
        DirectoryVisuals.IconOption option, bool isSelected, Action<string> onSelect)
    {
        Key = option.Key;
        PathData = DirectoryVisuals.IconGeometry(option.Key);
        IsSelected = isSelected;
        _onSelect = onSelect;
    }

    public string Key { get; }

    public Geometry PathData { get; }

    public bool IsSelected { get; }

    [RelayCommand]
    private void Select() => _onSelect(Key);
}

/// <summary>One colour choice in the directory editor (mockup screen 2).</summary>
public sealed partial class DirectoryColorOptionViewModel : ViewModelBase
{
    private readonly Action<string> _onSelect;

    public DirectoryColorOptionViewModel(
        DirectoryVisuals.ColorOption option, bool isSelected, Action<string> onSelect)
    {
        Key = option.Key;
        Brush = new SolidColorBrush(DirectoryVisuals.ColorValue(option.Key));
        IsSelected = isSelected;
        _onSelect = onSelect;
    }

    public string Key { get; }

    public IBrush Brush { get; }

    public bool IsSelected { get; }

    [RelayCommand]
    private void Select() => _onSelect(Key);
}

/// <summary>
/// One paired client on the directory-centred AI permission page
/// (mockup screen 3): the four-level segment edits this client's
/// grant on the open directory. Revoked clients stay visible but
/// their segment is disabled — the grant is inert until re-pairing.
/// </summary>
public sealed partial class AiClientGrantRowViewModel : ViewModelBase
{
    private readonly Action<AiClientGrantRowViewModel, AiPermissionLevel> _onSet;

    public AiClientGrantRowViewModel(
        AiClientRecord client, AiPermissionLevel level, IFuXLocalizer localizer,
        Action<AiClientGrantRowViewModel, AiPermissionLevel> onSet,
        bool builtinConfigured = false,
        string? builtinDetail = null)
    {
        ClientId = client.Id;
        Name = client.DisplayName;
        Level = level;
        IsBuiltin = BuiltinAiClient.IsBuiltin(client);
        IsRevoked = client.RevokedAt is not null;
        IsEnabled = IsBuiltin ? builtinConfigured : !IsRevoked;
        StatusBadgeText = IsBuiltin
            ? localizer.GetString(builtinConfigured
                ? "AiAccess.BuiltinConnected"
                : "AiAccess.BuiltinNotConnected")
            : string.Empty;
        StatusBadgeIsConnected = IsBuiltin && builtinConfigured;
        DetailText = IsBuiltin
            ? builtinDetail ?? string.Empty
            : IsRevoked
            ? localizer.GetString("AiAccess.Revoked")
            : client.LastUsedAt is { } used
                ? string.Format(CultureInfo.CurrentCulture,
                    localizer.GetString("AiAccess.LastUsed"),
                    used.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture))
                : localizer.GetString("AiAccess.NeverUsed");
        _onSet = onSet;
    }

    public Guid ClientId { get; }

    public string Name { get; }

    public string DetailText { get; }

    public AiPermissionLevel Level { get; }

    public bool IsRevoked { get; }

    public bool IsBuiltin { get; }

    /// <summary>Segmented control enabled: external not revoked; built-in needs a model channel.</summary>
    public bool IsEnabled { get; }

    public string StatusBadgeText { get; }

    public bool HasStatusBadge => StatusBadgeText.Length > 0;

    /// <summary>Green badge only when actually connected; 未配置 stays grey.</summary>
    public bool StatusBadgeIsConnected { get; }

    /// <summary>时光AI without a model channel: inspector shows 去配置模型.</summary>
    public bool IsBuiltinNotConfigured => IsBuiltin && !IsEnabled;

    public bool IsOff => Level == AiPermissionLevel.Off;

    public bool IsRead => Level == AiPermissionLevel.Read;

    public bool IsReadWrite => Level == AiPermissionLevel.ReadWrite;

    public bool IsWriteOnly => Level == AiPermissionLevel.WriteOnly;

    [RelayCommand]
    private void SetOff() => _onSet(this, AiPermissionLevel.Off);

    [RelayCommand]
    private void SetRead() => _onSet(this, AiPermissionLevel.Read);

    [RelayCommand]
    private void SetReadWrite() => _onSet(this, AiPermissionLevel.ReadWrite);

    [RelayCommand]
    private void SetWriteOnly() => _onSet(this, AiPermissionLevel.WriteOnly);
}

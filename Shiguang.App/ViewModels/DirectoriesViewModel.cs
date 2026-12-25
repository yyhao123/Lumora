using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Diagnostics;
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
    private readonly string _dataDirectory;

    private IReadOnlyList<DiaryDirectory> _directoryData = [];
    private IReadOnlyList<AiClientRecord> _clientData = [];
    private IReadOnlyList<AiDirectoryPermission> _permissionData = [];

    [ObservableProperty]
    private bool _masterEnabled;

    [ObservableProperty]
    private bool _isEntriesOpen;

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

    private Guid? _editingDirectoryId;
    private Guid? _selectedDirectoryId;
    private Guid? _selectedClientId;
    private Guid? _moveEntryId;
    private Guid? _aiDirectoryId;
    private bool _aiReturnToEditor;
    private bool _editorReturnToEntries;
    private Func<Task>? _confirmAction;

    public DirectoriesViewModel(
        IDirectoryRepository directories,
        IAiAccessStore aiStore,
        string dataDirectory,
        ISecureClipboardService? clipboard = null,
        IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _directories = directories;
        _aiStore = aiStore;
        _dataDirectory = dataDirectory;
        _clipboard = clipboard;
    }

    /// <summary>Desktop settings shows pairing/token controls; mobile hides them.</summary>
    public bool ShowPairing { get; set; }

    /// <summary>AI section expanded (desktop settings) or collapsed behind its header (mobile 目录 segment).</summary>
    [ObservableProperty]
    private bool _isAiSectionOpen;

    [RelayCommand]
    private void ToggleAiSection() => IsAiSectionOpen = !IsAiSectionOpen;

    public ObservableCollection<DirectoryRowViewModel> Directories { get; } = [];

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

    partial void OnIsAiSectionOpenChanged(bool value) => NotifyPages();

    partial void OnIsEditorOpenChanged(bool value)
    {
        NotifyPages();
        OnPropertyChanged(nameof(EditorTitle));
        OnPropertyChanged(nameof(EditorCanOpenAi));
        OnPropertyChanged(nameof(EditorAiStatusText));
    }

    partial void OnIsAiPermissionOpenChanged(bool value) => NotifyPages();

    partial void OnEditorIconChanged(string value) => RefreshEditorOptions();

    partial void OnEditorColorChanged(string value) => RefreshEditorOptions();

    public string EditorTitle => Localizer.GetString(
        _editingDirectoryId is null ? "Dir.NewTitle" : "Dir.EditTitle");

    /// <summary>The editor AI-permission row needs a saved directory to grant on.</summary>
    public bool EditorCanOpenAi => _editingDirectoryId is not null;

    /// <summary>Current grant summary shown on the editor AI row (mockup screen 2).</summary>
    public string EditorAiStatusText => _editingDirectoryId is { } id
        && _directoryData.FirstOrDefault(d => d.Id == id) is { } directory
            ? BadgeText(directory)
            : Localizer.GetString("Dir.SaveFirstForAi");

    private DiaryDirectory? SelectedDirectory => _selectedDirectoryId is { } id
        ? _directoryData.FirstOrDefault(d => d.Id == id)
        : null;

    public string SelectedDirectoryCountText => string.Format(
        CultureInfo.CurrentCulture,
        Localizer.GetString("Dir.EntryCount"), Entries.Count);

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
    public bool ShowFewEntriesHint => Entries.Count is >= 1 and <= 2;

    public string FewEntriesHintText => string.Format(
        CultureInfo.CurrentCulture,
        Localizer.GetString("Dir.FewEntriesHint"), Entries.Count);

    private void NotifySelectedDirectory()
    {
        OnPropertyChanged(nameof(SelectedDirectoryCountText));
        OnPropertyChanged(nameof(SelectedDirectoryIconPath));
        OnPropertyChanged(nameof(SelectedDirectoryIconBrush));
        OnPropertyChanged(nameof(SelectedDirectoryTileBrush));
        OnPropertyChanged(nameof(ShowFewEntriesHint));
        OnPropertyChanged(nameof(FewEntriesHintText));
        OnPropertyChanged(nameof(HasNoEntries));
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

    public bool HasNoClients => Clients.Count == 0;

    public bool HasOnlyLifeDiary => Directories.Count <= 1;

    public bool HasNoEntries => Entries.Count == 0;

    public bool HasNoAudit => Audit.Count == 0;

    public bool HasConfigSnippet => ConfigSnippet.Length > 0;

    public bool IsMoveOpen => _moveEntryId is not null;

    public string PermissionsTitle => _selectedClientId is { } id
        && _clientData.FirstOrDefault(c => c.Id == id) is { } client
            ? string.Format(CultureInfo.CurrentCulture,
                Localizer.GetString("AiAccess.PermissionsFor"), client.DisplayName)
            : Localizer.GetString("AiAccess.SelectClient");

    /// <summary>Display name of a paired client (for source badges in other lists).</summary>
    public string? ClientDisplayName(Guid clientId) =>
        _clientData.FirstOrDefault(c => c.Id == clientId)?.DisplayName;

    /// <summary>Raised when the user taps an entry; the shell opens the editor.</summary>
    public event EventHandler<Guid>? EntryOpenRequested;

    /// <summary>Raised for "new entry in this directory"; the shell creates + opens it.</summary>
    public event EventHandler<Guid>? CreateEntryRequested;

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        MasterEnabled = await _aiStore.GetMasterEnabledAsync(cancellationToken).ConfigureAwait(true);
        _directoryData = await _directories.ListAsync(cancellationToken).ConfigureAwait(true);
        _clientData = await _aiStore.ListClientsAsync(cancellationToken).ConfigureAwait(true);
        _permissionData = await _aiStore.ListAllPermissionsAsync(cancellationToken).ConfigureAwait(true);

        if (_selectedClientId is null || _clientData.All(c => c.Id != _selectedClientId))
        {
            _selectedClientId = _clientData.FirstOrDefault(c => c.RevokedAt is null)?.Id
                ?? _clientData.FirstOrDefault()?.Id;
        }

        RebuildRows();
        await LoadAuditAsync(cancellationToken).ConfigureAwait(true);
        if (_selectedDirectoryId is { } selected && IsEntriesOpen)
        {
            await LoadEntriesAsync(selected, cancellationToken).ConfigureAwait(true);
        }
    }

    private void RebuildRows()
    {
        Directories.Clear();
        foreach (var directory in _directoryData)
        {
            Directories.Add(new DirectoryRowViewModel(
                directory,
                BadgeText(directory),
                BadgeKindOf(directory),
                Localizer,
                onSelect: row => _ = SelectDirectoryAsync(row.Id),
                onEdit: row => OpenEditor(row.Id),
                onMoveTarget: row => _ = MoveEntryToAsync(row.Id)));
        }

        Clients.Clear();
        foreach (var client in _clientData)
        {
            Clients.Add(new AiClientRowViewModel(
                client,
                client.Id == _selectedClientId,
                Localizer,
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
                onRegenerate: row => _ = RegenerateClientAsync(row.Id)));
        }

        Permissions.Clear();
        if (_selectedClientId is { } clientId)
        {
            foreach (var directory in _directoryData)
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
            foreach (var client in _clientData)
            {
                var level = _permissionData
                    .FirstOrDefault(p => p.ClientId == client.Id && p.DirectoryId == aiDirectoryId)
                    ?.Level ?? AiPermissionLevel.Off;
                ClientGrants.Add(new AiClientGrantRowViewModel(
                    client, level, Localizer,
                    (row, newLevel) => _ = SetPermissionAsync(aiDirectoryId, row.ClientId, newLevel)));
            }
        }

        OnPropertyChanged(nameof(HasNoClients));
        OnPropertyChanged(nameof(HasOnlyLifeDiary));
        OnPropertyChanged(nameof(PermissionsTitle));
        OnPropertyChanged(nameof(IsMoveOpen));
        OnPropertyChanged(nameof(AiDirectoryName));
        OnPropertyChanged(nameof(AiDirectoryCountText));
        OnPropertyChanged(nameof(AiDirectoryKindNote));
        OnPropertyChanged(nameof(AiDirectoryIconPath));
        OnPropertyChanged(nameof(AiDirectoryIconBrush));
        OnPropertyChanged(nameof(AiDirectoryTileBrush));
        OnPropertyChanged(nameof(EditorAiStatusText));
    }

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
        SelectedDirectoryName = _directoryData.FirstOrDefault(d => d.Id == directoryId)?.Name
            ?? string.Empty;
        IsEntriesOpen = true;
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
            Entries.Add(new DirectoryEntryRowViewModel(
                entry, SourceBadgeText(entry), Localizer,
                onOpen: row => EntryOpenRequested?.Invoke(this, row.EntryId),
                onMove: row =>
                {
                    _moveEntryId = row.EntryId;
                    OnPropertyChanged(nameof(IsMoveOpen));
                }));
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
            if (!IsEntriesOpen || _selectedDirectoryId != directoryId
                || !Entries.Contains(row))
            {
                return;
            }

            try
            {
                var entry = await _directories.GetEntryAsync(row.EntryId)
                    .ConfigureAwait(true);
                if (entry is not null && Entries.Contains(row))
                {
                    row.ApplySummary(MobileEntryCardViewModel.SnippetFor(entry));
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
        _moveEntryId = null;
        OnPropertyChanged(nameof(IsMoveOpen));
    }

    /// <summary>
    /// Lock cleanup: every sub-page closes and entry rows leave
    /// memory, so the login page never covers plaintext titles or
    /// a half-edited directory name.
    /// </summary>
    public void ResetToListPage()
    {
        Entries.Clear();
        NotifySelectedDirectory();
        IsEntriesOpen = false;
        IsEditorOpen = false;
        IsAiPermissionOpen = false;
        IsConfirmOpen = false;
        IsAuditOpen = false;
        _moveEntryId = null;
        _aiDirectoryId = null;
        _confirmAction = null;
        EditorName = string.Empty;
        EditorPurpose = string.Empty;
        OnPropertyChanged(nameof(IsMoveOpen));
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
    private void OpenSelectedAiPermission()
    {
        if (_selectedDirectoryId is { } id)
        {
            OpenAiPermission(id, returnToEditor: false);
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

    [RelayCommand]
    private void CancelMove()
    {
        _moveEntryId = null;
        OnPropertyChanged(nameof(IsMoveOpen));
    }

    private async Task MoveEntryToAsync(Guid directoryId)
    {
        if (_moveEntryId is not { } entryId)
        {
            return;
        }

        _moveEntryId = null;
        OnPropertyChanged(nameof(IsMoveOpen));
        await _directories.MoveEntryAsync(entryId, directoryId).ConfigureAwait(true);
        await LoadAsync().ConfigureAwait(true);
    }

    // ---- Directory editor ----

    [RelayCommand]
    private void NewDirectory()
    {
        _editingDirectoryId = null;
        _editorReturnToEntries = false;
        EditorName = string.Empty;
        EditorPurpose = string.Empty;
        EditorCountsAsDiary = false;
        EditorIsLifeDiary = false;
        EditorIcon = "folder";
        EditorColor = "blue";
        RefreshEditorOptions();
        IsEditorOpen = true;
    }

    private void OpenEditor(Guid directoryId, bool fromEntries = false)
    {
        var directory = _directoryData.FirstOrDefault(d => d.Id == directoryId);
        if (directory is null)
        {
            return;
        }

        _editingDirectoryId = directoryId;
        _editorReturnToEntries = fromEntries;
        EditorName = directory.Name;
        EditorPurpose = directory.Purpose ?? string.Empty;
        EditorCountsAsDiary = directory.Kind == DirectoryKind.Diary;
        EditorIsLifeDiary = directory.IsLifeDiary;
        EditorIcon = DirectoryVisuals.ResolveIconKey(directory);
        EditorColor = DirectoryVisuals.ResolveColorKey(directory);
        RefreshEditorOptions();
        IsEditorOpen = true;
    }

    [RelayCommand]
    private void CloseEditor()
    {
        IsEditorOpen = false;
        if (!_editorReturnToEntries)
        {
            IsEntriesOpen = false;
        }
    }

    [RelayCommand]
    private void OpenEditorAiPermission()
    {
        if (_editingDirectoryId is { } id)
        {
            OpenAiPermission(id, returnToEditor: true);
        }
    }

    private void OpenAiPermission(Guid directoryId, bool returnToEditor)
    {
        _aiDirectoryId = directoryId;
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

        var kind = EditorCountsAsDiary ? DirectoryKind.Diary : DirectoryKind.Knowledge;
        if (_editingDirectoryId is { } id
            && _directoryData.FirstOrDefault(d => d.Id == id) is { } existing)
        {
            existing.Name = name;
            existing.Purpose = EditorPurpose.Trim() is { Length: > 0 } purpose ? purpose : null;
            existing.Icon = EditorIcon;
            existing.Color = EditorColor;
            // The life diary always stays a diary directory.
            existing.Kind = existing.IsLifeDiary ? DirectoryKind.Diary : kind;
            await _directories.UpdateAsync(existing).ConfigureAwait(true);
        }
        else
        {
            await _directories.CreateAsync(
                name, kind,
                EditorPurpose.Trim() is { Length: > 0 } purpose ? purpose : null,
                EditorIcon, EditorColor)
                .ConfigureAwait(true);
        }

        IsEditorOpen = false;
        if (!_editorReturnToEntries)
        {
            IsEntriesOpen = false;
        }

        await LoadAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void DeleteDirectory()
    {
        if (_editingDirectoryId is not { } id
            || _directoryData.FirstOrDefault(d => d.Id == id) is not { } directory
            || directory.IsLifeDiary)
        {
            return;
        }

        AskConfirm(
            string.Format(CultureInfo.CurrentCulture,
                Localizer.GetString("Dir.DeleteConfirm"), directory.Name, directory.EntryCount),
            async () =>
            {
                await _directories.DeleteAsync(id).ConfigureAwait(true);
                IsEditorOpen = false;
                if (_selectedDirectoryId == id)
                {
                    IsEntriesOpen = false;
                    _selectedDirectoryId = null;
                }

                await LoadAsync().ConfigureAwait(true);
            },
            titleKey: "Dir.DeleteTitle");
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

        // Opening a diary directory to reading needs the second
        // confirmation; write-only drop-box does not (nothing can be
        // read back), and closing a grant never asks.
        if (directory.Kind == DirectoryKind.Diary && level.CanRead())
        {
            AskConfirm(
                string.Format(CultureInfo.CurrentCulture,
                    Localizer.GetString("AiAccess.LifeConfirm"),
                    directory.Name, client.DisplayName, LevelText(level)),
                async () =>
                {
                    await _aiStore.SetPermissionAsync(directoryId, clientId, level)
                        .ConfigureAwait(true);
                    await LoadAsync().ConfigureAwait(true);
                },
                confirmKey: "AiAccess.LifeConfirmYes",
                titleKey: "AiAccess.LifeConfirmTitle");
            return;
        }

        await _aiStore.SetPermissionAsync(directoryId, clientId, level).ConfigureAwait(true);
        await LoadAsync().ConfigureAwait(true);
    }

    // ---- Pairing ----

    [RelayCommand]
    private Task PairCodexAsync() => PairClientAsync("Codex", "OpenAI");

    [RelayCommand]
    private Task PairClaudeAsync() => PairClientAsync("Claude Code", "Anthropic");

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

        UpdateConfigSnippet(client.Id);
        StatusText = string.Format(CultureInfo.CurrentCulture,
            Localizer.GetString("AiAccess.Paired"), displayName);
        await LoadAsync().ConfigureAwait(true);
    }

    private async Task RegenerateClientAsync(Guid clientId)
    {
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
        UpdateConfigSnippet(clientId);
        StatusText = Localizer.GetString("AiAccess.Regenerated");
        await LoadAsync().ConfigureAwait(true);
    }

    private async Task RevokeClientAsync(Guid clientId)
    {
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

    private void UpdateConfigSnippet(Guid clientId)
    {
        var bridgeName = OperatingSystem.IsWindows() ? "shiguang-mcp.exe" : "shiguang-mcp";
        var bridgePath = Path.Combine(AppContext.BaseDirectory, bridgeName);
        var configPath = AiIpcEndpoint.BridgeConfigPath(_dataDirectory, clientId);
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
        if (!File.Exists(bridgePath))
        {
            StatusText = Localizer.GetString("AiAccess.BridgeMissing");
        }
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
    private readonly Action<DirectoryRowViewModel> _onMoveTarget;

    public DirectoryRowViewModel(
        DiaryDirectory directory, string badgeText, DirectoryBadgeKind badgeKind,
        IFuXLocalizer localizer,
        Action<DirectoryRowViewModel> onSelect,
        Action<DirectoryRowViewModel> onEdit,
        Action<DirectoryRowViewModel> onMoveTarget)
    {
        Id = directory.Id;
        Name = directory.Name;
        CountText = string.Format(CultureInfo.CurrentCulture,
            localizer.GetString("Dir.EntryCount"), directory.EntryCount);
        BadgeText = badgeText;
        BadgeKind = badgeKind;
        IconPath = DirectoryVisuals.IconGeometry(DirectoryVisuals.ResolveIconKey(directory));
        IconBrush = DirectoryVisuals.IconBrush(DirectoryVisuals.ResolveColorKey(directory));
        TileBrush = DirectoryVisuals.TileBrush(DirectoryVisuals.ResolveColorKey(directory));
        IsLifeDiary = directory.IsLifeDiary;
        KindText = localizer.GetString(directory.Kind == DirectoryKind.Diary
            ? "Dir.KindDiary"
            : "Dir.KindKnowledge");
        _onSelect = onSelect;
        _onEdit = onEdit;
        _onMoveTarget = onMoveTarget;
    }

    public Guid Id { get; }

    public string Name { get; }

    public string CountText { get; }

    public string BadgeText { get; }

    public DirectoryBadgeKind BadgeKind { get; }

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
    private void MoveTarget() => _onMoveTarget(this);
}

public sealed partial class DirectoryEntryRowViewModel : ViewModelBase
{
    private readonly Action<DirectoryEntryRowViewModel> _onOpen;
    private readonly Action<DirectoryEntryRowViewModel> _onMove;

    public DirectoryEntryRowViewModel(
        DiaryEntry entry, string sourceBadge, IFuXLocalizer localizer,
        Action<DirectoryEntryRowViewModel> onOpen,
        Action<DirectoryEntryRowViewModel> onMove)
    {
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
        Action<AiClientRowViewModel> onRegenerate)
    {
        Id = client.Id;
        Name = client.DisplayName;
        IsSelected = isSelected;
        IsRevoked = client.RevokedAt is not null;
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
                localizer.GetString("AiAccess.Expires"),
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

    public bool IsUsable => !IsRevoked;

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
        Action<AiClientGrantRowViewModel, AiPermissionLevel> onSet)
    {
        ClientId = client.Id;
        Name = client.DisplayName;
        Level = level;
        IsRevoked = client.RevokedAt is not null;
        DetailText = IsRevoked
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

using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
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
    private bool _isConfirmOpen;

    private Guid? _editingDirectoryId;
    private Guid? _selectedDirectoryId;
    private Guid? _selectedClientId;
    private Guid? _moveEntryId;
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

    public bool HasNoClients => Clients.Count == 0;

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
                HasWarningGrant(directory),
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
                    () => RevokeClientAsync(row.Id)),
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
                    (row, newLevel) => _ = SetPermissionAsync(row.DirectoryId, newLevel)));
            }
        }

        OnPropertyChanged(nameof(HasNoClients));
        OnPropertyChanged(nameof(PermissionsTitle));
        OnPropertyChanged(nameof(IsMoveOpen));
    }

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

        OnPropertyChanged(nameof(HasNoEntries));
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
        EditorName = string.Empty;
        EditorPurpose = string.Empty;
        EditorCountsAsDiary = false;
        EditorIsLifeDiary = false;
        IsEditorOpen = true;
    }

    private void OpenEditor(Guid directoryId)
    {
        var directory = _directoryData.FirstOrDefault(d => d.Id == directoryId);
        if (directory is null)
        {
            return;
        }

        _editingDirectoryId = directoryId;
        EditorName = directory.Name;
        EditorPurpose = directory.Purpose ?? string.Empty;
        EditorCountsAsDiary = directory.Kind == DirectoryKind.Diary;
        EditorIsLifeDiary = directory.IsLifeDiary;
        IsEditorOpen = true;
    }

    [RelayCommand]
    private void CloseEditor() => IsEditorOpen = false;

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
            // The life diary always stays a diary directory.
            existing.Kind = existing.IsLifeDiary ? DirectoryKind.Diary : kind;
            await _directories.UpdateAsync(existing).ConfigureAwait(true);
        }
        else
        {
            await _directories.CreateAsync(
                name, kind,
                EditorPurpose.Trim() is { Length: > 0 } purpose ? purpose : null)
                .ConfigureAwait(true);
        }

        IsEditorOpen = false;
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
            });
    }

    // ---- Master switch + grants ----

    [RelayCommand]
    private async Task ToggleMasterAsync()
    {
        MasterEnabled = !MasterEnabled;
        await _aiStore.SetMasterEnabledAsync(MasterEnabled).ConfigureAwait(true);
    }

    private async Task SetPermissionAsync(Guid directoryId, AiPermissionLevel level)
    {
        if (_selectedClientId is not { } clientId)
        {
            return;
        }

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
                confirmKey: "AiAccess.LifeConfirmYes");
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

    private void AskConfirm(string text, Func<Task> action, string confirmKey = "Common.Confirm")
    {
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
        DiaryDirectory directory, string badgeText, bool hasWarning,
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
        HasWarning = hasWarning;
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

    public bool HasWarning { get; }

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

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Ssh;
using Shiguang.App.Services;
using Shiguang.Core.Vault;

namespace Shiguang.App.ViewModels;

/// <summary>The sub-page the vault overlay is currently showing.</summary>
public enum VaultPage
{
    Create,
    Unlock,
    List,
    Detail,
    Edit,
    Generator,
    ChangePassword,
}

/// <summary>List filter chips: 全部 / 收藏 / 最近使用.</summary>
public enum VaultListFilter
{
    All,
    Favorites,
    Recent,
}

/// <summary>
/// The password vault's view-model (mobile shell overlay; the desktop
/// shell never constructs it). Owns the create / unlock / change-password
/// flows against <see cref="IVaultSession"/>, the in-memory decrypted
/// entry list (dropped the moment the session locks), entry CRUD through
/// the ciphertext-only repository, and the password generator. Plaintext
/// never leaves this layer: nothing here logs, and status text carries
/// counts and state only.
///
/// Threading: session state changes and the auto-lock countdown can be
/// raised off the UI thread, so their UI work marshals through the
/// synchronization context captured at construction — in the app that
/// IS the Avalonia UI context (the shells construct this view-model on
/// the UI thread), which keeps the posted timing identical to the old
/// Dispatcher.UIThread.Post calls. The captured-context pattern (shared
/// with <see cref="SshTerminalViewModel"/>) replaced the Dispatcher in
/// B4/M3: a Dispatcher belongs to whichever thread first creates it,
/// which made the lock-wipe tests fail intermittently with thread-
/// affinity errors; with no context captured (unit tests) the work
/// simply runs inline and deterministically.
/// </summary>
public sealed partial class VaultViewModel : LocalizedViewModelBase
{
    private readonly IVaultSession _session;
    private readonly IPasswordVaultRepository _repository;
    private readonly ISecureClipboardService _clipboard;
    private readonly VaultSyncCoordinator? _syncCoordinator;
    private readonly UnifiedSyncCoordinator? _unifiedSync;
    private readonly SynchronizationContext? _uiContext = SynchronizationContext.Current;

    private readonly List<VaultEntryItemViewModel> _allEntries = [];
    private CancellationTokenSource? _countdownCts;
    private int _revealVersion;
    private bool _generatorReturnToEdit;
    private Guid? _editingId;
    private string? _errorKey;
    private object?[] _errorArgs = [];

    [ObservableProperty]
    private VaultPage _page = VaultPage.Unlock;

    [ObservableProperty]
    private bool _isBusy;

    // ---- Create ----

    [ObservableProperty]
    private string _createPassword = string.Empty;

    [ObservableProperty]
    private string _createPasswordConfirm = string.Empty;

    [ObservableProperty]
    private bool _showCreatePassword;

    // ---- Unlock ----

    [ObservableProperty]
    private string _unlockPassword = string.Empty;

    [ObservableProperty]
    private bool _showUnlockPassword;

    [ObservableProperty]
    private string _unlockWaitText = string.Empty;

    // ---- List ----

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private VaultListFilter _filter = VaultListFilter.All;

    [ObservableProperty]
    private string _sessionStatusText = string.Empty;

    // ---- Detail ----

    [ObservableProperty]
    private VaultEntryItemViewModel? _selectedEntry;

    [ObservableProperty]
    private bool _showDetailPassword;

    [ObservableProperty]
    private bool _confirmingDelete;

    // ---- Edit ----

    [ObservableProperty]
    private string _editTitle = string.Empty;

    [ObservableProperty]
    private string _editUsername = string.Empty;

    [ObservableProperty]
    private string _editPassword = string.Empty;

    [ObservableProperty]
    private string _editUrl = string.Empty;

    [ObservableProperty]
    private string _editNotes = string.Empty;

    [ObservableProperty]
    private bool _editIsFavorite;

    [ObservableProperty]
    private bool _showEditPassword;

    // ---- Generator ----

    [ObservableProperty]
    private bool _generatorPassphraseMode;

    [ObservableProperty]
    private string _generatedText = string.Empty;

    [ObservableProperty]
    private double _generatorLength = 20;

    [ObservableProperty]
    private bool _generatorUppercase = true;

    [ObservableProperty]
    private bool _generatorLowercase = true;

    [ObservableProperty]
    private bool _generatorDigits = true;

    [ObservableProperty]
    private bool _generatorSymbols = true;

    [ObservableProperty]
    private double _generatorWordCount = 5;

    [ObservableProperty]
    private bool _generatorIncludeNumber = true;

    // ---- Change password ----

    [ObservableProperty]
    private string _changeCurrentPassword = string.Empty;

    [ObservableProperty]
    private string _changeNewPassword = string.Empty;

    [ObservableProperty]
    private string _changeNewPasswordConfirm = string.Empty;

    public VaultViewModel(
        IVaultSession session,
        IPasswordVaultRepository repository,
        ISecureClipboardService clipboard,
        IFuXLocalizer? localizer = null,
        VaultSyncCoordinator? syncCoordinator = null,
        UnifiedSyncCoordinator? unifiedSync = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _session = session;
        _repository = repository;
        _clipboard = clipboard;
        _syncCoordinator = syncCoordinator;
        _unifiedSync = unifiedSync;
        _session.StateChanged += OnSessionStateChanged;
        if (_syncCoordinator is not null)
        {
            _syncCoordinator.StateChanged += OnSyncCoordinatorStateChanged;
            _syncCoordinator.LocalDataChanged += OnSyncLocalDataChanged;
        }
    }

    public string ErrorMessage => _errorKey is null
        ? string.Empty
        : Localizer.GetFormatString(_errorKey, _errorArgs);

    private void SetError(string? key, params object?[] args)
    {
        _errorKey = key;
        _errorArgs = args;
        OnPropertyChanged(nameof(ErrorMessage));
    }

    protected override void OnLanguageChanged()
    {
        ApplyFilter();
        var hosts = SshHostEntries.ToList();
        SshHostEntries.Clear();
        foreach (var host in hosts)
        {
            SshHostEntries.Add(host);
        }

        base.OnLanguageChanged();
    }

    /// <summary>Short-lived confirmations (copied / saved / deleted), surfaced by the shell as a toast.</summary>
    public event Action<string>? ToastRequested;

    /// <summary>
    /// Raised when the user taps 编辑 on an ssh-host entry in the list's
    /// 服务器 section. The vault presents ssh-host entries by type but
    /// does not grow a second credential form: the shell routes to the
    /// servers surface, which owns the one host form (and is the only
    /// place connections will start, in B3).
    /// </summary>
    public event Action<Guid>? SshHostEditRequested;

    /// <summary>Jump to the single sync center (settings page) — the vault panel has no switch of its own.</summary>
    public event EventHandler? SyncCenterRequested;

    public ObservableCollection<VaultEntryItemViewModel> Entries { get; } = [];

    /// <summary>
    /// Decrypted ssh-host entries, shown in their own list section with
    /// a 服务器 type presentation. Loaded from the same ciphertext table
    /// as <see cref="Entries"/> but strictly by the ssh-host type filter
    /// and deserialized as <c>SshHostEntryPayload</c> — an ssh-host blob
    /// is never rendered as a login entry. Exists only while unlocked;
    /// dropped by the same lock wipe as everything else.
    /// </summary>
    public ObservableCollection<SshHostItemViewModel> SshHostEntries { get; } = [];

    public bool HasSshHostEntries => SshHostEntries.Count > 0;

    // ---- 我-page entry card ----

    public bool HasVault => _session.HasVault;

    public string EntryCardStatusText => !_session.HasVault
        ? Localizer.GetString("Vault.Card.None")
        : _session.IsUnlocked
            ? Localizer.GetFormatString("Vault.Card.Unlocked", _allEntries.Count)
            : Localizer.GetString("Vault.Card.Locked");

    public string EntryCardActionText => _session.HasVault
        ? Localizer.GetString("Vault.Enter")
        : Localizer.GetString("Vault.CreateTitle");

    // ---- Page visibility switches for the overlay ----

    public bool IsCreatePage => Page == VaultPage.Create;

    public bool IsUnlockPage => Page == VaultPage.Unlock;

    public bool IsListPage => Page == VaultPage.List;

    public bool IsDetailPage => Page == VaultPage.Detail;

    public bool IsEditPage => Page == VaultPage.Edit;

    public bool IsGeneratorPage => Page == VaultPage.Generator;

    public bool IsChangePasswordPage => Page == VaultPage.ChangePassword;

    public bool IsListEmpty => Page == VaultPage.List && Entries.Count == 0;

    /// <summary>立即锁定 only makes sense once unlocked; the
    /// create/unlock pages have nothing to lock.</summary>
    public bool ShowLockButton => Page is not (VaultPage.Create or VaultPage.Unlock);

    public string CreatePasswordStrengthText =>
        Localizer.GetFormatString("Vault.Strength", StrengthLabel(CreatePassword));

    public string GeneratorStrengthText =>
        Localizer.GetFormatString("Vault.Strength", StrengthLabel(GeneratedText));

    public string AllFilterBackground => Filter == VaultListFilter.All ? "#F59E0B" : "#3A3F42";

    public string AllFilterForeground => Filter == VaultListFilter.All ? "#242729" : "#9BA1A5";

    public string FavoritesFilterBackground => Filter == VaultListFilter.Favorites ? "#F59E0B" : "#3A3F42";

    public string FavoritesFilterForeground => Filter == VaultListFilter.Favorites ? "#242729" : "#9BA1A5";

    public string RecentFilterBackground => Filter == VaultListFilter.Recent ? "#F59E0B" : "#3A3F42";

    public string RecentFilterForeground => Filter == VaultListFilter.Recent ? "#242729" : "#9BA1A5";

    public string PasswordModeBackground => !GeneratorPassphraseMode ? "#F59E0B" : "#3A3F42";

    public string PasswordModeForeground => !GeneratorPassphraseMode ? "#242729" : "#9BA1A5";

    public string PassphraseModeBackground => GeneratorPassphraseMode ? "#F59E0B" : "#3A3F42";

    public string PassphraseModeForeground => GeneratorPassphraseMode ? "#242729" : "#9BA1A5";

    public string DetailPasswordText => SelectedEntry is null
        ? string.Empty
        : ShowDetailPassword ? SelectedEntry.Payload.Password : "••••••••••";

    public string DetailFavoriteGlyph => SelectedEntry?.FavoriteGlyph ?? "☆";

    public string DeleteButtonText => ConfirmingDelete
        ? Localizer.GetString("Vault.ConfirmDelete")
        : Localizer.GetString("Common.Delete");

    private string StrengthLabel(string? password)
    {
        if (string.IsNullOrEmpty(password))
        {
            return Localizer.GetString("Vault.Strength.Empty");
        }

        var key = PasswordStrength.Evaluate(password).Score switch
        {
            0 => "Vault.Strength.VeryWeak",
            1 => "Vault.Strength.Weak",
            2 => "Vault.Strength.Fair",
            3 => "Vault.Strength.Strong",
            _ => "Vault.Strength.VeryStrong",
        };
        return Localizer.GetString(key);
    }

    partial void OnPageChanged(VaultPage value)
    {
        OnPropertyChanged(nameof(IsCreatePage));
        OnPropertyChanged(nameof(IsUnlockPage));
        OnPropertyChanged(nameof(IsListPage));
        OnPropertyChanged(nameof(IsDetailPage));
        OnPropertyChanged(nameof(IsEditPage));
        OnPropertyChanged(nameof(IsGeneratorPage));
        OnPropertyChanged(nameof(IsChangePasswordPage));
        OnPropertyChanged(nameof(IsListEmpty));
        OnPropertyChanged(nameof(ShowLockButton));
        if (value != VaultPage.Detail)
        {
            // Leaving the detail page always re-masks and disarms delete.
            ShowDetailPassword = false;
            ConfirmingDelete = false;
        }
    }

    partial void OnCreatePasswordChanged(string value)
    {
        OnPropertyChanged(nameof(CreatePasswordStrengthText));
    }

    partial void OnGeneratedTextChanged(string value)
    {
        OnPropertyChanged(nameof(GeneratorStrengthText));
    }

    partial void OnSearchTextChanged(string value)
    {
        ApplyFilter();
    }

    partial void OnFilterChanged(VaultListFilter value)
    {
        OnPropertyChanged(nameof(AllFilterBackground));
        OnPropertyChanged(nameof(AllFilterForeground));
        OnPropertyChanged(nameof(FavoritesFilterBackground));
        OnPropertyChanged(nameof(FavoritesFilterForeground));
        OnPropertyChanged(nameof(RecentFilterBackground));
        OnPropertyChanged(nameof(RecentFilterForeground));
        ApplyFilter();
    }

    partial void OnSelectedEntryChanged(VaultEntryItemViewModel? value)
    {
        OnPropertyChanged(nameof(DetailPasswordText));
        OnPropertyChanged(nameof(DetailFavoriteGlyph));
    }

    partial void OnShowDetailPasswordChanged(bool value)
    {
        OnPropertyChanged(nameof(DetailPasswordText));
        if (value)
        {
            // A revealed password re-masks itself after 30 s (plan §3.7).
            var version = ++_revealVersion;
            _ = RemaskAfterDelayAsync(version);
        }
        else
        {
            _revealVersion++;
        }
    }

    private async Task RemaskAfterDelayAsync(int version)
    {
        try
        {
            await Task.Delay(ISecureClipboardService.SensitiveClearDelay);
            if (_revealVersion == version)
            {
                ShowDetailPassword = false;
            }
        }
        catch
        {
            // Best-effort housekeeping.
        }
    }

    // ---- Entry point / lifecycle ----

    /// <summary>Called by the shell every time the vault overlay opens.</summary>
    public async Task PrepareAsync()
    {
        SetError(null);
        await _session.InitializeAsync();
        if (!_session.HasVault)
        {
            Page = VaultPage.Create;
        }
        else if (_session.IsUnlocked)
        {
            await LoadEntriesAsync();
            Page = VaultPage.List;
            StartCountdown();
        }
        else
        {
            Page = VaultPage.Unlock;
        }

        RefreshEntryCard();
        await RefreshSyncStateAsync();
    }

    /// <summary>Runs <paramref name="action"/> on the captured UI
    /// context (posting when called from another thread), or inline
    /// when no context was captured — the unit-test case, where the
    /// state change must be observable synchronously.</summary>
    private void PostToUi(Action action)
    {
        if (_uiContext is not null && SynchronizationContext.Current != _uiContext)
        {
            _uiContext.Post(_ => action(), null);
        }
        else
        {
            action();
        }
    }

    private void OnSessionStateChanged(object? sender, EventArgs e)
    {
        if (!_session.IsUnlocked)
        {
            // Locked (manually, by idle/background auto-lock, or by the
            // countdown): every decrypted trace goes away with the key.
            // That is more than the entry list: an auto-lock can fire
            // while the user sits on the edit form, the generator, or
            // the change-password page, so every field that can still
            // hold plaintext — form text, generated output, master-
            // password fields, reveal toggles — is wiped too
            // (director's acceptance condition). Pure UI preferences
            // (list filter chip, generator settings) carry no content
            // and are kept.
            PostToUi(() =>
            {
                _allEntries.Clear();
                Entries.Clear();
                SshHostEntries.Clear();
                OnPropertyChanged(nameof(HasSshHostEntries));
                SelectedEntry = null;
                ShowDetailPassword = false;
                ConfirmingDelete = false;

                // Create / unlock forms (master-password plaintext).
                CreatePassword = string.Empty;
                CreatePasswordConfirm = string.Empty;
                ShowCreatePassword = false;
                UnlockPassword = string.Empty;
                ShowUnlockPassword = false;
                UnlockWaitText = string.Empty;

                // Edit form and editing state.
                _editingId = null;
                EditTitle = string.Empty;
                EditUsername = string.Empty;
                EditPassword = string.Empty;
                EditUrl = string.Empty;
                EditNotes = string.Empty;
                EditIsFavorite = false;
                ShowEditPassword = false;

                // Generator output (settings stay; they hold no secret).
                GeneratedText = string.Empty;
                _generatorReturnToEdit = false;

                // Change-master-password form.
                ChangeCurrentPassword = string.Empty;
                ChangeNewPassword = string.Empty;
                ChangeNewPasswordConfirm = string.Empty;

                // A search keyword can mirror an entry title/username.
                SearchText = string.Empty;
                WipeSyncUiState();
                SetError(null);
                IsBusy = false;

                StopCountdown();
                if (_session.HasVault)
                {
                    Page = VaultPage.Unlock;
                }

                RefreshEntryCard();
            });
        }
    }

    private void RefreshEntryCard()
    {
        OnPropertyChanged(nameof(HasVault));
        OnPropertyChanged(nameof(EntryCardStatusText));
        OnPropertyChanged(nameof(EntryCardActionText));
    }

    // ---- Create / unlock / change password ----

    [RelayCommand]
    private async Task CreateVaultAsync()
    {
        SetError(null);
        if (CreatePassword.Length < PasswordStrength.MinMasterPasswordLength)
        {
            SetError("Vault.Error.MasterShort", PasswordStrength.MinMasterPasswordLength);
            return;
        }

        if (CreatePassword != CreatePasswordConfirm)
        {
            SetError("Vault.Error.MasterMismatch");
            return;
        }

        IsBusy = true;
        try
        {
            await _session.CreateVaultAsync(CreatePassword);
            CreatePassword = string.Empty;
            CreatePasswordConfirm = string.Empty;
            await LoadEntriesAsync();
            Page = VaultPage.List;
            StartCountdown();
            RefreshEntryCard();
            ToastRequested?.Invoke(Localizer.GetString("Vault.Created"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task UnlockAsync()
    {
        SetError(null);
        UnlockWaitText = string.Empty;
        IsBusy = true;
        try
        {
            var result = await _session.UnlockAsync(UnlockPassword);
            switch (result)
            {
                case VaultUnlockResult.Success:
                    UnlockPassword = string.Empty;
                    await LoadEntriesAsync();
                    Page = VaultPage.List;
                    StartCountdown();
                    RefreshEntryCard();
                    break;
                case VaultUnlockResult.WrongPassword:
                    SetError("Vault.Error.WrongMaster");
                    break;
                case VaultUnlockResult.Throttled:
                    SetError("Vault.Error.Throttled");
                    break;
                default:
                    SetError("Vault.Error.Missing");
                    break;
            }
        }
        finally
        {
            IsBusy = false;
        }

        if (!_session.IsUnlocked && _session.Throttle.CurrentDelay > TimeSpan.Zero)
        {
            _ = RunUnlockWaitCountdownAsync();
        }
    }

    private async Task RunUnlockWaitCountdownAsync()
    {
        // Shows the remaining forced wait after throttled failures; the
        // session enforces it independently of this display.
        while (!_session.IsUnlocked)
        {
            var remaining = _session.UnlockWaitRemaining(DateTimeOffset.UtcNow);
            if (remaining <= TimeSpan.Zero)
            {
                UnlockWaitText = string.Empty;
                return;
            }

            UnlockWaitText = Localizer.GetFormatString(
                "Vault.Error.Wait",
                Math.Ceiling(remaining.TotalSeconds).ToString("0"));
            await Task.Delay(500);
        }
    }

    [RelayCommand]
    private void OpenChangePassword()
    {
        SetError(null);
        ChangeCurrentPassword = string.Empty;
        ChangeNewPassword = string.Empty;
        ChangeNewPasswordConfirm = string.Empty;
        Page = VaultPage.ChangePassword;
    }

    [RelayCommand]
    private async Task ChangeMasterPasswordAsync()
    {
        SetError(null);
        if (ChangeNewPassword.Length < PasswordStrength.MinMasterPasswordLength)
        {
            SetError("Vault.Error.NewShort", PasswordStrength.MinMasterPasswordLength);
            return;
        }

        if (ChangeNewPassword != ChangeNewPasswordConfirm)
        {
            SetError("Vault.Error.NewMismatch");
            return;
        }

        IsBusy = true;
        try
        {
            if (!await _session.ChangeMasterPasswordAsync(ChangeCurrentPassword, ChangeNewPassword))
            {
                SetError("Vault.Error.CurrentWrong");
                return;
            }

            ChangeCurrentPassword = string.Empty;
            ChangeNewPassword = string.Empty;
            ChangeNewPasswordConfirm = string.Empty;
            Page = VaultPage.List;
            _syncCoordinator?.NotifyVaultChanged();
            ToastRequested?.Invoke(Localizer.GetString("Vault.MasterChanged"));
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task LockAsync()
    {
        // Best-effort publish before locking; bounded inside the
        // coordinator so it never blocks the lock itself.
        if (_syncCoordinator is not null)
        {
            await _syncCoordinator.PublishBeforeLockAsync();
        }

        _session.Lock(); // StateChanged handler resets pages and data.
    }

    // ---- List ----

    private async Task LoadEntriesAsync()
    {
        _allEntries.Clear();
        if (!_session.IsUnlocked)
        {
            ApplyFilter();
            return;
        }

        // Login entries only in the main list: ssh-host records share
        // the table (schema v5) but their payloads are a different
        // shape — they are loaded separately below, strictly by type,
        // and presented in the 服务器 section. An ssh-host blob must
        // never be deserialized as a login payload.
        var records = await _repository.ListEntriesByTypeAsync(VaultEntryTypes.Login);
        foreach (var record in records)
        {
            try
            {
                var payload = PasswordEntryPayload.Deserialize(_session.DecryptPayload(record.CipherBlob));
                _allEntries.Add(new VaultEntryItemViewModel(record.Id, payload, record.UpdatedAt));
            }
            catch (Exception)
            {
                // A blob that no longer decrypts (corruption) is skipped
                // rather than taking the whole vault down; its content is
                // never logged.
            }
        }

        SshHostEntries.Clear();
        var hostRecords = await _repository.ListEntriesByTypeAsync(VaultEntryTypes.SshHost);
        foreach (var record in hostRecords)
        {
            try
            {
                var payload = SshHostEntryPayload.Deserialize(_session.DecryptPayload(record.CipherBlob));
                SshHostEntries.Add(new SshHostItemViewModel(record.Id, payload, record.UpdatedAt));
            }
            catch (Exception)
            {
                // Same skip-on-corruption discipline as the login list.
            }
        }

        OnPropertyChanged(nameof(HasSshHostEntries));
        ApplyFilter();
        RefreshEntryCard();
    }

    /// <summary>
    /// 编辑 on an ssh-host row: hand the entry to the servers surface
    /// (the shell closes this overlay and opens that one on the host's
    /// edit form). No connect action exists here by design — connecting
    /// is the server page's job (B3).
    /// </summary>
    [RelayCommand]
    private void OpenSshHost(SshHostItemViewModel? item)
    {
        if (item is not null)
        {
            SshHostEditRequested?.Invoke(item.Id);
        }
    }

    private void ApplyFilter()
    {
        Entries.Clear();
        IEnumerable<VaultEntryItemViewModel> query = _allEntries;
        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            var keyword = SearchText.Trim();
            query = query.Where(entry =>
                entry.Payload.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || entry.Payload.Username.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }

        query = Filter switch
        {
            VaultListFilter.Favorites => query.Where(entry => entry.IsFavorite),
            VaultListFilter.Recent => query
                .Where(entry => entry.Payload.LastUsedAt is not null)
                .OrderByDescending(entry => entry.Payload.LastUsedAt),
            _ => query,
        };

        foreach (var entry in query)
        {
            Entries.Add(entry);
        }

        OnPropertyChanged(nameof(IsListEmpty));
    }

    [RelayCommand]
    private void SetFilterAll()
    {
        Filter = VaultListFilter.All;
    }

    [RelayCommand]
    private void SetFilterFavorites()
    {
        Filter = VaultListFilter.Favorites;
    }

    [RelayCommand]
    private void SetFilterRecent()
    {
        Filter = VaultListFilter.Recent;
    }

    [RelayCommand]
    private async Task CopyEntryPasswordAsync(VaultEntryItemViewModel? item)
    {
        if (item is null || !_session.IsUnlocked)
        {
            return;
        }

        await _clipboard.CopySensitiveTextAsync(item.Payload.Password);
        await MarkUsedAsync(item);
        ToastRequested?.Invoke(Localizer.GetString("Vault.CopiedPassword"));
    }

    // ---- Detail ----

    [RelayCommand]
    private async Task OpenEntryAsync(VaultEntryItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        SelectedEntry = item;
        ShowDetailPassword = false;
        ConfirmingDelete = false;
        Page = VaultPage.Detail;
        await MarkUsedAsync(item);
    }

    [RelayCommand]
    private void BackToList()
    {
        Page = VaultPage.List;
    }

    [RelayCommand]
    private void ToggleDetailPassword()
    {
        ShowDetailPassword = !ShowDetailPassword;
        _session.Touch();
    }

    [RelayCommand]
    private async Task CopyDetailUsernameAsync()
    {
        if (SelectedEntry is not null)
        {
            await _clipboard.CopyTextAsync(SelectedEntry.Payload.Username);
            _session.Touch();
            ToastRequested?.Invoke(Localizer.GetString("Vault.CopiedUsername"));
        }
    }

    [RelayCommand]
    private async Task CopyDetailPasswordAsync()
    {
        if (SelectedEntry is not null)
        {
            await CopyEntryPasswordAsync(SelectedEntry);
        }
    }

    [RelayCommand]
    private async Task ToggleFavoriteAsync()
    {
        if (SelectedEntry is null)
        {
            return;
        }

        SelectedEntry.Payload.IsFavorite = !SelectedEntry.Payload.IsFavorite;
        await SavePayloadAsync(SelectedEntry);
        OnPropertyChanged(nameof(SelectedEntry));
        OnPropertyChanged(nameof(DetailFavoriteGlyph));
        ApplyFilter();
        ToastRequested?.Invoke(Localizer.GetString(
            SelectedEntry.Payload.IsFavorite ? "Mobile.Card.Favorited" : "Mobile.Card.Unfavorited"));
    }

    [RelayCommand]
    private async Task DeleteEntryAsync()
    {
        if (SelectedEntry is null)
        {
            return;
        }

        if (!ConfirmingDelete)
        {
            ConfirmingDelete = true;
            return;
        }

        var id = SelectedEntry.Id;
        await _repository.SoftDeleteEntryAsync(id, DateTimeOffset.UtcNow);
        _allEntries.RemoveAll(entry => entry.Id == id);
        SelectedEntry = null;
        ConfirmingDelete = false;
        ApplyFilter();
        RefreshEntryCard();
        Page = VaultPage.List;
        _syncCoordinator?.NotifyVaultChanged();
        ToastRequested?.Invoke(Localizer.GetString("Mobile.Card.Deleted"));
    }

    private async Task MarkUsedAsync(VaultEntryItemViewModel item)
    {
        _session.Touch();
        item.Payload.LastUsedAt = DateTimeOffset.UtcNow;
        await SavePayloadAsync(item);
        if (Filter == VaultListFilter.Recent)
        {
            ApplyFilter();
        }
    }

    private async Task SavePayloadAsync(VaultEntryItemViewModel item)
    {
        var existing = await _repository.GetEntryAsync(item.Id);
        var now = DateTimeOffset.UtcNow;
        var record = new PasswordEntryRecord
        {
            Id = item.Id,
            CipherBlob = _session.EncryptPayload(item.Payload.Serialize()),
            CreatedAt = existing?.CreatedAt ?? now,
            UpdatedAt = now,
        };
        await _repository.SaveEntryAsync(record);
        _syncCoordinator?.NotifyVaultChanged();
    }

    // ---- Edit ----

    [RelayCommand]
    private void OpenNewEntry()
    {
        _editingId = null;
        EditTitle = string.Empty;
        EditUsername = string.Empty;
        EditPassword = string.Empty;
        EditUrl = string.Empty;
        EditNotes = string.Empty;
        EditIsFavorite = false;
        ShowEditPassword = false;
        SetError(null);
        Page = VaultPage.Edit;
    }

    [RelayCommand]
    private void OpenEditEntry()
    {
        if (SelectedEntry is null)
        {
            return;
        }

        _editingId = SelectedEntry.Id;
        EditTitle = SelectedEntry.Payload.Title;
        EditUsername = SelectedEntry.Payload.Username;
        EditPassword = SelectedEntry.Payload.Password;
        EditUrl = SelectedEntry.Payload.Url;
        EditNotes = SelectedEntry.Payload.Notes;
        EditIsFavorite = SelectedEntry.Payload.IsFavorite;
        ShowEditPassword = false;
        SetError(null);
        Page = VaultPage.Edit;
    }

    [RelayCommand]
    private void CancelEdit()
    {
        Page = _editingId is null ? VaultPage.List : VaultPage.Detail;
    }

    [RelayCommand]
    private async Task SaveEntryAsync()
    {
        SetError(null);
        if (string.IsNullOrWhiteSpace(EditTitle) && string.IsNullOrWhiteSpace(EditUsername))
        {
            SetError("Vault.Error.NeedName");
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var isNew = _editingId is null;
        var id = _editingId ?? Guid.NewGuid();
        var existingPayload = isNew
            ? new PasswordEntryPayload()
            : _allEntries.FirstOrDefault(entry => entry.Id == id)?.Payload ?? new PasswordEntryPayload();
        var payload = new PasswordEntryPayload
        {
            Title = EditTitle.Trim(),
            Username = EditUsername.Trim(),
            Password = EditPassword,
            Url = EditUrl.Trim(),
            Notes = EditNotes,
            IsFavorite = EditIsFavorite,
            Category = existingPayload.Category,
            Tags = existingPayload.Tags,
            LastUsedAt = existingPayload.LastUsedAt,
        };

        var existingRecord = isNew ? null : await _repository.GetEntryAsync(id);
        var record = new PasswordEntryRecord
        {
            Id = id,
            CipherBlob = _session.EncryptPayload(payload.Serialize()),
            CreatedAt = existingRecord?.CreatedAt ?? now,
            UpdatedAt = now,
        };
        await _repository.SaveEntryAsync(record);
        _session.Touch();

        var item = new VaultEntryItemViewModel(id, payload, now);
        _allEntries.RemoveAll(entry => entry.Id == id);
        _allEntries.Insert(0, item);
        SelectedEntry = item;
        ApplyFilter();
        RefreshEntryCard();
        Page = VaultPage.Detail;
        _syncCoordinator?.NotifyVaultChanged();
        ToastRequested?.Invoke(Localizer.GetString("Shell.Status.Saved"));
    }

    // ---- Generator ----

    [RelayCommand]
    private void OpenGeneratorFromList()
    {
        _generatorReturnToEdit = false;
        RefreshGenerated();
        Page = VaultPage.Generator;
    }

    [RelayCommand]
    private void OpenGeneratorFromEdit()
    {
        _generatorReturnToEdit = true;
        RefreshGenerated();
        Page = VaultPage.Generator;
    }

    [RelayCommand]
    private void SetGeneratorPasswordMode()
    {
        GeneratorPassphraseMode = false;
        RefreshGenerated();
    }

    [RelayCommand]
    private void SetGeneratorPassphraseMode()
    {
        GeneratorPassphraseMode = true;
        RefreshGenerated();
    }

    [RelayCommand]
    private void RefreshGenerated()
    {
        if (!GeneratorPassphraseMode
            && !GeneratorUppercase && !GeneratorLowercase && !GeneratorDigits && !GeneratorSymbols)
        {
            // The generator refuses an empty character pool; show the
            // empty state instead of throwing inside a property setter.
            GeneratedText = string.Empty;
            OnPropertyChanged(nameof(GeneratorStrengthText));
            return;
        }

        GeneratedText = GeneratorPassphraseMode
            ? PasswordGenerator.GeneratePassphrase(
                (int)GeneratorWordCount,
                includeNumber: GeneratorIncludeNumber)
            : PasswordGenerator.GeneratePassword(
                (int)GeneratorLength,
                GeneratorUppercase,
                GeneratorLowercase,
                GeneratorDigits,
                GeneratorSymbols);
        OnPropertyChanged(nameof(GeneratorStrengthText));
    }

    [RelayCommand]
    private void UseGenerated()
    {
        if (_generatorReturnToEdit)
        {
            EditPassword = GeneratedText;
            Page = VaultPage.Edit;
        }
        else
        {
            OpenNewEntry();
            EditPassword = GeneratedText;
        }
    }

    [RelayCommand]
    private void BackFromGenerator()
    {
        Page = _generatorReturnToEdit ? VaultPage.Edit : VaultPage.List;
    }

    partial void OnGeneratorPassphraseModeChanged(bool value)
    {
        OnPropertyChanged(nameof(PasswordModeBackground));
        OnPropertyChanged(nameof(PasswordModeForeground));
        OnPropertyChanged(nameof(PassphraseModeBackground));
        OnPropertyChanged(nameof(PassphraseModeForeground));
    }

    partial void OnGeneratorLengthChanged(double value) => RefreshGeneratedIfVisible();

    partial void OnGeneratorWordCountChanged(double value) => RefreshGeneratedIfVisible();

    partial void OnGeneratorUppercaseChanged(bool value) => RefreshGeneratedIfVisible();

    partial void OnGeneratorLowercaseChanged(bool value) => RefreshGeneratedIfVisible();

    partial void OnGeneratorDigitsChanged(bool value) => RefreshGeneratedIfVisible();

    partial void OnGeneratorSymbolsChanged(bool value) => RefreshGeneratedIfVisible();

    partial void OnGeneratorIncludeNumberChanged(bool value) => RefreshGeneratedIfVisible();

    private void RefreshGeneratedIfVisible()
    {
        if (Page == VaultPage.Generator)
        {
            RefreshGenerated();
        }
    }

    // ---- Auto-lock countdown ----

    private void StartCountdown()
    {
        StopCountdown();
        var cts = new CancellationTokenSource();
        _countdownCts = cts;
        _ = RunCountdownAsync(cts.Token);
    }

    private void StopCountdown()
    {
        _countdownCts?.Cancel();
        _countdownCts = null;
        SessionStatusText = string.Empty;
    }

    private async Task RunCountdownAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested && _session.IsUnlocked)
            {
                var now = DateTimeOffset.UtcNow;
                if (_session.CheckAutoLock(now))
                {
                    return; // StateChanged handler performs the UI reset.
                }

                var remaining = _session.AutoLockAfter - (now - (_session.LastActivityAt ?? now));
                if (remaining < TimeSpan.Zero)
                {
                    remaining = TimeSpan.Zero;
                }

                var text = Localizer.GetFormatString("Vault.Session", remaining.Minutes, remaining.Seconds);
                PostToUi(() => SessionStatusText = text);
                await Task.Delay(1000, cancellationToken);
            }
        }
        catch (TaskCanceledException)
        {
            // Countdown replaced or the vault locked.
        }
    }
}

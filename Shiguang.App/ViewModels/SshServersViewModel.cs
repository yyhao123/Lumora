using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Ssh;
using Shiguang.Core.Vault;

namespace Shiguang.App.ViewModels;

/// <summary>The sub-page the servers surface is currently showing.</summary>
public enum SshServersPage
{
    /// <summary>Vault locked (or not created): NO host information is shown at all (plan D3).</summary>
    Locked,

    List,

    Edit,
}

/// <summary>
/// Host management for the SSH MVP (B2): the server list and the
/// new/edit form behind the 「我」page's 服务器 card. One view-model
/// serves both shells — the mobile shell hosts it in a full-screen
/// overlay, the desktop shell in a dialog window (plan D6).
///
/// Gating discipline (plan D3 + the vault's lock contract): everything
/// here hangs off the shared <see cref="IVaultSession"/>. Host records
/// are vault entries of type ssh-host, decrypted only while unlocked;
/// the moment the session locks, the list, the form and every other
/// plaintext field are wiped through the same StateChanged-driven
/// cleanup the vault view-model performs — no second mechanism, no
/// second password. Connecting (B3) is only INITIATED here: the
/// command raises <see cref="ConnectRequested"/> and the shell opens
/// the terminal page, whose view-model owns the whole connection
/// lifecycle — this class never touches a credential for connecting.
///
/// Threading: the lock wipe marshals through the synchronization
/// context captured at construction (the Avalonia UI context in the
/// app; inline in unit tests) — the same captured-context pattern as
/// <see cref="SshTerminalViewModel"/> and <see cref="VaultViewModel"/>,
/// adopted in B4/M3 in place of Dispatcher.UIThread.Post, whose
/// thread affinity made the lock-wipe tests fail intermittently.
/// Posted timing in the app is unchanged.
/// </summary>
public sealed partial class SshServersViewModel : ViewModelBase
{
    private readonly IVaultSession _session;
    private readonly IPasswordVaultRepository _repository;
    private readonly IFilePickerService _filePicker;
    private readonly SynchronizationContext? _uiContext = SynchronizationContext.Current;

    private Guid? _editingId;

    [ObservableProperty]
    private SshServersPage _page = SshServersPage.Locked;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    // ---- Unlock (in place, against the shared vault session) ----

    [ObservableProperty]
    private string _unlockPassword = string.Empty;

    [ObservableProperty]
    private bool _showUnlockPassword;

    // ---- Edit form ----

    [ObservableProperty]
    private string _formName = string.Empty;

    [ObservableProperty]
    private string _formHost = string.Empty;

    [ObservableProperty]
    private string _formPortText = "22";

    [ObservableProperty]
    private string _formUsername = string.Empty;

    [ObservableProperty]
    private SshAuthMethod _formAuthMethod = SshAuthMethod.Password;

    [ObservableProperty]
    private string _formPassword = string.Empty;

    [ObservableProperty]
    private bool _showFormPassword;

    [ObservableProperty]
    private string _formPrivateKey = string.Empty;

    [ObservableProperty]
    private string _formPrivateKeyPassphrase = string.Empty;

    [ObservableProperty]
    private bool _showFormPassphrase;

    [ObservableProperty]
    private string _formNotes = string.Empty;

    [ObservableProperty]
    private string _formErrorText = string.Empty;

    [ObservableProperty]
    private bool _confirmingDelete;

    public SshServersViewModel(
        IVaultSession session, IPasswordVaultRepository repository, IFilePickerService filePicker)
    {
        _session = session;
        _repository = repository;
        _filePicker = filePicker;
        _session.StateChanged += OnSessionStateChanged;
    }

    /// <summary>Short-lived confirmations (saved / deleted), surfaced by the shell as a toast.</summary>
    public event Action<string>? ToastRequested;

    /// <summary>The user asked to connect to a host. The shell opens
    /// the terminal page with this host; the connection itself (and
    /// every credential it needs) belongs to the terminal side.</summary>
    public event Action<SshHostItemViewModel>? ConnectRequested;

    public ObservableCollection<SshHostItemViewModel> Hosts { get; } = [];

    // ---- 我-page entry card ----

    public bool HasVault => _session.HasVault;

    public string EntryCardStatusText => !_session.HasVault
        ? "尚未创建保险库 · 凭据加密保存"
        : _session.IsUnlocked
            ? $"{Hosts.Count} 台主机 · 已解锁"
            : "已锁定 · 解锁保险库后管理";

    public string EntryCardActionText => "进入";

    // ---- Page switches ----

    public bool IsLockedPage => Page == SshServersPage.Locked;

    public bool IsListPage => Page == SshServersPage.List;

    public bool IsEditPage => Page == SshServersPage.Edit;

    public bool IsListEmpty => Page == SshServersPage.List && Hosts.Count == 0;

    public bool IsUnlocked => _session.IsUnlocked;

    /// <summary>What the locked page tells the user; differs when no vault exists yet.</summary>
    public string LockedGuidanceText => !_session.HasVault
        ? "还没有保险库。SSH 主机的地址与凭据都保存在密码保险库的加密条目中，请先在「密码管理器」中创建保险库，再回来添加主机。"
        : "保险库已锁定。按裁定（D3），锁定状态下不显示任何主机信息——名称、地址都不例外。输入主密码解锁后即可查看和管理主机。";

    public bool IsEditingExisting => _editingId is not null;

    public string EditPageTitle => IsEditingExisting ? "编辑主机" : "新增主机";

    public string DeleteButtonText => ConfirmingDelete ? "确认删除？" : "删除";

    // ---- Form presentation ----

    public bool IsPasswordAuth => FormAuthMethod == SshAuthMethod.Password;

    public bool IsPrivateKeyAuth => FormAuthMethod == SshAuthMethod.PrivateKey;

    public string PasswordAuthBackground => IsPasswordAuth ? "#F59E0B" : "#3A3F42";

    public string PasswordAuthForeground => IsPasswordAuth ? "#242729" : "#9BA1A5";

    public string PrivateKeyAuthBackground => IsPrivateKeyAuth ? "#F59E0B" : "#3A3F42";

    public string PrivateKeyAuthForeground => IsPrivateKeyAuth ? "#242729" : "#9BA1A5";

    /// <summary>
    /// Header-level verdict on the pasted key text (B1's inspector
    /// contract): format recognition and save-time guidance only — the
    /// real parse happens in memory at connect time (B4). The
    /// passphrase field stays fillable regardless: for OpenSSH keys the
    /// header cannot say whether the key is encrypted (review note).
    /// </summary>
    public string PrivateKeyHint
    {
        get
        {
            if (!IsPrivateKeyAuth || string.IsNullOrWhiteSpace(FormPrivateKey))
            {
                return string.Empty;
            }

            var inspection = SshPrivateKeyInspector.Inspect(FormPrivateKey);
            return inspection.Error switch
            {
                SshPrivateKeyError.UnsupportedFormat when inspection.Format == SshPrivateKeyFormat.PuTTY =>
                    "这是 PuTTY .ppk 格式，无法直接使用：请先在 PuTTYgen 里导出为 OpenSSH 格式再粘贴。",
                SshPrivateKeyError.UnsupportedFormat =>
                    "无法识别这段私钥：请粘贴 OpenSSH 或 PEM 格式的私钥文本。",
                _ => inspection.Format switch
                {
                    SshPrivateKeyFormat.OpenSsh =>
                        "OpenSSH 格式 · 是否加密无法从头部判断，如已加密请填写下方口令。",
                    SshPrivateKeyFormat.Pkcs8 =>
                        inspection.IsEncrypted == true
                            ? "PEM（PKCS#8）格式 · 已加密，请填写下方口令。"
                            : "PEM（PKCS#8）格式 · 未加密。",
                    SshPrivateKeyFormat.PemTraditional =>
                        inspection.IsEncrypted == true
                            ? "PEM 传统格式 · 已加密，请填写下方口令。"
                            : "PEM 传统格式 · 未加密。",
                    _ => string.Empty,
                },
            };
        }
    }

    partial void OnPageChanged(SshServersPage value)
    {
        OnPropertyChanged(nameof(IsLockedPage));
        OnPropertyChanged(nameof(IsListPage));
        OnPropertyChanged(nameof(IsEditPage));
        OnPropertyChanged(nameof(IsListEmpty));
    }

    partial void OnFormAuthMethodChanged(SshAuthMethod value)
    {
        OnPropertyChanged(nameof(IsPasswordAuth));
        OnPropertyChanged(nameof(IsPrivateKeyAuth));
        OnPropertyChanged(nameof(PasswordAuthBackground));
        OnPropertyChanged(nameof(PasswordAuthForeground));
        OnPropertyChanged(nameof(PrivateKeyAuthBackground));
        OnPropertyChanged(nameof(PrivateKeyAuthForeground));
        OnPropertyChanged(nameof(PrivateKeyHint));
    }

    partial void OnFormPrivateKeyChanged(string value)
    {
        OnPropertyChanged(nameof(PrivateKeyHint));
    }

    // ---- Lifecycle ----

    /// <summary>Called by the shell every time the servers surface opens.</summary>
    public async Task PrepareAsync()
    {
        ErrorMessage = string.Empty;
        await _session.InitializeAsync();
        if (_session.IsUnlocked)
        {
            await LoadHostsAsync();
            Page = SshServersPage.List;
        }
        else
        {
            Hosts.Clear();
            Page = SshServersPage.Locked;
        }

        RefreshEntryCard();
    }

    private void OnSessionStateChanged(object? sender, EventArgs e)
    {
        if (!_session.IsUnlocked)
        {
            // Locked: EVERY plaintext trace goes away with the key —
            // the decrypted host list, the edit form (which can hold a
            // password or a full private key), the in-place unlock
            // field, and the editing state. Same discipline, same
            // trigger as VaultViewModel's wipe.
            PostToUi(() =>
            {
                Hosts.Clear();
                _editingId = null;
                ClearForm();
                UnlockPassword = string.Empty;
                ShowUnlockPassword = false;
                ErrorMessage = string.Empty;
                IsBusy = false;
                Page = SshServersPage.Locked;
                RefreshEntryCard();
            });
        }
        else
        {
            PostToUi(RefreshEntryCard);
        }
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

    private void RefreshEntryCard()
    {
        OnPropertyChanged(nameof(HasVault));
        OnPropertyChanged(nameof(IsUnlocked));
        OnPropertyChanged(nameof(LockedGuidanceText));
        OnPropertyChanged(nameof(EntryCardStatusText));
        OnPropertyChanged(nameof(EntryCardActionText));
    }

    // ---- Unlock / lock ----

    [RelayCommand]
    private async Task UnlockAsync()
    {
        ErrorMessage = string.Empty;
        IsBusy = true;
        try
        {
            var result = await _session.UnlockAsync(UnlockPassword);
            switch (result)
            {
                case VaultUnlockResult.Success:
                    UnlockPassword = string.Empty;
                    await LoadHostsAsync();
                    Page = SshServersPage.List;
                    RefreshEntryCard();
                    break;
                case VaultUnlockResult.WrongPassword:
                    ErrorMessage = "主密码不正确";
                    break;
                case VaultUnlockResult.Throttled:
                    ErrorMessage = "尝试次数过多，请稍后再试";
                    break;
                default:
                    ErrorMessage = "保险库不存在";
                    break;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Lock()
    {
        _session.Lock(); // StateChanged handler resets pages and data.
    }

    // ---- List ----

    private async Task LoadHostsAsync()
    {
        Hosts.Clear();
        if (!_session.IsUnlocked)
        {
            OnPropertyChanged(nameof(IsListEmpty));
            return;
        }

        var records = await _repository.ListEntriesByTypeAsync(VaultEntryTypes.SshHost);
        foreach (var record in records)
        {
            try
            {
                var payload = SshHostEntryPayload.Deserialize(_session.DecryptPayload(record.CipherBlob));
                Hosts.Add(new SshHostItemViewModel(record.Id, payload, record.UpdatedAt));
            }
            catch (Exception)
            {
                // A blob that no longer decrypts (corruption) is skipped
                // rather than taking the whole list down; its content is
                // never logged.
            }
        }

        OnPropertyChanged(nameof(IsListEmpty));
        RefreshEntryCard();
    }

    // ---- Connect (initiation only; the terminal page owns the rest) ----

    [RelayCommand]
    private void Connect(SshHostItemViewModel? item)
    {
        if (item is null || !_session.IsUnlocked)
        {
            return;
        }

        ConnectRequested?.Invoke(item);
    }

    // ---- Edit ----

    [RelayCommand]
    private void OpenNewHost()
    {
        if (!_session.IsUnlocked)
        {
            return;
        }

        _editingId = null;
        ClearForm();
        ErrorMessage = string.Empty;
        Page = SshServersPage.Edit;
        RaiseEditPresentationChanged();
        _session.Touch();
    }

    [RelayCommand]
    private void OpenEditHost(SshHostItemViewModel? item)
    {
        if (item is null || !_session.IsUnlocked)
        {
            return;
        }

        FillForm(item);
        ErrorMessage = string.Empty;
        Page = SshServersPage.Edit;
        RaiseEditPresentationChanged();
        _session.Touch();
    }

    /// <summary>
    /// Opens the edit form for a host by id. Used by the vault's
    /// ssh-host section ("edit there, connect here" split): the vault
    /// lists the entry, this surface owns the one credential form.
    /// Returns false when the host is not in the loaded list (locked,
    /// or deleted since the vault list was built).
    /// </summary>
    public async Task<bool> EditHostByIdAsync(Guid id)
    {
        if (!_session.IsUnlocked)
        {
            return false;
        }

        if (Hosts.All(host => host.Id != id))
        {
            await LoadHostsAsync();
        }

        var item = Hosts.FirstOrDefault(host => host.Id == id);
        if (item is null)
        {
            return false;
        }

        FillForm(item);
        ErrorMessage = string.Empty;
        Page = SshServersPage.Edit;
        RaiseEditPresentationChanged();
        return true;
    }

    private void FillForm(SshHostItemViewModel item)
    {
        _editingId = item.Id;
        FormName = item.Payload.Name;
        FormHost = item.Payload.Host;
        FormPortText = item.Payload.Port.ToString();
        FormUsername = item.Payload.Username;
        FormAuthMethod = item.Payload.AuthMethod;
        FormPassword = item.Payload.Password;
        FormPrivateKey = item.Payload.PrivateKey;
        FormPrivateKeyPassphrase = item.Payload.PrivateKeyPassphrase;
        FormNotes = item.Payload.Notes;
        FormErrorText = string.Empty;
        ConfirmingDelete = false;
        ShowFormPassword = false;
        ShowFormPassphrase = false;
    }

    private void ClearForm()
    {
        FormName = string.Empty;
        FormHost = string.Empty;
        FormPortText = "22";
        FormUsername = string.Empty;
        FormAuthMethod = SshAuthMethod.Password;
        FormPassword = string.Empty;
        FormPrivateKey = string.Empty;
        FormPrivateKeyPassphrase = string.Empty;
        FormNotes = string.Empty;
        FormErrorText = string.Empty;
        ConfirmingDelete = false;
        ShowFormPassword = false;
        ShowFormPassphrase = false;
    }

    private void RaiseEditPresentationChanged()
    {
        OnPropertyChanged(nameof(IsEditingExisting));
        OnPropertyChanged(nameof(EditPageTitle));
        OnPropertyChanged(nameof(DeleteButtonText));
    }

    /// <summary>
    /// D4's second import path (B4): pick a key file and read its
    /// text into the form, alongside paste. The content lands in the
    /// same <see cref="FormPrivateKey"/> field a paste would, so it
    /// gets exactly the same treatment from there on — the header
    /// hint updates live, and the save path's inspector gate is what
    /// decides whether it may enter the encrypted payload (an
    /// unsupported file is shown and explained, never silently
    /// stored). The source file is read through the storage
    /// provider (Android content:// safe) and never copied anywhere;
    /// only the form field — and later the vault blob — holds it.
    /// </summary>
    [RelayCommand]
    private async Task ImportPrivateKeyFileAsync()
    {
        if (!_session.IsUnlocked)
        {
            return;
        }

        PickedFileContent? picked;
        try
        {
            picked = await _filePicker.PickFileContentAsync(
                new FilePickerRequest("导入私钥", ["*.*", "*.pem", "*.key"], "私钥文件"));
        }
        catch (Exception)
        {
            // The picker service throws on read failure by contract;
            // the content is never logged, only the fact surfaces.
            FormErrorText = "读取所选文件失败，请重试或改用粘贴。";
            return;
        }

        if (picked is null)
        {
            return; // Picker cancelled: leave the form exactly as it was.
        }

        // Key armor is ASCII; decoding as UTF-8 is lossless for any
        // real key file, and non-key bytes degrade to text the
        // inspector will reject with guidance at save time.
        var text = Encoding.UTF8.GetString(picked.Bytes);
        if (string.IsNullOrWhiteSpace(text))
        {
            FormErrorText = "所选文件没有可用的私钥内容。";
            return;
        }

        FormErrorText = string.Empty;
        FormPrivateKey = text;
        _session.Touch();
    }

    [RelayCommand]
    private void SetPasswordAuth()
    {
        FormAuthMethod = SshAuthMethod.Password;
    }

    [RelayCommand]
    private void SetPrivateKeyAuth()
    {
        FormAuthMethod = SshAuthMethod.PrivateKey;
    }

    [RelayCommand]
    private void BackToList()
    {
        ClearForm();
        _editingId = null;
        Page = SshServersPage.List;
    }

    [RelayCommand]
    private async Task SaveHostAsync()
    {
        FormErrorText = string.Empty;
        if (!_session.IsUnlocked)
        {
            Page = SshServersPage.Locked;
            return;
        }

        var portParsed = int.TryParse(FormPortText.Trim(), out var port);
        var payload = new SshHostEntryPayload
        {
            Name = FormName.Trim(),
            Host = FormHost.Trim(),
            Port = portParsed ? port : 0,
            Username = FormUsername.Trim(),
            AuthMethod = FormAuthMethod,
            Password = FormPassword,
            PrivateKey = FormPrivateKey,
            PrivateKeyPassphrase = FormPrivateKeyPassphrase,
            Notes = FormNotes,
        };

        var errors = new List<string>();
        if (!portParsed)
        {
            errors.Add("端口必须是数字。");
        }

        errors.AddRange(payload.Validate().Select(TranslateValidationError));

        if (payload.AuthMethod == SshAuthMethod.PrivateKey)
        {
            // Header-level contract from B1: a key the inspector already
            // rejects (PuTTY, garbage) must not be saved as if usable.
            var inspection = SshPrivateKeyInspector.Inspect(payload.PrivateKey);
            if (inspection.Error == SshPrivateKeyError.UnsupportedFormat)
            {
                errors.Add(inspection.Format == SshPrivateKeyFormat.PuTTY
                    ? "私钥是 PuTTY .ppk 格式，无法使用：请先导出为 OpenSSH 格式。"
                    : "私钥格式不受支持：请粘贴 OpenSSH 或 PEM 格式的私钥文本。");
            }
        }

        if (errors.Count > 0)
        {
            FormErrorText = string.Join("\n", errors.Distinct());
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var isNew = _editingId is null;
        var id = _editingId ?? Guid.NewGuid();
        var existingRecord = isNew ? null : await _repository.GetEntryAsync(id);
        var record = new PasswordEntryRecord
        {
            Id = id,
            EntryType = VaultEntryTypes.SshHost,
            CipherBlob = _session.EncryptPayload(payload.Serialize()),
            CreatedAt = existingRecord?.CreatedAt ?? now,
            UpdatedAt = now,
        };
        await _repository.SaveEntryAsync(record);
        _session.Touch();

        RemoveHost(id);
        Hosts.Insert(0, new SshHostItemViewModel(id, payload, now));
        OnPropertyChanged(nameof(IsListEmpty));
        ClearForm();
        _editingId = null;
        RefreshEntryCard();
        Page = SshServersPage.List;
        ToastRequested?.Invoke("主机已保存");
    }

    /// <summary>
    /// The payload's Validate() speaks the data layer's English; the
    /// form shows the app's Chinese. Mapping lives here so Core stays
    /// language-agnostic.
    /// </summary>
    private static string TranslateValidationError(string error)
    {
        return error switch
        {
            "Name is required." => "请填写名称。",
            "Host is required." => "请填写主机地址。",
            "Host must not contain whitespace." => "主机地址不能包含空格。",
            "Port must be between 1 and 65535." => "端口必须在 1–65535 之间。",
            "Username is required." => "请填写用户名。",
            "Password is required for password authentication." => "密码认证必须填写密码。",
            "Private key is required for private-key authentication." => "私钥认证必须粘贴私钥。",
            "Unknown authentication method." => "未知的认证方式。",
            _ => error,
        };
    }

    [RelayCommand]
    private async Task DeleteHostAsync()
    {
        if (_editingId is not { } id)
        {
            return;
        }

        if (!ConfirmingDelete)
        {
            ConfirmingDelete = true;
            OnPropertyChanged(nameof(DeleteButtonText));
            return;
        }

        await _repository.SoftDeleteEntryAsync(id, DateTimeOffset.UtcNow);
        RemoveHost(id);
        OnPropertyChanged(nameof(IsListEmpty));
        ClearForm();
        _editingId = null;
        RefreshEntryCard();
        Page = SshServersPage.List;
        ToastRequested?.Invoke("主机已删除");
    }

    partial void OnConfirmingDeleteChanged(bool value)
    {
        OnPropertyChanged(nameof(DeleteButtonText));
    }

    private void RemoveHost(Guid id)
    {
        for (var i = Hosts.Count - 1; i >= 0; i--)
        {
            if (Hosts[i].Id == id)
            {
                Hosts.RemoveAt(i);
            }
        }
    }
}

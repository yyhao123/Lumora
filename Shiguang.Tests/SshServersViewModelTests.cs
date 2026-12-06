using Shiguang.App.ViewModels;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Ssh;
using Shiguang.Core.Vault;

namespace Shiguang.Tests;

/// <summary>
/// SSH MVP B2, host management: the servers view-model's gating
/// discipline (D3 — locked means NO host information, and locking
/// wipes every plaintext field through the session's StateChanged,
/// exactly like the vault), CRUD round-trips through the ciphertext
/// repository, form validation including the B1 private-key header
/// contract, and the vault list's by-type presentation of ssh-host
/// entries (never rendered as logins).
/// </summary>
public sealed class SshServersViewModelTests
{
    private const string OpenSshKey =
        "-----BEGIN OPENSSH PRIVATE KEY-----\n" +
        "b3BlbnNzaC1rZXktdjEAAAAABG5vbmUAAAAEbm9uZQAAAAAAAAABAAAAMwAAAAtzc2gtZW\n" +
        "-----END OPENSSH PRIVATE KEY-----";

    private const string PuttyKey =
        "PuTTY-User-Key-File-2: ssh-ed25519\n" +
        "Encryption: none\n" +
        "Comment: imported-openssh-key\n" +
        "Public-Lines: 2\n" +
        "AAAA\n" +
        "Private-Lines: 1\n" +
        "AAAA\n" +
        "Private-MAC: 0000";

    private sealed class FakeVaultSession : IVaultSession
    {
        public bool HasVault { get; set; } = true;

        public bool IsUnlocked { get; set; }

        public UnlockThrottle Throttle { get; } = new();

        public TimeSpan AutoLockAfter { get; set; } = TimeSpan.FromMinutes(5);

        public TimeSpan BackgroundLockAfter { get; set; } = TimeSpan.FromMinutes(1);

        public DateTimeOffset? LastActivityAt => null;

        public event EventHandler? StateChanged;

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task CreateVaultAsync(string masterPassword, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<VaultUnlockResult> UnlockAsync(string masterPassword, CancellationToken cancellationToken = default)
        {
            IsUnlocked = true;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(VaultUnlockResult.Success);
        }

        public TimeSpan UnlockWaitRemaining(DateTimeOffset now) => TimeSpan.Zero;

        public Task<bool> ChangeMasterPasswordAsync(
            string currentMasterPassword,
            string newMasterPassword,
            CancellationToken cancellationToken = default) => Task.FromResult(true);

        public void Lock()
        {
            IsUnlocked = false;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Touch(DateTimeOffset? now = null)
        {
        }

        public bool CheckAutoLock(DateTimeOffset now) => false;

        public void NotifyBackgrounded(DateTimeOffset now)
        {
        }

        public bool CheckForegrounded(DateTimeOffset now) => false;

        public byte[] EncryptPayload(ReadOnlySpan<byte> plaintext) => plaintext.ToArray();

        public byte[] DecryptPayload(ReadOnlySpan<byte> blob) => blob.ToArray();
    }

    private sealed class InMemoryVaultRepository : IPasswordVaultRepository
    {
        public Dictionary<Guid, PasswordEntryRecord> Records { get; } = [];

        public Task<PasswordVaultMetaRecord?> GetMetaAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<PasswordVaultMetaRecord?>(null);

        public Task SaveMetaAsync(PasswordVaultMetaRecord meta, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<PasswordEntryRecord>> ListEntriesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PasswordEntryRecord>>(
                Records.Values.Where(record => record.DeletedAt is null).ToList());

        public Task<IReadOnlyList<PasswordEntryRecord>> ListEntriesByTypeAsync(string entryType, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PasswordEntryRecord>>(
                Records.Values
                    .Where(record => record.DeletedAt is null && record.EntryType == entryType)
                    .ToList());

        public Task<PasswordEntryRecord?> GetEntryAsync(Guid id, CancellationToken cancellationToken = default)
            => Task.FromResult(Records.GetValueOrDefault(id));

        public Task SaveEntryAsync(PasswordEntryRecord entry, CancellationToken cancellationToken = default)
        {
            Records[entry.Id] = entry;
            return Task.CompletedTask;
        }

        public Task SoftDeleteEntryAsync(Guid id, DateTimeOffset deletedAt, CancellationToken cancellationToken = default)
        {
            if (Records.TryGetValue(id, out var record))
            {
                record.DeletedAt = deletedAt;
            }

            return Task.CompletedTask;
        }
    }

    private sealed class FakeSecureClipboardService : ISecureClipboardService
    {
        public Task CopySensitiveTextAsync(string text, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task CopyTextAsync(string text, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private static PasswordEntryRecord SeedHost(
        InMemoryVaultRepository repository,
        FakeVaultSession session,
        SshHostEntryPayload payload)
    {
        var record = new PasswordEntryRecord
        {
            Id = Guid.NewGuid(),
            EntryType = VaultEntryTypes.SshHost,
            CipherBlob = session.EncryptPayload(payload.Serialize()),
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        repository.Records[record.Id] = record;
        return record;
    }

    private static SshHostEntryPayload SamplePayload() => new()
    {
        Name = "Orange Pi 家里",
        Host = "10.0.0.29",
        Port = 22,
        Username = "leon",
        AuthMethod = SshAuthMethod.Password,
        Password = "host-secret",
    };

    [Fact]
    public async Task Prepare_WhenLocked_ShowsLockedPage_AndNoHostInformation()
    {
        var session = new FakeVaultSession { IsUnlocked = false };
        var repository = new InMemoryVaultRepository();
        SeedHost(repository, session, SamplePayload());
        var viewModel = new SshServersViewModel(session, repository, new FakeFilePickerService());

        await viewModel.PrepareAsync();

        // D3: the record exists in the store, but a locked session must
        // not surface even its existence on this page.
        Assert.Equal(SshServersPage.Locked, viewModel.Page);
        Assert.True(viewModel.IsLockedPage);
        Assert.Empty(viewModel.Hosts);
    }

    [Fact]
    public async Task Unlock_LoadsOnlySshHosts_LoginEntriesStayOut()
    {
        var session = new FakeVaultSession { IsUnlocked = false };
        var repository = new InMemoryVaultRepository();
        SeedHost(repository, session, SamplePayload());
        var loginRecord = new PasswordEntryRecord
        {
            Id = Guid.NewGuid(),
            EntryType = VaultEntryTypes.Login,
            CipherBlob = session.EncryptPayload(new PasswordEntryPayload { Title = "GitHub" }.Serialize()),
        };
        repository.Records[loginRecord.Id] = loginRecord;
        var viewModel = new SshServersViewModel(session, repository, new FakeFilePickerService());
        await viewModel.PrepareAsync();

        viewModel.UnlockPassword = "master";
        await viewModel.UnlockCommand.ExecuteAsync(null);

        Assert.Equal(SshServersPage.List, viewModel.Page);
        var host = Assert.Single(viewModel.Hosts);
        Assert.Equal("Orange Pi 家里", host.Name);
        Assert.Equal("leon@10.0.0.29:22", host.AddressText);
        Assert.Equal("密码", host.AuthMethodLabel);
        Assert.Contains("1 台主机", viewModel.EntryCardStatusText);
    }

    [Fact]
    public async Task SaveNewHost_PasswordAuth_RoundTripsThroughRepository()
    {
        var session = new FakeVaultSession { IsUnlocked = true };
        var repository = new InMemoryVaultRepository();
        var viewModel = new SshServersViewModel(session, repository, new FakeFilePickerService());
        await viewModel.PrepareAsync();

        viewModel.OpenNewHostCommand.Execute(null);
        viewModel.FormName = "VPS 甲";
        viewModel.FormHost = "203.0.113.7";
        viewModel.FormPortText = "2222";
        viewModel.FormUsername = "root";
        viewModel.FormPassword = "vps-secret";
        await viewModel.SaveHostCommand.ExecuteAsync(null);

        Assert.Equal(SshServersPage.List, viewModel.Page);
        var item = Assert.Single(viewModel.Hosts);
        Assert.Equal("root@203.0.113.7:2222", item.AddressText);

        var record = Assert.Single(repository.Records.Values);
        Assert.Equal(VaultEntryTypes.SshHost, record.EntryType);
        var stored = SshHostEntryPayload.Deserialize(session.DecryptPayload(record.CipherBlob));
        Assert.Equal("VPS 甲", stored.Name);
        Assert.Equal("vps-secret", stored.Password);
        Assert.Equal(2222, stored.Port);
    }

    [Fact]
    public async Task SaveNewHost_PrivateKeyAuth_StoresKeyAndPassphraseVerbatim()
    {
        var session = new FakeVaultSession { IsUnlocked = true };
        var repository = new InMemoryVaultRepository();
        var viewModel = new SshServersViewModel(session, repository, new FakeFilePickerService());
        await viewModel.PrepareAsync();

        viewModel.OpenNewHostCommand.Execute(null);
        viewModel.FormName = "密钥机";
        viewModel.FormHost = "keys.example.com";
        viewModel.FormPortText = "22";
        viewModel.FormUsername = "deploy";
        viewModel.SetPrivateKeyAuthCommand.Execute(null);
        viewModel.FormPrivateKey = OpenSshKey;
        viewModel.FormPrivateKeyPassphrase = "key-pass";
        await viewModel.SaveHostCommand.ExecuteAsync(null);

        Assert.Equal(SshServersPage.List, viewModel.Page);
        var record = Assert.Single(repository.Records.Values);
        var stored = SshHostEntryPayload.Deserialize(session.DecryptPayload(record.CipherBlob));
        Assert.Equal(SshAuthMethod.PrivateKey, stored.AuthMethod);
        Assert.Equal(OpenSshKey, stored.PrivateKey);
        Assert.Equal("key-pass", stored.PrivateKeyPassphrase);
        Assert.Equal("私钥", Assert.Single(viewModel.Hosts).AuthMethodLabel);
    }

    [Fact]
    public async Task SaveHost_ValidationErrors_BlockTheSave()
    {
        var session = new FakeVaultSession { IsUnlocked = true };
        var repository = new InMemoryVaultRepository();
        var viewModel = new SshServersViewModel(session, repository, new FakeFilePickerService());
        await viewModel.PrepareAsync();

        viewModel.OpenNewHostCommand.Execute(null);
        viewModel.FormPortText = "99999";
        await viewModel.SaveHostCommand.ExecuteAsync(null);

        Assert.Equal(SshServersPage.Edit, viewModel.Page);
        Assert.Contains("名称", viewModel.FormErrorText);
        Assert.Contains("端口", viewModel.FormErrorText);
        Assert.Contains("密码", viewModel.FormErrorText);
        Assert.Empty(repository.Records);
    }

    [Fact]
    public async Task SaveHost_PuttyKey_IsRejectedWithExportGuidance()
    {
        var session = new FakeVaultSession { IsUnlocked = true };
        var repository = new InMemoryVaultRepository();
        var viewModel = new SshServersViewModel(session, repository, new FakeFilePickerService());
        await viewModel.PrepareAsync();

        viewModel.OpenNewHostCommand.Execute(null);
        viewModel.FormName = "旧机";
        viewModel.FormHost = "old.example.com";
        viewModel.FormUsername = "leon";
        viewModel.SetPrivateKeyAuthCommand.Execute(null);
        viewModel.FormPrivateKey = PuttyKey;

        // The live hint already names the problem before saving.
        Assert.Contains("PuTTY", viewModel.PrivateKeyHint);

        await viewModel.SaveHostCommand.ExecuteAsync(null);

        Assert.Equal(SshServersPage.Edit, viewModel.Page);
        Assert.Contains("PuTTY", viewModel.FormErrorText);
        Assert.Contains("OpenSSH", viewModel.FormErrorText);
        Assert.Empty(repository.Records);
    }

    [Fact]
    public void PrivateKeyHint_RecognizesOpenSshHeader_AndKeepsPassphraseFillable()
    {
        var session = new FakeVaultSession { IsUnlocked = true };
        var viewModel = new SshServersViewModel(session, new InMemoryVaultRepository(), new FakeFilePickerService());

        viewModel.SetPrivateKeyAuthCommand.Execute(null);
        viewModel.FormPrivateKey = OpenSshKey;

        // OpenSSH headers cannot prove encryption (B1 contract), so the
        // hint says exactly that instead of hiding the passphrase field.
        Assert.Contains("OpenSSH", viewModel.PrivateKeyHint);
        Assert.Contains("口令", viewModel.PrivateKeyHint);
    }

    [Fact]
    public async Task EditHost_UpdatesTheStoredPayload()
    {
        var session = new FakeVaultSession { IsUnlocked = true };
        var repository = new InMemoryVaultRepository();
        var seeded = SeedHost(repository, session, SamplePayload());
        var viewModel = new SshServersViewModel(session, repository, new FakeFilePickerService());
        await viewModel.PrepareAsync();

        viewModel.OpenEditHostCommand.Execute(Assert.Single(viewModel.Hosts));
        Assert.True(viewModel.IsEditingExisting);
        viewModel.FormName = "改名后的 Pi";
        viewModel.FormPortText = "2200";
        await viewModel.SaveHostCommand.ExecuteAsync(null);

        var stored = SshHostEntryPayload.Deserialize(
            session.DecryptPayload(repository.Records[seeded.Id].CipherBlob));
        Assert.Equal("改名后的 Pi", stored.Name);
        Assert.Equal(2200, stored.Port);
        Assert.Equal(seeded.CreatedAt, repository.Records[seeded.Id].CreatedAt);
    }

    [Fact]
    public async Task DeleteHost_TwoStep_SoftDeletes()
    {
        var session = new FakeVaultSession { IsUnlocked = true };
        var repository = new InMemoryVaultRepository();
        var seeded = SeedHost(repository, session, SamplePayload());
        var viewModel = new SshServersViewModel(session, repository, new FakeFilePickerService());
        await viewModel.PrepareAsync();
        viewModel.OpenEditHostCommand.Execute(Assert.Single(viewModel.Hosts));

        // First tap only arms the confirmation.
        await viewModel.DeleteHostCommand.ExecuteAsync(null);
        Assert.True(viewModel.ConfirmingDelete);
        Assert.Null(repository.Records[seeded.Id].DeletedAt);
        Assert.Single(viewModel.Hosts);

        await viewModel.DeleteHostCommand.ExecuteAsync(null);
        Assert.NotNull(repository.Records[seeded.Id].DeletedAt);
        Assert.Empty(viewModel.Hosts);
        Assert.Equal(SshServersPage.List, viewModel.Page);
    }

    [Fact]
    public async Task Lock_ClearsHostsAndEveryFormField()
    {
        var session = new FakeVaultSession { IsUnlocked = true };
        var repository = new InMemoryVaultRepository();
        SeedHost(repository, session, SamplePayload());
        var viewModel = new SshServersViewModel(session, repository, new FakeFilePickerService());
        await viewModel.PrepareAsync();
        Assert.Single(viewModel.Hosts);

        // Worst case: auto-lock lands while the edit form holds a
        // password and a full private key.
        viewModel.OpenEditHostCommand.Execute(Assert.Single(viewModel.Hosts));
        viewModel.SetPrivateKeyAuthCommand.Execute(null);
        viewModel.FormPrivateKey = OpenSshKey;
        viewModel.FormPrivateKeyPassphrase = "key-pass";
        viewModel.UnlockPassword = "master";

        session.Lock();
        // The lock wipe already ran inline: since B4/M3 the VMs
        // marshal through the construction-captured synchronization
        // context (null on a test thread), not Dispatcher.UIThread.

        Assert.Equal(SshServersPage.Locked, viewModel.Page);
        Assert.Empty(viewModel.Hosts);
        Assert.Equal(string.Empty, viewModel.FormName);
        Assert.Equal(string.Empty, viewModel.FormHost);
        Assert.Equal(string.Empty, viewModel.FormUsername);
        Assert.Equal(string.Empty, viewModel.FormPassword);
        Assert.Equal(string.Empty, viewModel.FormPrivateKey);
        Assert.Equal(string.Empty, viewModel.FormPrivateKeyPassphrase);
        Assert.Equal(string.Empty, viewModel.FormNotes);
        Assert.Equal(string.Empty, viewModel.UnlockPassword);
        Assert.False(viewModel.IsEditingExisting);
    }

    [Fact]
    public async Task EditHostById_OpensTheFormForTheVaultRoute()
    {
        var session = new FakeVaultSession { IsUnlocked = true };
        var repository = new InMemoryVaultRepository();
        var seeded = SeedHost(repository, session, SamplePayload());
        var viewModel = new SshServersViewModel(session, repository, new FakeFilePickerService());
        await viewModel.PrepareAsync();

        Assert.True(await viewModel.EditHostByIdAsync(seeded.Id));
        Assert.Equal(SshServersPage.Edit, viewModel.Page);
        Assert.Equal("Orange Pi 家里", viewModel.FormName);

        Assert.False(await viewModel.EditHostByIdAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Vault_PresentsSshHostsByType_NeverAsLogins()
    {
        var session = new FakeVaultSession { IsUnlocked = true };
        var repository = new InMemoryVaultRepository();
        SeedHost(repository, session, SamplePayload());
        var loginRecord = new PasswordEntryRecord
        {
            Id = Guid.NewGuid(),
            EntryType = VaultEntryTypes.Login,
            CipherBlob = session.EncryptPayload(
                new PasswordEntryPayload { Title = "GitHub", Username = "yyhao123" }.Serialize()),
        };
        repository.Records[loginRecord.Id] = loginRecord;
        var vault = new VaultViewModel(session, repository, new FakeSecureClipboardService());

        await vault.PrepareAsync();

        // The login list holds ONLY the login; the ssh-host blob was
        // deserialized as its own payload type into its own section.
        var login = Assert.Single(vault.Entries);
        Assert.Equal("GitHub", login.Payload.Title);
        var host = Assert.Single(vault.SshHostEntries);
        Assert.Equal("leon@10.0.0.29:22", host.AddressText);
        Assert.True(vault.HasSshHostEntries);

        // 编辑 raises the routing event with the entry id — and there is
        // no connect surface in the vault at all.
        Guid? routed = null;
        vault.SshHostEditRequested += id => routed = id;
        vault.OpenSshHostCommand.Execute(host);
        Assert.Equal(host.Id, routed);

        // Locking wipes the section with everything else (inline in
        // tests since the B4/M3 context migration — no queue to pump).
        session.Lock();
        Assert.Empty(vault.SshHostEntries);
        Assert.False(vault.HasSshHostEntries);
    }

    [Fact]
    public async Task ImportPrivateKeyFile_FillsTheFormField_LikeAPaste()
    {
        var session = new FakeVaultSession { IsUnlocked = true };
        var repository = new InMemoryVaultRepository();
        var picker = new FakeFilePickerService
        {
            PickedContent = new PickedFileContent(
                "id_ed25519", System.Text.Encoding.UTF8.GetBytes(OpenSshKey)),
        };
        var viewModel = new SshServersViewModel(session, repository, picker);
        await viewModel.PrepareAsync();
        viewModel.OpenNewHostCommand.Execute(null);
        viewModel.SetPrivateKeyAuthCommand.Execute(null);

        await viewModel.ImportPrivateKeyFileCommand.ExecuteAsync(null);

        // The imported text lands in the same field a paste would,
        // so the live header hint and the save-time inspector gate
        // treat both paths identically (D4).
        Assert.Equal(OpenSshKey, viewModel.FormPrivateKey);
        Assert.NotNull(picker.LastContentRequest);
        Assert.Equal(string.Empty, viewModel.FormErrorText);

        // B4 review M2: the request carries its own file-type label
        // — the desktop dialog must present this picker as a key
        // picker ("私钥文件"), not wear the shared service's old
        // hardcoded "Images".
        Assert.Equal("私钥文件", picker.LastContentRequest.FileTypeLabel);
        Assert.Equal("导入私钥", picker.LastContentRequest.Title);
    }

    [Fact]
    public async Task ImportPrivateKeyFile_Cancelled_LeavesTheFormUntouched()
    {
        var session = new FakeVaultSession { IsUnlocked = true };
        var repository = new InMemoryVaultRepository();
        var picker = new FakeFilePickerService(); // PickedContent null = cancelled
        var viewModel = new SshServersViewModel(session, repository, picker);
        await viewModel.PrepareAsync();
        viewModel.OpenNewHostCommand.Execute(null);
        viewModel.SetPrivateKeyAuthCommand.Execute(null);
        viewModel.FormPrivateKey = "pasted-earlier";

        await viewModel.ImportPrivateKeyFileCommand.ExecuteAsync(null);

        Assert.Equal("pasted-earlier", viewModel.FormPrivateKey);
    }

    [Fact]
    public async Task ImportPrivateKeyFile_EmptyFile_ReportsAndKeepsExistingContent()
    {
        var session = new FakeVaultSession { IsUnlocked = true };
        var repository = new InMemoryVaultRepository();
        var picker = new FakeFilePickerService
        {
            PickedContent = new PickedFileContent("empty.pem", []),
        };
        var viewModel = new SshServersViewModel(session, repository, picker);
        await viewModel.PrepareAsync();
        viewModel.OpenNewHostCommand.Execute(null);
        viewModel.SetPrivateKeyAuthCommand.Execute(null);
        viewModel.FormPrivateKey = "pasted-earlier";

        await viewModel.ImportPrivateKeyFileCommand.ExecuteAsync(null);

        Assert.Equal("pasted-earlier", viewModel.FormPrivateKey);
        Assert.Contains("没有可用的私钥内容", viewModel.FormErrorText);
    }

    [Fact]
    public async Task ImportPrivateKeyFile_ImportedPuTTYKey_IsStillBlockedAtSaveByTheInspectorGate()
    {
        // Import fills the field like a paste; it does NOT bypass the
        // save-time gate — a .ppk file imports as text and is then
        // refused at save with the export guidance, exactly as if it
        // had been pasted.
        var session = new FakeVaultSession { IsUnlocked = true };
        var repository = new InMemoryVaultRepository();
        var picker = new FakeFilePickerService
        {
            PickedContent = new PickedFileContent(
                "key.ppk", System.Text.Encoding.UTF8.GetBytes(PuttyKey)),
        };
        var viewModel = new SshServersViewModel(session, repository, picker);
        await viewModel.PrepareAsync();
        viewModel.OpenNewHostCommand.Execute(null);
        viewModel.SetPrivateKeyAuthCommand.Execute(null);
        await viewModel.ImportPrivateKeyFileCommand.ExecuteAsync(null);
        viewModel.FormName = "PuTTY 机";
        viewModel.FormHost = "ppk.example.com";
        viewModel.FormUsername = "leon";

        await viewModel.SaveHostCommand.ExecuteAsync(null);

        Assert.Equal(SshServersPage.Edit, viewModel.Page);
        Assert.Contains("PuTTY", viewModel.FormErrorText);
        Assert.Empty(repository.Records);
    }
}

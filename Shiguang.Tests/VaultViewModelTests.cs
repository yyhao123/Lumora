using Shiguang.App.ViewModels;
using Shiguang.Core.Entities;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;

namespace Shiguang.Tests;

/// <summary>
/// VaultViewModel lock behavior. The director's acceptance condition:
/// when the session locks (manually or via auto-lock, possibly while
/// the user sits on the edit / generator / change-password page),
/// EVERY field that can hold plaintext must be wiped — not just the
/// entry list. The session's own key-zeroing path (IVaultSession.Lock)
/// must stay the single lock entry point.
/// </summary>
public sealed class VaultViewModelTests
{
    private sealed class FakeVaultSession : IVaultSession
    {
        public bool HasVault { get; set; }

        public bool IsUnlocked { get; set; }

        public int LockCallCount { get; private set; }

        public UnlockThrottle Throttle { get; } = new();

        public TimeSpan AutoLockAfter { get; set; } = TimeSpan.FromMinutes(5);

        public TimeSpan BackgroundLockAfter { get; set; } = TimeSpan.FromMinutes(1);

        public DateTimeOffset? LastActivityAt => null;

        public event EventHandler? StateChanged;

        public Task InitializeAsync(CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task CreateVaultAsync(string masterPassword, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task<VaultUnlockResult> UnlockAsync(string masterPassword, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(VaultUnlockResult.Success);
        }

        public TimeSpan UnlockWaitRemaining(DateTimeOffset now)
        {
            return TimeSpan.Zero;
        }

        public Task<bool> ChangeMasterPasswordAsync(
            string currentMasterPassword,
            string newMasterPassword,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(true);
        }

        public void Lock()
        {
            // Stands in for the real session's key zeroing: the VM must
            // keep routing through here, and the state change it raises
            // is what drives the VM-side plaintext wipe.
            LockCallCount++;
            IsUnlocked = false;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Touch(DateTimeOffset? now = null)
        {
        }

        public bool CheckAutoLock(DateTimeOffset now)
        {
            return false;
        }

        public void NotifyBackgrounded(DateTimeOffset now)
        {
        }

        public bool CheckForegrounded(DateTimeOffset now)
        {
            return false;
        }

        public byte[] EncryptPayload(ReadOnlySpan<byte> plaintext)
        {
            return plaintext.ToArray();
        }

        public byte[] DecryptPayload(ReadOnlySpan<byte> blob)
        {
            return blob.ToArray();
        }
    }

    private sealed class FakePasswordVaultRepository : IPasswordVaultRepository
    {
        public Task<PasswordVaultMetaRecord?> GetMetaAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult<PasswordVaultMetaRecord?>(null);
        }

        public Task SaveMetaAsync(PasswordVaultMetaRecord meta, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<PasswordEntryRecord>> ListEntriesAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<PasswordEntryRecord>>([]);
        }

        public Task<IReadOnlyList<PasswordEntryRecord>> ListEntriesByTypeAsync(string entryType, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<PasswordEntryRecord>>([]);
        }

        public Task<PasswordEntryRecord?> GetEntryAsync(Guid id, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<PasswordEntryRecord?>(null);
        }

        public Task SaveEntryAsync(PasswordEntryRecord entry, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task SoftDeleteEntryAsync(Guid id, DateTimeOffset deletedAt, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    private sealed class FakeSecureClipboardService : ISecureClipboardService
    {
        public Task CopySensitiveTextAsync(string text, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }

        public Task CopyTextAsync(string text, CancellationToken cancellationToken = default)
        {
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void Lock_ClearsEveryPlaintextField_AndResetsDisplayState()
    {
        var session = new FakeVaultSession { HasVault = true, IsUnlocked = true };
        var viewModel = new VaultViewModel(
            session,
            new FakePasswordVaultRepository(),
            new FakeSecureClipboardService());

        // Put the VM in the worst case the acceptance review named: an
        // auto-lock landing while the edit page is open, with every
        // form filled and a password revealed on the detail page.
        // (Order matters: page/search changes run filter and mask
        // housekeeping, so the reveal toggles are set last.)
        viewModel.Page = VaultPage.Edit;
        viewModel.Filter = VaultListFilter.Favorites;
        viewModel.SearchText = "git";
        var entry = new VaultEntryItemViewModel(
            Guid.NewGuid(),
            new PasswordEntryPayload
            {
                Title = "GitHub",
                Username = "yyhao123",
                Password = "entry-secret",
            },
            DateTimeOffset.UtcNow);
        viewModel.Entries.Add(entry);
        viewModel.SelectedEntry = entry;

        viewModel.CreatePassword = "new master secret";
        viewModel.CreatePasswordConfirm = "new master secret";
        viewModel.ShowCreatePassword = true;
        viewModel.UnlockPassword = "master secret";
        viewModel.ShowUnlockPassword = true;
        viewModel.EditTitle = "GitHub";
        viewModel.EditUsername = "yyhao123";
        viewModel.EditPassword = "entry-secret";
        viewModel.EditUrl = "https://github.com";
        viewModel.EditNotes = "private note";
        viewModel.EditIsFavorite = true;
        viewModel.ShowEditPassword = true;
        viewModel.GeneratedText = "generated-secret";
        viewModel.ChangeCurrentPassword = "old master";
        viewModel.ChangeNewPassword = "new master";
        viewModel.ChangeNewPasswordConfirm = "new master";
        viewModel.ShowDetailPassword = true;
        viewModel.ConfirmingDelete = true;

        viewModel.LockCommand.Execute(null);
        // No queue to flush: since B4/M3 the VM marshals through the
        // synchronization context captured at construction, which is
        // null on a test thread, so the lock wipe above already ran
        // inline. (The old Dispatcher.UIThread.RunJobs() pump was the
        // thread-affinity flake this migration removed.)

        // The session's key-zeroing path is unchanged and was used.
        Assert.Equal(1, session.LockCallCount);
        Assert.False(session.IsUnlocked);

        // Entry data is gone.
        Assert.Empty(viewModel.Entries);
        Assert.Null(viewModel.SelectedEntry);
        Assert.Equal(string.Empty, viewModel.DetailPasswordText);

        // Master-password fields (create / unlock / change) are empty.
        Assert.Equal(string.Empty, viewModel.CreatePassword);
        Assert.Equal(string.Empty, viewModel.CreatePasswordConfirm);
        Assert.Equal(string.Empty, viewModel.UnlockPassword);
        Assert.Equal(string.Empty, viewModel.ChangeCurrentPassword);
        Assert.Equal(string.Empty, viewModel.ChangeNewPassword);
        Assert.Equal(string.Empty, viewModel.ChangeNewPasswordConfirm);

        // Edit form is fully reset.
        Assert.Equal(string.Empty, viewModel.EditTitle);
        Assert.Equal(string.Empty, viewModel.EditUsername);
        Assert.Equal(string.Empty, viewModel.EditPassword);
        Assert.Equal(string.Empty, viewModel.EditUrl);
        Assert.Equal(string.Empty, viewModel.EditNotes);
        Assert.False(viewModel.EditIsFavorite);

        // Generator output is wiped.
        Assert.Equal(string.Empty, viewModel.GeneratedText);

        // Display state is back to masked / disarmed, reveal toggles off.
        Assert.False(viewModel.ShowDetailPassword);
        Assert.False(viewModel.ShowEditPassword);
        Assert.False(viewModel.ShowCreatePassword);
        Assert.False(viewModel.ShowUnlockPassword);
        Assert.False(viewModel.ConfirmingDelete);

        // Search text (can mirror a title/username) is cleared, while
        // the pure-UI filter preference is retained.
        Assert.Equal(string.Empty, viewModel.SearchText);
        Assert.Equal(VaultListFilter.Favorites, viewModel.Filter);

        // And the user lands back on the unlock page.
        Assert.Equal(VaultPage.Unlock, viewModel.Page);
    }
}

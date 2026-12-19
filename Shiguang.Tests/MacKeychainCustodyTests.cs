using System.Security.Cryptography;
using Shiguang.Core.Platform;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Platform;
using Xunit;

namespace Shiguang.Tests;

/// <summary>
/// macOS Keychain custody classification via an in-memory fake
/// keychain (the real SecItem path only runs on a Mac; sandbox/CI
/// cannot verify it — user device acceptance covers it).
/// </summary>
public sealed class MacKeychainCustodyTests
{
    private sealed class FakeKeychain : IMacKeychainStore
    {
        public Dictionary<string, byte[]> Items { get; } = [];
        public int SetStatus { get; set; }
        public int GetStatus { get; set; }

        public int Set(string account, ReadOnlySpan<byte> secret)
        {
            if (SetStatus != 0)
            {
                return SetStatus;
            }

            Items[account] = secret.ToArray();
            return 0;
        }

        public (int Status, byte[]? Secret) Get(string account)
        {
            if (GetStatus != 0)
            {
                return (GetStatus, null);
            }

            return Items.TryGetValue(account, out var secret)
                ? (0, (byte[])secret.Clone())
                : (-25300, null);
        }

        public int Delete(string account)
        {
            Items.Remove(account);
            return 0;
        }
    }

    private static string TempState(string name)
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, name);
    }

    [Fact]
    public async Task DiaryCustody_RoundTrip_LevelAndWrongBookRetained()
    {
        var keychain = new FakeKeychain();
        var state = TempState(MacDiaryKeyCustodyService.StateFileName);
        var service = new MacDiaryKeyCustodyService(state, isMacOS: true, keychain);
        var bookId = Guid.NewGuid();
        var diaryKey = RandomNumberGenerator.GetBytes(32);

        Assert.Equal(
            DiaryKeyCustodyStoreResult.Stored,
            await service.StoreAsync(bookId, keyVersion: 1, diaryKey));
        Assert.True(keychain.Items.ContainsKey(MacDiaryKeyCustodyService.KeychainAccount));
        var snapshot = await service.GetStateAsync();
        Assert.Equal(DiaryKeyCustodySecurityLevel.MacKeychain, snapshot.SecurityLevel);

        var retrieved = await service.TryRetrieveAsync(bookId, keyVersion: 1);
        Assert.Equal(DiaryKeyCustodyRetrieveOutcome.Retrieved, retrieved.Outcome);
        Assert.Equal(diaryKey, retrieved.DiaryKey);

        var wrongBook = await service.TryRetrieveAsync(Guid.NewGuid(), keyVersion: 1);
        Assert.Equal(DiaryKeyCustodyRetrieveOutcome.TransientFailure, wrongBook.Outcome);
        Assert.True(File.Exists(state));

        Assert.True(await service.ClearAsync());
        Assert.False(keychain.Items.ContainsKey(MacDiaryKeyCustodyService.KeychainAccount));
    }

    [Fact]
    public async Task DiaryCustody_KeychainItemMissing_TransientRetained()
    {
        var keychain = new FakeKeychain();
        var state = TempState(MacDiaryKeyCustodyService.StateFileName);
        var service = new MacDiaryKeyCustodyService(state, isMacOS: true, keychain);
        var bookId = Guid.NewGuid();
        await service.StoreAsync(bookId, 1, RandomNumberGenerator.GetBytes(32));

        keychain.Items.Clear();
        var retrieved = await service.TryRetrieveAsync(bookId, keyVersion: 1);
        Assert.Equal(DiaryKeyCustodyRetrieveOutcome.TransientFailure, retrieved.Outcome);
        Assert.True(File.Exists(state));
    }

    [Fact]
    public async Task WebDavCustody_RoundTrip_IndependentAccountAndClear()
    {
        var keychain = new FakeKeychain();
        var state = TempState(MacWebDavCredentialCustodyService.StateFileName);
        var service = new MacWebDavCredentialCustodyService(state, isMacOS: true, keychain);
        var credentials = new WebDavCredentials(
            "https://dav.example.com/shiguang/", "user@example.com", "app-password");

        Assert.Equal(
            WebDavCredentialStoreResult.Stored, await service.StoreAsync(credentials));
        Assert.True(keychain.Items.ContainsKey(MacWebDavCredentialCustodyService.KeychainAccount));
        Assert.NotEqual(
            MacDiaryKeyCustodyService.KeychainAccount,
            MacWebDavCredentialCustodyService.KeychainAccount);

        var retrieved = await service.TryRetrieveAsync();
        Assert.Equal(WebDavCredentialRetrieveOutcome.Retrieved, retrieved.Outcome);
        Assert.Equal(credentials, retrieved.Credentials);

        // State file carries no plaintext credential material.
        var raw = await File.ReadAllTextAsync(state);
        Assert.DoesNotContain("app-password", raw);
        Assert.DoesNotContain("dav.example.com", raw);

        Assert.True(await service.ClearAsync());
        Assert.False(keychain.Items.ContainsKey(MacWebDavCredentialCustodyService.KeychainAccount));
        var afterClear = await service.TryRetrieveAsync();
        Assert.Equal(WebDavCredentialRetrieveOutcome.NotStored, afterClear.Outcome);
    }

    [Fact]
    public async Task WebDavCustody_KeychainRefusal_TransientAndRetained()
    {
        var keychain = new FakeKeychain();
        var state = TempState(MacWebDavCredentialCustodyService.StateFileName);
        var service = new MacWebDavCredentialCustodyService(state, isMacOS: true, keychain);
        await service.StoreAsync(new WebDavCredentials(
            "https://dav.example.com/", "u", "p"));

        keychain.GetStatus = -25293; // errSecAuthFailed shape
        var retrieved = await service.TryRetrieveAsync();
        Assert.Equal(WebDavCredentialRetrieveOutcome.TransientFailure, retrieved.Outcome);
        Assert.True(File.Exists(state));

        keychain.GetStatus = 0;
        keychain.SetStatus = -25293;
        Assert.Equal(
            WebDavCredentialStoreResult.TransientFailure,
            await service.StoreAsync(new WebDavCredentials(
                "https://dav.example.com/", "u", "p2")));
    }
}

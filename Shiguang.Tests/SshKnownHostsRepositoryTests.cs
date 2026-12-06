using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// SSH MVP B1, trust store: SshKnownHosts CRUD, the TOFU check
/// classification (Unknown / Match / Changed), FirstSeenAt preservation
/// across re-saves, and host:port identity (case-folded host, port is
/// part of the identity).
/// </summary>
public sealed class SshKnownHostsRepositoryTests
{
    private const string FingerprintA = "SHA256:uNiVztksCsDhcc0u9e8BujQXVUpKZIDTMczCvj3tD2s";
    private const string FingerprintB = "SHA256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    private static SshKnownHostRecord Record(
        string host = "example.com",
        int port = 22,
        string fingerprint = FingerprintA,
        DateTimeOffset? seenAt = null)
    {
        var at = seenAt ?? DateTimeOffset.UtcNow;
        return new SshKnownHostRecord
        {
            Host = host,
            Port = port,
            KeyType = "ssh-ed25519",
            FingerprintSha256 = fingerprint,
            FirstSeenAt = at,
            LastSeenAt = at,
        };
    }

    [Fact]
    public async Task EmptyStore_GetReturnsNull_AndCheckIsUnknown()
    {
        var repository = new SqliteSshKnownHostsRepository(new StorageOptions(NewDatabasePath()));

        Assert.Null(await repository.GetAsync("example.com", 22));
        Assert.Equal(SshHostKeyCheck.Unknown, await repository.CheckAsync("example.com", 22, FingerprintA));
        Assert.Empty(await repository.ListAsync());
    }

    [Fact]
    public async Task SaveGet_RoundTrips_AndCheckMatches()
    {
        var repository = new SqliteSshKnownHostsRepository(new StorageOptions(NewDatabasePath()));
        var record = Record();

        await repository.SaveAsync(record);
        var loaded = await repository.GetAsync("example.com", 22);

        Assert.NotNull(loaded);
        Assert.Equal(record.KeyType, loaded!.KeyType);
        Assert.Equal(record.FingerprintSha256, loaded.FingerprintSha256);
        Assert.Equal(record.FirstSeenAt, loaded.FirstSeenAt);
        Assert.Equal(SshHostKeyCheck.Match, await repository.CheckAsync("example.com", 22, FingerprintA));
    }

    [Fact]
    public async Task Check_WithDifferentFingerprint_IsChanged()
    {
        var repository = new SqliteSshKnownHostsRepository(new StorageOptions(NewDatabasePath()));
        await repository.SaveAsync(Record());

        Assert.Equal(SshHostKeyCheck.Changed, await repository.CheckAsync("example.com", 22, FingerprintB));
    }

    [Fact]
    public async Task Resave_PreservesFirstSeenAt_AndUpdatesLastSeenAt()
    {
        var repository = new SqliteSshKnownHostsRepository(new StorageOptions(NewDatabasePath()));
        var firstSeen = DateTimeOffset.UtcNow.AddDays(-10);
        await repository.SaveAsync(Record(seenAt: firstSeen));

        var later = DateTimeOffset.UtcNow;
        await repository.SaveAsync(Record(seenAt: later));

        var loaded = await repository.GetAsync("example.com", 22);
        Assert.NotNull(loaded);
        Assert.Equal(firstSeen, loaded!.FirstSeenAt);
        Assert.Equal(later, loaded.LastSeenAt);
    }

    [Fact]
    public async Task ReplaceTrust_ResetsFirstSeenAt_AndStoresTheNewKey()
    {
        // B1 review item M2: accepting a CHANGED key is a new trust
        // decision. ReplaceTrustAsync must reset FirstSeenAt to the new
        // record's value (SaveAsync's preserve-semantics would make the
        // history claim the new key was trusted since the old key's day).
        var repository = new SqliteSshKnownHostsRepository(new StorageOptions(NewDatabasePath()));
        var oldFirstSeen = DateTimeOffset.UtcNow.AddDays(-30);
        await repository.SaveAsync(Record(fingerprint: FingerprintA, seenAt: oldFirstSeen));

        var newFirstSeen = DateTimeOffset.UtcNow;
        await repository.ReplaceTrustAsync(Record(fingerprint: FingerprintB, seenAt: newFirstSeen));

        var loaded = await repository.GetAsync("example.com", 22);
        Assert.NotNull(loaded);
        Assert.Equal(FingerprintB, loaded!.FingerprintSha256);
        Assert.Equal(newFirstSeen, loaded.FirstSeenAt);
        Assert.NotEqual(oldFirstSeen, loaded.FirstSeenAt);
        Assert.Equal(SshHostKeyCheck.Match, await repository.CheckAsync("example.com", 22, FingerprintB));
        Assert.Equal(SshHostKeyCheck.Changed, await repository.CheckAsync("example.com", 22, FingerprintA));
        Assert.Single(await repository.ListAsync());
    }

    [Fact]
    public async Task HostIdentity_IsCaseInsensitive_ButPortIsPartOfIdentity()
    {
        var repository = new SqliteSshKnownHostsRepository(new StorageOptions(NewDatabasePath()));
        await repository.SaveAsync(Record(host: "EXAMPLE.com", port: 22));
        await repository.SaveAsync(Record(host: "example.com", port: 2222));

        Assert.NotNull(await repository.GetAsync("example.com", 22));
        Assert.NotNull(await repository.GetAsync("Example.COM", 2222));
        Assert.Null(await repository.GetAsync("example.com", 2200));
        Assert.Equal(2, (await repository.ListAsync()).Count);
    }

    [Fact]
    public async Task Delete_RemovesTrust_AndCheckIsUnknownAgain()
    {
        var repository = new SqliteSshKnownHostsRepository(new StorageOptions(NewDatabasePath()));
        await repository.SaveAsync(Record());

        await repository.DeleteAsync("example.com", 22);

        Assert.Null(await repository.GetAsync("example.com", 22));
        Assert.Equal(SshHostKeyCheck.Unknown, await repository.CheckAsync("example.com", 22, FingerprintA));
    }

    private static string NewDatabasePath()
    {
        return Path.Combine(Path.GetTempPath(), "Shiguang.Tests", $"{Guid.NewGuid():N}.db");
    }
}

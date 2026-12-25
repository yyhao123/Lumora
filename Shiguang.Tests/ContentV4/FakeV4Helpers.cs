using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests.ContentV4;

/// <summary>
/// Isolated in-memory WebDAV test double with fault injection and
/// telemetry for V4 content pack and snapshot tests. Never touches
/// real network, credentials, or user databases.
/// </summary>
internal sealed class FakeV4WebDavClient : IWebDavClient
{
    private readonly ConcurrentDictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _collections = new(StringComparer.Ordinal);

    public int GetCount;
    public int PutCount;
    public int ListCount;
    public int MkcolCount;
    public long BytesUploaded;
    public long BytesDownloaded;
    public ConcurrentDictionary<string, int> GetCountsByPath { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, int> PutCountsByPath { get; } = new(StringComparer.Ordinal);

    public Func<string, WebDavSyncException?>? OnBeforeGet { get; set; }
    public Func<string, byte[], WebDavSyncException?>? OnBeforePut { get; set; }
    public Func<string, WebDavSyncException?>? OnBeforeMkcol { get; set; }
    public Func<string, byte[], byte[]?>? TransformReadBack { get; set; }
    public bool StoreBeforeThrowingOnPut { get; set; }

    public string ServerBindingFingerprint => "fake-v4-binding-fp";

    public void SeedFile(string path, byte[] bytes) => _files[path] = bytes;

    public byte[]? GetRawFile(string path) => _files.TryGetValue(path, out var b) ? b : null;

    public bool ContainsFile(string path) => _files.ContainsKey(path);

    public int FileCount => _files.Count;

    public void ResetCounters()
    {
        GetCount = 0;
        PutCount = 0;
        ListCount = 0;
        MkcolCount = 0;
        BytesUploaded = 0;
        BytesDownloaded = 0;
        GetCountsByPath.Clear();
        PutCountsByPath.Clear();
    }

    public async Task<WebDavGetResult> GetBoundedAsync(
        string path, int maxBytes, CancellationToken cancellationToken = default)
    {
        var result = await GetAsync(path, cancellationToken).ConfigureAwait(false);
        if (result.Content.Length > maxBytes)
        {
            throw new WebDavSizeLimitException();
        }

        return result;
    }

    public Task<WebDavGetResult> GetAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref GetCount);
        GetCountsByPath.AddOrUpdate(path, 1, static (_, c) => c + 1);

        var injected = OnBeforeGet?.Invoke(path);
        if (injected is not null)
        {
            throw injected;
        }

        if (!_files.TryGetValue(path, out var bytes))
        {
            throw new WebDavSyncException(WebDavErrorKind.NotFound, "GET", 404);
        }

        var output = TransformReadBack?.Invoke(path, bytes) ?? bytes;
        Interlocked.Add(ref BytesDownloaded, output.Length);
        return Task.FromResult(new WebDavGetResult(output.ToArray(), null));
    }

    public Task<WebDavPutResult> PutAsync(
        string path,
        ReadOnlyMemory<byte> content,
        WebDavWriteCondition condition,
        string? contentType = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref PutCount);
        PutCountsByPath.AddOrUpdate(path, 1, static (_, c) => c + 1);

        var bytes = content.ToArray();
        var injected = OnBeforePut?.Invoke(path, bytes);
        if (injected is not null)
        {
            if (StoreBeforeThrowingOnPut)
            {
                _files[path] = bytes;
                Interlocked.Add(ref BytesUploaded, bytes.Length);
            }

            throw injected;
        }

        if (condition is WebDavWriteCondition.IfNoneMatchStar && _files.ContainsKey(path))
        {
            throw new WebDavSyncException(WebDavErrorKind.PreconditionFailed, "PUT", 412);
        }

        _files[path] = bytes;
        Interlocked.Add(ref BytesUploaded, bytes.Length);
        return Task.FromResult(new WebDavPutResult(null));
    }

    public Task DeleteAsync(string path, CancellationToken cancellationToken = default)
    {
        throw new InvalidOperationException("V4 tests forbid physical cloud deletion.");
    }

    public Task CreateCollectionAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref MkcolCount);
        var injected = OnBeforeMkcol?.Invoke(path);
        if (injected is not null)
        {
            throw injected;
        }

        _collections[path] = 1;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<WebDavResourceEntry>> ListAsync(
        string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref ListCount);

        var prefix = path.EndsWith('/') ? path : path + "/";
        var children = new List<WebDavResourceEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in _files.Keys)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var rest = key[prefix.Length..];
            var slash = rest.IndexOf('/');
            if (slash < 0)
            {
                if (seen.Add(rest))
                {
                    children.Add(new WebDavResourceEntry(rest, false, null, _files[key].Length));
                }
            }
            else
            {
                var dir = rest[..slash];
                if (seen.Add(dir))
                {
                    children.Add(new WebDavResourceEntry(dir, true, null, null));
                }
            }
        }

        return Task.FromResult<IReadOnlyList<WebDavResourceEntry>>(children);
    }

    public Task<WebDavHeadResult> HeadAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_files.TryGetValue(path, out var bytes))
        {
            throw new WebDavSyncException(WebDavErrorKind.NotFound, "HEAD", 404);
        }

        return Task.FromResult(new WebDavHeadResult(null, bytes.Length, DateTimeOffset.UtcNow));
    }
}

/// <summary>
/// Creates a real <see cref="DiaryEncryptionSession"/> backed by an
/// isolated temporary directory (never touches real user databases).
/// </summary>
internal static class FakeV4EncryptionSession
{
    public static async Task<(DiaryEncryptionSession Session, IDisposable Cleanup)> CreateRealSessionAsync(
        string password = "s4b-synthetic-test-password")
    {
        var dir = Path.Combine(Path.GetTempPath(), "Shiguang.S4B", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var storage = new StorageOptions(Path.Combine(dir, "s4b-test.db"));
        var diary = new SqliteDiaryRepository(storage);
        var session = new DiaryEncryptionSession(diary);
        diary.EncryptionSession = session;
        var kdf = new VaultKdfParameters(
            MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
            Salt: SHA256.HashData(Encoding.UTF8.GetBytes(password)).AsSpan(0, VaultKdfParameters.SaltSizeBytes).ToArray());
        await session.SetupAsync(password, kdf);
        return (session, new TempDirCleanup(dir));
    }

    private sealed class TempDirCleanup(string path) : IDisposable
    {
        public void Dispose()
        {
            try { Directory.Delete(path, recursive: true); } catch { }
        }
    }

    public static string DeterministicId(int index)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"s4b-id-{index}"));
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes.AsSpan(0, 16)).ToString("D").ToLowerInvariant();
    }

    public static string DeterministicHash(string seed)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        return SyncKeyDerivation.Base64UrlEncode(bytes);
    }

    public static byte[] DeterministicPayload(int size, byte seed = 0x5A)
    {
        var data = new byte[size];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((seed + i * 31) & 0xFF);
        }

        return data;
    }
}

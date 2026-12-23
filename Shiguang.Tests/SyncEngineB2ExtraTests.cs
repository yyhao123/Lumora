using System.Text;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Data;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Tests;

/// <summary>
/// B2 supplements: conditional/transient retry, blob GC and
/// dedup, baseline interrupt/resume, bypass-delete
/// reconciliation, plus B1-review items (probe same-length
/// ETag sensitivity, gate waiting state, certificate path).
/// </summary>
[Collection("SyncEngineB2")]
public sealed class SyncEngineB2ExtraTests
{
    private const string Password = "correct horse battery staple";

    private static VaultKdfParameters FastParameters() => new(
        MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
        Salt: new byte[VaultKdfParameters.SaltSizeBytes]);

    private sealed class DelegatingClient(IWebDavClient inner) : IWebDavClient
    {
        public Func<string, string, Task>? BeforePut { get; set; }
        public Func<string, string, Task>? BeforeGet { get; set; }

        public async Task<WebDavGetResult> GetAsync(string path, CancellationToken ct = default)
        {
            if (BeforeGet is not null)
            {
                await BeforeGet("GET", path);
            }

            return await inner.GetAsync(path, ct);
        }

        public async Task<WebDavPutResult> PutAsync(
            string path, ReadOnlyMemory<byte> content, WebDavWriteCondition condition,
            string? contentType = null, CancellationToken ct = default)
        {
            if (BeforePut is not null)
            {
                await BeforePut("PUT", path);
            }

            return await inner.PutAsync(path, content, condition, contentType, ct);
        }

        public Task DeleteAsync(string path, CancellationToken ct = default) =>
            inner.DeleteAsync(path, ct);

        public Task CreateCollectionAsync(string path, CancellationToken ct = default) =>
            inner.CreateCollectionAsync(path, ct);

        public Task<IReadOnlyList<WebDavResourceEntry>> ListAsync(
            string path, CancellationToken ct = default) => inner.ListAsync(path, ct);

        public Task<WebDavHeadResult> HeadAsync(string path, CancellationToken ct = default) =>
            inner.HeadAsync(path, ct);
    }

    private sealed record Harness(
        string DirectoryPath, SqliteDiaryRepository Diary,
        DiaryEncryptionSession Session, SqliteSyncStore Store, SyncEngine Engine);

    private static async Task<Harness> CreateAsync(
        IWebDavClient client, Harness? copyKeyFrom = null)
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "Shiguang.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var storage = new StorageOptions(Path.Combine(directory, "shiguang.db"));
        var diary = new SqliteDiaryRepository(storage);
        var session = new DiaryEncryptionSession(diary);
        diary.EncryptionSession = session;
        var store = new SqliteSyncStore(storage);
        var engine = new SyncEngine(store, session, client, new SyncEngineOptions
        {
            NoBackupDirectory = Path.Combine(directory, "no-backup"),
            DelayAsync = (_, _) => Task.CompletedTask,
            // GC-focused harness: no recheck throttling (manual
            // no-change interval itself is covered in
            // SyncAutoCleanupTests).
            GcReferenceRecheckInterval = TimeSpan.Zero,
        });
        var harness = new Harness(directory, diary, session, store, engine);
        if (copyKeyFrom is null)
        {
            await session.SetupAsync(Password, FastParameters());
        }
        else
        {
            await diary.SaveMetaAsync((await copyKeyFrom.Diary.GetMetaAsync())!);
            await session.InitializeAsync();
            Assert.Equal(DiaryUnlockResult.Success, await session.UnlockAsync(Password));
        }

        return harness;
    }

    private static async Task<DiaryEntry> WriteAsync(Harness harness, string title, string content)
    {
        var entry = new DiaryEntry
        {
            Title = title, Content = content, DiaryDate = new DateOnly(2026, 12, 14),
        };
        await harness.Diary.SaveAsync(entry);
        return entry;
    }

    [Fact]
    public async Task ConditionalWrite412_BoundedRetryReMerges()
    {
        var server = new FakeWebDavServer();
        var client = new DelegatingClient(server);
        var a = await CreateAsync(client);
        await WriteAsync(a, "题", "<p>x</p>");
        await a.Engine.InitializeLibraryAsync();

        await WriteAsync(a, "二", "<p>y</p>");
        var manifestPuts = 0;
        client.BeforePut = (_, path) =>
        {
            if (path == SyncLayout.ManifestPath && ++manifestPuts == 1)
            {
                throw new WebDavSyncException(
                    WebDavErrorKind.PreconditionFailed, "PUT", 412);
            }

            return Task.CompletedTask;
        };
        var result = await a.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.Equal(SyncOutcome.Completed, result.Outcome);
        Assert.Equal(2, manifestPuts);
    }

    [Fact]
    public async Task ServerError5xx_BoundedRetryThenSuccess()
    {
        var server = new FakeWebDavServer();
        var client = new DelegatingClient(server);
        var a = await CreateAsync(client);
        await WriteAsync(a, "题", "<p>x</p>");
        await a.Engine.InitializeLibraryAsync();

        await WriteAsync(a, "二", "<p>y</p>");
        var failures = 0;
        client.BeforeGet = (_, path) =>
        {
            if (path == SyncLayout.ManifestPath && failures++ < 2)
            {
                throw new WebDavSyncException(WebDavErrorKind.ServerError, "GET", 503);
            }

            return Task.CompletedTask;
        };
        var result = await a.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.Equal(SyncOutcome.Completed, result.Outcome);
    }

    [Fact]
    public async Task CertificateError_ExplicitUnsupportedOutcome()
    {
        var server = new FakeWebDavServer();
        var client = new DelegatingClient(server)
        {
            BeforeGet = (_, _) => throw new WebDavSyncException(
                WebDavErrorKind.CertificateError, "GET"),
        };
        var a = await CreateAsync(client);
        await WriteAsync(a, "题", "<p>x</p>");
        // Bind first without network: write meta directly.
        await a.Store.SetMetaAsync(SyncMetaKeys.LibraryId, Guid.NewGuid().ToString());
        var result = await a.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.Equal(SyncOutcome.CertificateUnsupported, result.Outcome);
        Assert.Contains("自签", result.Detail);
    }

    [Fact]
    public async Task AttachmentBlob_RandomObjectsAndGcAfterPermanentDelete()
    {
        // Stage 2: each attachment syncs as ciphertext under its
        // own random object id. Identical content in two entries
        // no longer dedups (random DEK => different ciphertext) —
        // accepted trade-off, never deterministic encryption.
        var server = new FakeWebDavServer();
        var a = await CreateAsync(server);
        var attachments = new SqliteAttachmentRepository(
            new StorageOptions(Path.Combine(a.DirectoryPath, "shiguang.db")));
        var entry1 = await WriteAsync(a, "一", "<p>1</p>");
        var entry2 = await WriteAsync(a, "二", "<p>2</p>");
        foreach (var entry in new[] { entry1, entry2 })
        {
            var blobPath = Path.Combine(a.DirectoryPath, $"shared-{entry.Id:N}.bin");
            await File.WriteAllBytesAsync(blobPath, [7, 7, 7]);
            await attachments.SaveAsync(new DiaryAttachment
            {
                DiaryEntryId = entry.Id, FileName = "shared.bin", LocalPath = blobPath,
                ContentType = "application/octet-stream", Kind = "file", SizeBytes = 3,
            });
        }

        await a.Engine.InitializeLibraryAsync();
        var blobPuts = server.RequestLog
            .Where(r => r.StartsWith($"PUT {SyncLayout.AttachmentsDirectory}/"))
            .Select(r => r[4..]).ToList();
        Assert.Equal(2, blobPuts.Count); // no content dedup in stage 2
        Assert.Equal(2, blobPuts.Distinct(StringComparer.Ordinal).Count());
        var hash = SyncKeyDerivation.Sha256Hex(new byte[] { 7, 7, 7 });
        Assert.All(blobPuts, path =>
        {
            Assert.DoesNotContain(hash, path);
            Assert.True(server.Exists(path));
            // Ciphertext, not the plaintext bytes.
            Assert.NotEqual(new byte[] { 7, 7, 7 }, server.ReadRaw(path));
        });
        Assert.False(server.Exists(SyncLayout.AttachmentPath(hash)));

        // Delete both permanently; object GC after grace round.
        foreach (var entry in new[] { entry1, entry2 })
        {
            await a.Diary.DeleteAsync(entry.Id);
            await a.Diary.DeletePermanentlyAsync(entry.Id);
        }

        await a.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.All(blobPuts, path => Assert.True(server.Exists(path))); // grace
        await a.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.All(blobPuts, path => Assert.False(server.Exists(path)));
    }

    [Fact]
    public async Task Baseline_ProgressAndCancelResume()
    {
        var server = new FakeWebDavServer();
        var a = await CreateAsync(server);
        for (var i = 0; i < 5; i++)
        {
            await WriteAsync(a, $"篇{i}", $"<p>{i}</p>");
        }

        var progress = new List<SyncBaselineProgress>();
        using var cts = new CancellationTokenSource();
        var cancellingProgress = new InlineProgress<SyncBaselineProgress>(p =>
        {
            progress.Add(p);
            if (p.Processed >= 2)
            {
                cts.Cancel();
            }
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            a.Store.PrepareAsync(a.Session, "device-x", cancellingProgress, cts.Token));
        Assert.NotEmpty(progress);

        // Resume: completes and is resumable/idempotent.
        var prepared = await a.Store.PrepareAsync(a.Session, "device-x");
        Assert.Equal(6, prepared.Objects.Count); // 5 entries + book
        var again = await a.Store.PrepareAsync(a.Session, "device-x");
        Assert.Equal(6, again.Objects.Count);
    }

    [Fact]
    public async Task BypassDelete_ReconciliationRaisesTombstoneNotResurrect()
    {
        var server = new FakeWebDavServer();
        var a = await CreateAsync(server);
        var entry = await WriteAsync(a, "题", "<p>x</p>");
        await a.Engine.InitializeLibraryAsync();
        var b = await CreateAsync(server, copyKeyFrom: a);
        await b.Engine.AdoptLibraryBindingAsync();
        await b.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.Single(await b.Diary.ListAsync());

        // Old build deletes rows directly on A's v14 database.
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                   new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
                   {
                       DataSource = Path.Combine(a.DirectoryPath, "shiguang.db"),
                   }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"DELETE FROM DiaryEntries WHERE Id = '{entry.Id}';";
            command.ExecuteNonQuery();
        }

        var result = await a.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.Equal(SyncOutcome.Completed, result.Outcome);
        await b.Engine.SyncAsync(SyncTrigger.Manual);
        Assert.Empty(await b.Diary.ListAsync());
        Assert.Empty(await a.Diary.ListAsync());
    }

    /// <summary>ETag derived from content length only (mtime+size class).</summary>
    private sealed class LengthETagClient : IWebDavClient
    {
        private readonly Dictionary<string, byte[]> _files = new();
        private readonly HashSet<string> _collections = new();

        private static string ETagOf(byte[] content) => $"\"len-{content.Length}\"";

        public Task<WebDavGetResult> GetAsync(string path, CancellationToken ct = default) =>
            _files.TryGetValue(path, out var content)
                ? Task.FromResult(new WebDavGetResult(content, ETagOf(content)))
                : throw new WebDavSyncException(WebDavErrorKind.NotFound, "GET", 404);

        public Task<WebDavPutResult> PutAsync(
            string path, ReadOnlyMemory<byte> content, WebDavWriteCondition condition,
            string? contentType = null, CancellationToken ct = default)
        {
            var exists = _files.TryGetValue(path, out var existing);
            switch (condition)
            {
                case WebDavWriteCondition.IfMatch match
                    when !exists || ETagOf(existing!) != match.ETag:
                    throw new WebDavSyncException(
                        WebDavErrorKind.PreconditionFailed, "PUT", 412);
                case WebDavWriteCondition.IfNoneMatchStar when exists:
                    throw new WebDavSyncException(
                        WebDavErrorKind.PreconditionFailed, "PUT", 412);
            }

            _files[path] = content.ToArray();
            return Task.FromResult(new WebDavPutResult(ETagOf(content.ToArray())));
        }

        public Task DeleteAsync(string path, CancellationToken ct = default)
        {
            _files.Remove(path);
            _collections.Remove(path);
            return Task.CompletedTask;
        }

        public Task CreateCollectionAsync(string path, CancellationToken ct = default)
        {
            _collections.Add(path);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<WebDavResourceEntry>> ListAsync(
            string path, CancellationToken ct = default)
        {
            var prefix = path.Trim('/') + "/";
            var children = _files.Keys
                .Where(k => k.StartsWith(prefix, StringComparison.Ordinal)
                            && !k[prefix.Length..].Contains('/'))
                .Select(k => new WebDavResourceEntry(
                    k[prefix.Length..], false, ETagOf(_files[k]), _files[k].Length))
                .ToList();
            return Task.FromResult<IReadOnlyList<WebDavResourceEntry>>(children);
        }

        public Task<WebDavHeadResult> HeadAsync(string path, CancellationToken ct = default) =>
            _files.TryGetValue(path, out var content)
                ? Task.FromResult(new WebDavHeadResult(ETagOf(content), content.Length))
                : throw new WebDavSyncException(WebDavErrorKind.NotFound, "HEAD", 404);
    }

    [Fact]
    public async Task Probe_SameLengthPayload_CatchesLengthOnlyETag()
    {
        // B1 review deviation 4: with same-length different
        // content, a length-only ETag does not rotate, so the
        // current-ETag step must fail and IfMatchEnforced stay
        // false (central tier not proven).
        var result = await WebDavCapabilityProbe.RunAsync(
            new LengthETagClient(), "binding");
        Assert.False(result.IfMatchEnforced);
    }

    [Fact]
    public async Task Gate_WaitingStateVisibleAndCancellable()
    {
        var gate = new WebDavRequestGate(
            budget: 1, window: TimeSpan.FromMinutes(30), maxConcurrency: 2);
        using var first = await gate.AcquireAsync();
        using var cts = new CancellationTokenSource();
        var waiting = gate.AcquireAsync(cts.Token);
        await Task.Delay(50);
        Assert.True(gate.IsWaitingForBudget);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.False(gate.IsWaitingForBudget);
    }
}

internal sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}

using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Shiguang.Core.Attachments;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

/// <summary>Outcome of one attachment-encryption migration run.</summary>
public sealed record AttachmentMigrationResult(
    int Migrated,
    int Failed,
    int Missing,
    int Remaining,
    bool Paused);

/// <summary>
/// Background migration of existing plaintext attachments to SGATT
/// ciphertext (stage 1). Runs after unlock (subscribes to the
/// session; also directly callable), one file at a time:
///
/// encrypt to a temp ciphertext file → decrypt-verify its plaintext
/// hash equals the original file's hash → atomic move to
/// <c>{logicalName}.sgatt</c> → update the row (version, wrapped
/// DEK, path, plaintext hash/size) → delete the plaintext.
///
/// Every step is resumable: a kill/cancel/lock mid-file leaves the
/// plaintext and a temp file that the next run discards; a kill
/// after the row update leaves a plaintext sibling next to the
/// <c>.sgatt</c> that the next run deletes; a kill after the move
/// but before the row update leaves an orphan <c>.sgatt</c> beside
/// the still-authoritative plaintext, which the next run deletes
/// and redoes. The row's EncryptionVersion is the only durable
/// "done" marker. Migration never marks sync dirty — the plaintext
/// content, its hash and its logical name do not change.
/// Viewing works throughout: readers accept both forms.
/// </summary>
public sealed class AttachmentEncryptionMigrationJob
{
    private readonly StorageOptions _options;
    private readonly IDiaryEncryptionSession _session;
    // Static: the background job and sync prepare's one-row
    // migration are different instances over the same database;
    // they must never encrypt the same row concurrently.
    private static readonly SemaphoreSlim _singleInstance = new(1, 1);

    /// <summary>Counts-only diagnostic lines (never file names or content).</summary>
    public Action<string>? DiagnosticSink { get; set; }

    public AttachmentEncryptionMigrationJob(
        StorageOptions options, IDiaryEncryptionSession session)
        : this(options, session, subscribe: true)
    {
    }

    internal AttachmentEncryptionMigrationJob(
        StorageOptions options, IDiaryEncryptionSession session, bool subscribe)
    {
        _options = options;
        _session = session;
        if (subscribe)
        {
            _session.StateChanged += OnSessionStateChanged;
        }
    }

    private void OnSessionStateChanged(object? sender, EventArgs e)
    {
        if (_session.IsUnlocked)
        {
            _ = RunInBackgroundAsync();
        }
    }

    private async Task RunInBackgroundAsync()
    {
        try
        {
            var result = await RunAsync().ConfigureAwait(false);
            Log($"attach-migrate: migrated={result.Migrated} failed={result.Failed} "
                + $"missing={result.Missing} remaining={result.Remaining} paused={(result.Paused ? 1 : 0)}");
        }
        catch (Exception ex)
        {
            Log($"attach-migrate: failed={ex.GetType().Name}");
        }
    }

    /// <summary>
    /// Migrates every pending attachment. A second concurrent call
    /// returns immediately with <see cref="AttachmentMigrationResult.Paused"/>
    /// set (the running instance owns the work).
    /// </summary>
    public async Task<AttachmentMigrationResult> RunAsync(
        CancellationToken cancellationToken = default)
    {
        bool acquired;
        try
        {
            acquired = await _singleInstance.WaitAsync(0, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            acquired = false;
        }

        if (!acquired)
        {
            return new AttachmentMigrationResult(0, 0, 0, -1, Paused: true);
        }

        try
        {
            return await RunLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _singleInstance.Release();
        }
    }

    /// <summary>
    /// Migrates one attachment now (stage 2 sync prepare: a
    /// plaintext row must be encrypted in place before its
    /// ciphertext can be uploaded — sync never sends plaintext and
    /// never invents a wire-only DEK the local row does not hold).
    /// Waits for a running background pass instead of racing it.
    /// Returns true when the row is encrypted afterwards; throws
    /// when the file is damaged/unreadable so the caller can stop
    /// honestly instead of uploading plaintext.
    /// </summary>
    public async Task<bool> MigrateOneAsync(
        Guid attachmentId, CancellationToken cancellationToken = default)
    {
        await _singleInstance.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_session.IsUnlocked)
            {
                return false;
            }

            var rows = await LoadRowsAsync(cancellationToken).ConfigureAwait(false);
            var row = rows.FirstOrDefault(r => r.Id == attachmentId);
            if (row is null)
            {
                return false;
            }

            if (!NeedsWork(row))
            {
                return row.EncryptionVersion > 0;
            }

            var outcome = await MigrateRowAsync(row, cancellationToken)
                .ConfigureAwait(false);
            return outcome is RowOutcome.Migrated or RowOutcome.Cleaned;
        }
        finally
        {
            _singleInstance.Release();
        }
    }

    private async Task<AttachmentMigrationResult> RunLockedAsync(
        CancellationToken cancellationToken)
    {
        var dataDirectory = Path.GetDirectoryName(_options.DatabasePath)!;
        AttachmentFileReader.PurgePlaintextThumbnails(dataDirectory);

        if (!_session.IsUnlocked)
        {
            return new AttachmentMigrationResult(0, 0, 0, -1, Paused: true);
        }

        var rows = await LoadRowsAsync(cancellationToken).ConfigureAwait(false);
        var migrated = 0;
        var failed = 0;
        var missing = 0;
        var remaining = 0;
        var paused = false;

        foreach (var row in rows)
        {
            if (cancellationToken.IsCancellationRequested || !_session.IsUnlocked)
            {
                paused = true;
                break;
            }

            if (!NeedsWork(row))
            {
                continue;
            }

            try
            {
                var outcome = await MigrateRowAsync(row, cancellationToken)
                    .ConfigureAwait(false);
                switch (outcome)
                {
                    case RowOutcome.Migrated: migrated++; break;
                    case RowOutcome.Cleaned: break;
                    case RowOutcome.Missing: missing++; remaining++; break;
                }
            }
            catch (OperationCanceledException)
            {
                paused = true;
                remaining++;
                break;
            }
            catch (Exception ex)
            {
                // One damaged/unreadable file must not stop the rest;
                // its plaintext stays exactly as it was.
                failed++;
                remaining++;
                Log($"attach-migrate: rowFailed={ex.GetType().Name}");
            }
        }

        // Remaining is always re-derived from the column, never
        // from run counters, so a paused/killed run reports truth.
        try
        {
            remaining = await CountRemainingAsync(CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch
        {
            remaining = Math.Max(remaining, 0);
        }

        return new AttachmentMigrationResult(migrated, failed, missing, remaining, paused);
    }

    private enum RowOutcome
    {
        Migrated,
        Cleaned,
        Missing,
    }

    private sealed record Row(
        Guid Id, Guid EntryId, string LocalPath, int EncryptionVersion, byte[]? WrappedDek);

    private static bool NeedsWork(Row row)
    {
        if (row.EncryptionVersion == 0)
        {
            return true;
        }

        // Encrypted row: work remains only when a plaintext sibling
        // survived a crash between the row update and the delete.
        var logical = AttachmentCrypto.LogicalName(row.LocalPath);
        return logical != row.LocalPath && File.Exists(logical);
    }

    private async Task<RowOutcome> MigrateRowAsync(Row row, CancellationToken cancellationToken)
    {
        if (row.EncryptionVersion > 0)
        {
            var logical = AttachmentCrypto.LogicalName(row.LocalPath);
            if (logical != row.LocalPath && File.Exists(logical) && File.Exists(row.LocalPath))
            {
                File.Delete(logical);
            }

            return RowOutcome.Cleaned;
        }

        var plaintextPath = AttachmentCrypto.LogicalName(row.LocalPath);
        var encryptedPath = plaintextPath + AttachmentCrypto.EncryptedExtension;
        if (!File.Exists(plaintextPath))
        {
            // Row names a missing plaintext file. If the ciphertext
            // sibling exists without metadata it cannot be opened
            // (metadata lost) — leave both untouched and report.
            return RowOutcome.Missing;
        }

        // Orphan ciphertext from a crash before the row update: the
        // plaintext is still authoritative and the orphan's DEK was
        // never stored, so discard and redo.
        TryDeleteFile(encryptedPath);
        foreach (var temp in Directory.EnumerateFiles(
                     Path.GetDirectoryName(plaintextPath)!,
                     Path.GetFileName(encryptedPath) + ".tmp-*"))
        {
            TryDeleteFile(temp);
        }

        string plaintextHash;
        long plaintextLength;
        await using (var hashStream = File.OpenRead(plaintextPath))
        {
            plaintextHash = Convert.ToHexString(
                await SHA256.HashDataAsync(hashStream, cancellationToken).ConfigureAwait(false))
                .ToLowerInvariant();
            plaintextLength = hashStream.Length;
        }

        var dek = RandomNumberGenerator.GetBytes(AttachmentCrypto.DekSizeBytes);
        var tempPath = encryptedPath + $".tmp-{Guid.NewGuid():N}";
        try
        {
            var wrappedDek = _session.WrapAttachmentDek(row.Id, row.EntryId, dek);
            await using (var source = File.OpenRead(plaintextPath))
            await using (var destination = File.Create(tempPath))
            {
                var encrypted = await AttachmentCrypto.EncryptAsync(
                    source, destination, dek, limitBytes: null, cancellationToken)
                    .ConfigureAwait(false);
                if (encrypted.PlaintextSha256Hex != plaintextHash
                    || encrypted.PlaintextLength != plaintextLength)
                {
                    throw new AttachmentDecryptionException(
                        "Attachment changed while migrating; left as plaintext.");
                }

                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            // Decrypt-verify the exact bytes that will replace the
            // plaintext before anything is moved or deleted.
            await using (var verifyStream = File.OpenRead(tempPath))
            {
                var roundTrip = await AttachmentCrypto.DecryptToBytesAsync(
                    verifyStream, dek, cancellationToken).ConfigureAwait(false);
                var roundTripHash = Convert.ToHexString(SHA256.HashData(roundTrip))
                    .ToLowerInvariant();
                if (roundTripHash != plaintextHash)
                {
                    throw new AttachmentDecryptionException(
                        "Migrated attachment failed verification; left as plaintext.");
                }
            }

            File.Move(tempPath, encryptedPath);
            try
            {
                await UpdateRowAsync(
                    row, encryptedPath, wrappedDek, plaintextHash, plaintextLength,
                    cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Row still says plaintext: remove the ciphertext so
                // the next run redoes this file cleanly.
                TryDeleteFile(encryptedPath);
                throw;
            }

            File.Delete(plaintextPath);
            return RowOutcome.Migrated;
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
        }
    }

    private async Task<List<Row>> LoadRowsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, DiaryEntryId, LocalPath, EncryptionVersion, WrappedDek
            FROM DiaryAttachments ORDER BY CreatedAt, Id;
            """;
        var rows = new List<Row>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new Row(
                Guid.Parse(reader.GetString(0)),
                Guid.Parse(reader.GetString(1)),
                reader.GetString(2),
                reader.IsDBNull(3) ? 0 : reader.GetInt32(3),
                reader.IsDBNull(4) ? null : (byte[])reader.GetValue(4)));
        }

        return rows;
    }

    private async Task<int> CountRemainingAsync(CancellationToken cancellationToken)
    {
        var rows = await LoadRowsAsync(cancellationToken).ConfigureAwait(false);
        return rows.Count(row => row.EncryptionVersion == 0);
    }

    private async Task UpdateRowAsync(
        Row row,
        string encryptedPath,
        byte[] wrappedDek,
        string plaintextHash,
        long plaintextLength,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // CAS on the still-plaintext state: if sync or the user
        // replaced this row meanwhile, do not overwrite their state.
        command.CommandText = """
            UPDATE DiaryAttachments SET
                LocalPath = $localPath,
                EncryptionVersion = $version,
                WrappedDek = $wrappedDek,
                ContentHash = $contentHash,
                SizeBytes = $sizeBytes
            WHERE Id = $id AND EncryptionVersion = 0 AND LocalPath = $oldPath;
            """;
        command.Parameters.AddWithValue("$localPath", encryptedPath);
        command.Parameters.AddWithValue("$version", AttachmentCrypto.CurrentVersion);
        command.Parameters.AddWithValue("$wrappedDek", wrappedDek);
        command.Parameters.AddWithValue("$contentHash", plaintextHash);
        command.Parameters.AddWithValue("$sizeBytes", plaintextLength);
        command.Parameters.AddWithValue("$id", row.Id.ToString());
        command.Parameters.AddWithValue("$oldPath", row.LocalPath);
        var updated = await command.ExecuteNonQueryAsync(cancellationToken)
            .ConfigureAwait(false);
        if (updated != 1)
        {
            throw new InvalidOperationException(
                "Attachment row changed during migration; left as plaintext.");
        }
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = _options.DatabasePath }.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await DatabaseMigrator.EnsureMigratedAsync(connection, cancellationToken)
            .ConfigureAwait(false);
        return connection;
    }

    private void Log(string line)
    {
        try
        {
            DiagnosticSink?.Invoke(line);
        }
        catch
        {
            // Diagnostics never break migration.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}

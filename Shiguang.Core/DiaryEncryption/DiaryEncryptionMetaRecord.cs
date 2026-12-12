using System.Text.Json;
using Shiguang.Core.Vault;

namespace Shiguang.Core.DiaryEncryption;

/// <summary>
/// The single row of <c>DiaryEncryptionMeta</c> (Phase 3 B1, plan §三.3 /
/// M5 — table definition frozen). Single-book placeholder (C1, alignment
/// plan §2.3 / D2): this one row is logically bound to the sole
/// <c>DiaryBook</c> — there is no BookId column and no per-book row until
/// multi-book is its own project (schema change + key-model review).
/// The row itself is never encrypted and
/// never enters FTS or sync except as the wrapped-key blob in the sync
/// manifest. The wrapped key and verification blob are BLOB columns,
/// never base64 TEXT, so they cannot be confused with the base64
/// envelopes in the <c>Content</c> column.
/// </summary>
public sealed record DiaryEncryptionMetaRecord(
    int FormatVersion,
    int KeyVersion,
    string KdfParameters,
    byte[] WrappedDiaryKey,
    byte[] VerificationBlob,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    /// <summary>The table holds exactly one row.</summary>
    public const int SingleRowId = 1;

    /// <summary>Format version of this batch; frozen at 1.</summary>
    public const int CurrentFormatVersion = 1;

    /// <summary>
    /// Diary Key generation; frozen at 1 for this batch. Changing the
    /// diary password re-wraps the same key and never moves this
    /// (plan §七 / M6).
    /// </summary>
    public const int CurrentKeyVersion = 1;

    /// <summary>
    /// DDL for the table, frozen by plan §三.3. B2's migration v13 runs
    /// exactly this statement; the row is created by the application
    /// layer when the diary password is set, never by the migration.
    /// </summary>
    public const string CreateTableSql = """
        CREATE TABLE IF NOT EXISTS DiaryEncryptionMeta (
            Id INTEGER PRIMARY KEY CHECK(Id=1),
            FormatVersion INTEGER NOT NULL DEFAULT 1,
            KeyVersion INTEGER NOT NULL DEFAULT 1,
            KdfParameters TEXT NOT NULL,
            WrappedDiaryKey BLOB NOT NULL,
            VerificationBlob BLOB NOT NULL,
            CreatedAt TEXT NOT NULL,
            UpdatedAt TEXT NOT NULL
        )
        """;

    /// <summary>
    /// Serializes this record through <see cref="DiaryJsonContext"/>
    /// (source-generated, PR #33 red line: own-code JSON never uses
    /// reflection). This is the form the sync manifest carries the key
    /// material in (B1 review O3 call site) — the database itself keeps
    /// the frozen column layout, never a JSON blob.
    /// </summary>
    public string ToJson()
    {
        return JsonSerializer.Serialize(this, DiaryJsonContext.Default.DiaryEncryptionMetaRecord);
    }

    /// <summary>Parses a record produced by <see cref="ToJson"/>; null when the JSON is malformed.</summary>
    public static DiaryEncryptionMetaRecord? FromJson(string json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, DiaryJsonContext.Default.DiaryEncryptionMetaRecord);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Builds the meta row for freshly created key material.</summary>
    public static DiaryEncryptionMetaRecord FromMaterial(
        DiaryKeyMaterial material, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(material);
        return new DiaryEncryptionMetaRecord(
            CurrentFormatVersion,
            CurrentKeyVersion,
            material.KdfParameters.Serialize(),
            material.WrappedDiaryKey,
            material.VerificationBlob,
            now,
            now);
    }

    /// <summary>
    /// Rebuilds the key material from the row; null when the stored KDF
    /// parameter string is malformed (a corrupt row must fail loudly,
    /// never silently fall back to plaintext).
    /// </summary>
    public DiaryKeyMaterial? ToMaterial()
    {
        if (!VaultKdfParameters.TryParse(KdfParameters, out var parameters) || parameters is null)
        {
            return null;
        }

        return new DiaryKeyMaterial(parameters, WrappedDiaryKey, VerificationBlob);
    }

    /// <summary>
    /// The row after a password change: new wrapped key / KDF
    /// parameters / updated timestamp; <see cref="KeyVersion"/> is
    /// unchanged by construction (the new material still wraps the same
    /// Diary Key). The sync manifest's <c>WrappedKeyGeneration</c> is
    /// tracked outside this row and is not touched here.
    /// </summary>
    public DiaryEncryptionMetaRecord WithRewrappedMaterial(
        DiaryKeyMaterial material, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(material);
        return this with
        {
            KdfParameters = material.KdfParameters.Serialize(),
            WrappedDiaryKey = material.WrappedDiaryKey,
            VerificationBlob = material.VerificationBlob,
            UpdatedAt = now,
        };
    }
}

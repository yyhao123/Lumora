using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Shiguang.Core.Attachments;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;

namespace Shiguang.Core.Sync;

/// <summary>
/// Object payload DTOs and canonical-payload builders (plan
/// freeze 1/5, sign-off S1). The field lists here are FROZEN:
/// DTO fields correspond item-for-item with the canonical
/// semantic-hash payload, and adding/removing a field is a
/// freeze change requiring re-review plus a disclosure-copy
/// update (plan §五 B3 / M7).
///
/// Entry/template payloads are hash-addressed version files;
/// category/book/setting payloads ride inline in the manifest
/// descriptor's <c>pl</c>. Entry content travels as the stored
/// envelope verbatim (<see cref="SyncEntryPayload.ContentEnvelope"/>)
/// — push never decrypts-then-re-encrypts (freeze 5), so a
/// repeated push is byte-identical. Template content is
/// encrypted only inside the sync DTO (M7: content key, AAD =
/// template Id; local storage stays plaintext).
///
/// <c>alg:"none"</c> is refused in both directions in the MVP
/// build: with mandatory book passwords there is no legitimate
/// plaintext source, so a plaintext payload is a downgrade
/// attack / corrupt data and stops sync (freeze 5).
/// </summary>
public sealed record SyncEncryptionInfo
{
    [JsonPropertyName("alg")] public string Alg { get; init; } = SyncPayloadCrypto.AesGcmAlg;
    [JsonPropertyName("keyVersion")] public int KeyVersion { get; init; } = 1;
}

public static class SyncPayloadCrypto
{
    public const string AesGcmAlg = "aes-256-gcm";
    public const string NoneAlg = "none";

    /// <summary>Freeze 5 gate: anything but aes-256-gcm v1 is refused, push and pull.</summary>
    public static bool IsAcceptable(SyncEncryptionInfo? info) =>
        info is not null
        && string.Equals(info.Alg, AesGcmAlg, StringComparison.Ordinal)
        && info.KeyVersion == 1;
}

/// <summary>
/// One attachment reference inside an entry payload (stage 2 wire
/// format). The server sees only a random object id — the SGATT
/// ciphertext object under <c>attachments/{obj}</c>, never named by
/// plaintext hash, so a known file cannot be confirmed against it —
/// plus the encrypted metadata envelope (<see cref="Enc"/>). File
/// name, type, size, plaintext hash, attachment id and the wrapped
/// DEK all live inside the envelope
/// (<see cref="SyncAttachmentMetadata"/>).
/// </summary>
public sealed record SyncAttachmentRef
{
    /// <summary>Random server object id (32 lowercase hex); null when the source file is missing.</summary>
    [JsonPropertyName("obj")] public string? Obj { get; init; }

    /// <summary>Base64 attachment-metadata envelope (AAD-bound to entry id + obj).</summary>
    [JsonPropertyName("enc")] public string? Enc { get; init; }

    /// <summary>
    /// Local file was missing when the payload was built: the
    /// reference is annotated, never silently dropped (plan
    /// §五 B2). Local state, deliberately NOT in the canonical
    /// hash payload — another device holding the file must
    /// compute the same semantic hash. This flag (and the
    /// attachment count) is the only attachment fact the server
    /// can read besides ciphertext sizes.
    /// </summary>
    [JsonPropertyName("missing")] public bool Missing { get; init; }
}

/// <summary>
/// The plaintext attachment metadata that travels ONLY inside the
/// encrypted envelope of <see cref="SyncAttachmentRef"/> (and in
/// local memory / the local database). Never serialized to the
/// server in the clear. The canonical semantic hash is computed
/// over these fields (stage 2 adds the attachment id, which
/// changes the hash of every entry with attachments exactly once —
/// that is what forces the one-time re-push that replaces the old
/// plaintext blob + plaintext metadata on the server).
/// </summary>
public sealed record SyncAttachmentMetadata
{
    [JsonPropertyName("attachmentId")] public string AttachmentId { get; init; } = "";
    [JsonPropertyName("contentHash")] public string? ContentHash { get; init; }
    [JsonPropertyName("fileName")] public string FileName { get; init; } = "";
    [JsonPropertyName("contentType")] public string ContentType { get; init; } = "";
    [JsonPropertyName("kind")] public string Kind { get; init; } = "";
    [JsonPropertyName("sizeBytes")] public long? SizeBytes { get; init; }

    /// <summary>SGATT encryption version of the ciphertext object (1).</summary>
    [JsonPropertyName("encryptionVersion")] public int EncryptionVersion { get; init; }

    /// <summary>Base64 wrapped DEK (AAD-bound to attachment + entry id); null only when missing.</summary>
    [JsonPropertyName("wrappedDek")] public string? WrappedDek { get; init; }
}

/// <summary>
/// Entry version-file payload. Canonical (hash) fields, S1:
/// id/bookId/title/editorMode/diaryDate/createdAt/categoryId/
/// mood/weather/isPinned/isFavorite/deletedAt/tags/attachments/
/// plaintext body. Excluded from the hash: UpdatedAt,
/// WordCount (derived, carried for locked-state lists),
/// envelope bytes/nonce, attachment row ids and local paths.
/// Title/metadata are plaintext on the server (disclosed, M7);
/// the body is the Phase 3 envelope verbatim.
/// </summary>
public sealed record SyncEntryPayload
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("bookId")] public string BookId { get; init; } = "";
    [JsonPropertyName("title")] public string Title { get; init; } = "";
    [JsonPropertyName("editorMode")] public string EditorMode { get; init; } = "";
    [JsonPropertyName("diaryDate")] public string DiaryDate { get; init; } = "";
    [JsonPropertyName("createdAt")] public string CreatedAt { get; init; } = "";
    [JsonPropertyName("categoryId")] public string? CategoryId { get; init; }

    /// <summary>User-directory归属 (v22). Null on payloads from older clients = life diary.</summary>
    [JsonPropertyName("directoryId")] public string? DirectoryId { get; init; }

    /// <summary>Provenance: "user" / "import" / "ai:&lt;clientId&gt;". Null on older payloads = user.</summary>
    [JsonPropertyName("source")] public string? Source { get; init; }
    [JsonPropertyName("mood")] public string? Mood { get; init; }
    [JsonPropertyName("weather")] public string? Weather { get; init; }
    [JsonPropertyName("isPinned")] public bool IsPinned { get; init; }
    [JsonPropertyName("isFavorite")] public bool IsFavorite { get; init; }
    [JsonPropertyName("deletedAt")] public string? DeletedAt { get; init; }
    [JsonPropertyName("tags")] public List<string> Tags { get; init; } = [];
    [JsonPropertyName("attachments")] public List<SyncAttachmentRef> Attachments { get; init; } = [];
    [JsonPropertyName("contentEnvelope")] public string ContentEnvelope { get; init; } = "";
    [JsonPropertyName("encryption")] public SyncEncryptionInfo Encryption { get; init; } = new();
    [JsonPropertyName("wordCount")] public int WordCount { get; init; }

    /// <summary>Display only (descriptor disp twin); never a merge/hash input.</summary>
    [JsonPropertyName("updatedAt")] public string UpdatedAt { get; init; } = "";
}

/// <summary>
/// Template version-file payload. Canonical fields, S1:
/// id/name/plaintext body/sortOrder/createdAt. isDefault is
/// NOT in the template payload — the default pointer is an
/// independent setting-class object. The body is encrypted in
/// the DTO (M7); the name is plaintext metadata (disclosed).
/// Only user templates sync; built-ins are seeded identically
/// on every device and referenced by key from the pointer.
/// </summary>
public sealed record SyncTemplatePayload
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("sortOrder")] public int SortOrder { get; init; }
    [JsonPropertyName("createdAt")] public string CreatedAt { get; init; } = "";
    [JsonPropertyName("contentEnvelope")] public string ContentEnvelope { get; init; } = "";
    [JsonPropertyName("encryption")] public SyncEncryptionInfo Encryption { get; init; } = new();
    [JsonPropertyName("updatedAt")] public string UpdatedAt { get; init; } = "";
}

/// <summary>Category inline payload. Canonical: id/bookId/name/sortOrder/createdAt.</summary>
public sealed record SyncCategoryPayload
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("bookId")] public string BookId { get; init; } = "";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("sortOrder")] public int SortOrder { get; init; }
    [JsonPropertyName("createdAt")] public string CreatedAt { get; init; } = "";
}

/// <summary>
/// Directory inline payload (v22; parentId added v23 for nesting).
/// The name is plaintext metadata, disclosed at the same level as
/// entry titles. Kind decides the statistics口径 on every device
/// (stored on every row, owned by the root); IsDefault is the
/// landing directory for new diary entries. ParentId is the parent
/// directory id, null/absent = top level (older payloads carry no
/// parentId and read as top level). The parent pointer merges
/// last-writer-wins like every other directory field; shapes no
/// single device would allow (orphan/cycle/over-deep) are
/// normalized deterministically on read (DirectoryTree), never by
/// rewriting the stored pointer. AI permissions/tokens/audit are
/// local-only and never appear here.
/// </summary>
public sealed record SyncDirectoryPayload
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("parentId")] public string? ParentId { get; init; }
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("kind")] public string Kind { get; init; } = "knowledge";
    [JsonPropertyName("sortOrder")] public int SortOrder { get; init; }
    [JsonPropertyName("isDefault")] public bool IsDefault { get; init; }
    [JsonPropertyName("purpose")] public string? Purpose { get; init; }
    [JsonPropertyName("icon")] public string? Icon { get; init; }
    [JsonPropertyName("color")] public string? Color { get; init; }
    [JsonPropertyName("createdAt")] public string CreatedAt { get; init; } = "";
    [JsonPropertyName("deletedAt")] public string? DeletedAt { get; init; }
}

/// <summary>Book inline payload. Canonical: id/name/createdAt (label .../book, S1).</summary>
public sealed record SyncBookPayload
{
    [JsonPropertyName("id")] public string Id { get; init; } = "";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("createdAt")] public string CreatedAt { get; init; } = "";
}

/// <summary>
/// Setting inline payload: key + type-tagged value (S1:
/// string/int64/bool/null). A cleared setting / cleared
/// default-template pointer is an ordinary version whose
/// descriptor payload is null/absent (S2; the B1 review notes
/// pl=null serializes as absent — consumers must not
/// distinguish the two).
/// </summary>
public sealed record SyncSettingPayload
{
    [JsonPropertyName("key")] public string Key { get; init; } = "";

    /// <summary>"s" string, "i" int64, "b" bool, "n" null.</summary>
    [JsonPropertyName("vt")] public string ValueType { get; init; } = "n";

    [JsonPropertyName("v")] public JsonElement? Value { get; init; }
}

/// <summary>
/// Default-template pointer payload (setting-class object,
/// id = <see cref="SyncSettingWhitelist.DefaultTemplateObjectId"/>).
/// The payload distinguishes a user-template Id from a
/// built-in template Key by type marker (S1).
/// </summary>
public sealed record SyncDefaultTemplatePayload
{
    /// <summary>"templateId" or "builtInKey".</summary>
    [JsonPropertyName("kind")] public string Kind { get; init; } = "";
    [JsonPropertyName("id")] public string? Id { get; init; }
    [JsonPropertyName("key")] public string? Key { get; init; }
}

/// <summary>
/// The settings whitelist (plan §一/§五 B2): only these keys
/// sync, one object per key. User-text settings (profile
/// nickname, reminder copy) and device-bound settings
/// (reminder times/switches, PIN hash, biometric flag, wizard
/// flag) are deliberately NOT whitelisted — B3's disclosure
/// decision (韩峻定稿） may add keys, never by default.
/// </summary>
public static class SyncSettingWhitelist
{
    public const string DefaultTemplateObjectId = "defaultTemplate";

    /// <summary>Whitelisted key → value type tag ("s"/"i"/"b").</summary>
    public static readonly IReadOnlyDictionary<string, string> Keys =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["EditorFontFamily"] = "s",
            ["EditorFontSize"] = "i",
            ["AutoSaveEnabled"] = "b",
            ["AutoSaveIntervalSeconds"] = "i",
            ["AppTheme"] = "s",
            ["NewEntryEditorMode"] = "s",
        };

    public static bool IsWhitelisted(string key) => Keys.ContainsKey(key);
}

/// <summary>
/// Canonical-payload construction (S1 byte format via
/// <see cref="CanonicalPayloadWriter"/>). Field order below is
/// the frozen S1 order. Tags sort ordinal + dedupe;
/// attachments sort by (contentHash, fileName) ordinal keeping
/// multiplicity, each encoded field-by-field. Strings UTF-8
/// verbatim, no Unicode normalization.
/// </summary>
public static class SyncCanonicalPayloads
{
    public static byte[] Entry(
        Guid id, Guid bookId, string title, EntryEditorMode editorMode,
        DateOnly diaryDate, DateTimeOffset createdAt, Guid? categoryId,
        string? mood, string? weather, bool isPinned, bool isFavorite,
        DateTimeOffset? deletedAt, IEnumerable<string> tags,
        IEnumerable<SyncAttachmentMetadata> attachments, string plaintextBody,
        Guid? directoryId = null, string? source = null)
    {
        var writer = new CanonicalPayloadWriter()
            .GuidField("id", id)
            .GuidField("bookId", bookId)
            .StringField("title", title)
            .StringField("editorMode", editorMode.ToString())
            .DateField("diaryDate", diaryDate)
            .TimestampField("createdAt", createdAt)
            .GuidField("categoryId", categoryId)
            .StringField("mood", mood)
            .StringField("weather", weather)
            .BoolField("isPinned", isPinned)
            .BoolField("isFavorite", isFavorite)
            .TimestampField("deletedAt", deletedAt);

        var sortedTags = tags.Distinct(StringComparer.Ordinal)
            .OrderBy(t => t, StringComparer.Ordinal).ToList();
        writer.Int64Field("tags.count", sortedTags.Count);
        foreach (var tag in sortedTags)
        {
            writer.StringField("tag", tag);
        }

        var sortedAttachments = attachments
            .OrderBy(a => a.ContentHash ?? "", StringComparer.Ordinal)
            .ThenBy(a => a.FileName, StringComparer.Ordinal)
            .ToList();
        writer.Int64Field("attachments.count", sortedAttachments.Count);
        foreach (var attachment in sortedAttachments)
        {
            // Stage 2: the attachment id joins the canonical payload.
            // Identity is semantic now (the wrapped DEK is AAD-bound
            // to it), and the one-time hash change forces every
            // entry with attachments to re-push in the encrypted
            // wire format, replacing the old plaintext server copy.
            writer.StringField("attachment.id", attachment.AttachmentId)
                .StringField("attachment.contentHash", attachment.ContentHash)
                .StringField("attachment.fileName", attachment.FileName)
                .StringField("attachment.contentType", attachment.ContentType)
                .StringField("attachment.kind", attachment.Kind);
            if (attachment.SizeBytes is { } size)
            {
                writer.Int64Field("attachment.sizeBytes", size);
            }
            else
            {
                writer.NullField("attachment.sizeBytes");
            }
        }

        writer.Field("body", Encoding.UTF8.GetBytes(plaintextBody));

        // v22 directory归属 + provenance join the canonical payload
        // ONLY when they differ from the pre-v22 defaults (life
        // diary / user). Existing entries therefore keep their
        // semantic hash across the upgrade — no forced re-upload of
        // the whole library — while a move to a knowledge directory
        // or an AI-written entry hashes differently and syncs.
        if (directoryId is { } dir && dir != Guid.Empty
            && dir != Shiguang.Core.Entities.DirectoryDefaults.LifeDiaryId)
        {
            writer.GuidField("directoryId", dir);
        }

        if (!string.IsNullOrWhiteSpace(source)
            && !string.Equals(source, Shiguang.Core.Entities.EntrySources.User, StringComparison.Ordinal))
        {
            writer.StringField("source", source);
        }

        return writer.ToArray();
    }

    public static byte[] Template(
        Guid id, string name, string plaintextBody, int sortOrder,
        DateTimeOffset createdAt) =>
        new CanonicalPayloadWriter()
            .GuidField("id", id)
            .StringField("name", name)
            .Field("body", Encoding.UTF8.GetBytes(plaintextBody))
            .Int64Field("sortOrder", sortOrder)
            .TimestampField("createdAt", createdAt)
            .ToArray();

    public static byte[] Category(
        Guid id, Guid bookId, string name, int sortOrder, DateTimeOffset createdAt) =>
        new CanonicalPayloadWriter()
            .GuidField("id", id)
            .GuidField("bookId", bookId)
            .StringField("name", name)
            .Int64Field("sortOrder", sortOrder)
            .TimestampField("createdAt", createdAt)
            .ToArray();

    public static byte[] Directory(
        Guid id, string name, string kind, int sortOrder, bool isDefault,
        string? purpose, string? icon, string? color,
        DateTimeOffset createdAt, DateTimeOffset? deletedAt,
        Guid? parentId = null) =>
        new CanonicalPayloadWriter()
            .GuidField("id", id)
            .StringField("name", name)
            .StringField("kind", kind)
            .Int64Field("sortOrder", sortOrder)
            .BoolField("isDefault", isDefault)
            .StringField("purpose", purpose)
            .StringField("icon", icon)
            .StringField("color", color)
            .TimestampField("createdAt", createdAt)
            .TimestampField("deletedAt", deletedAt)
            // v23 nesting: the parent pointer is part of the
            // directory's identity for hashing, so a move is a new
            // version even when nothing else changed.
            .GuidField("parentId", parentId)
            .ToArray();

    public static byte[] Book(Guid id, string name, DateTimeOffset createdAt) =>
        new CanonicalPayloadWriter()
            .GuidField("id", id)
            .StringField("name", name)
            .TimestampField("createdAt", createdAt)
            .ToArray();

    /// <summary>Setting canonical: key + type-tagged value (S1).</summary>
    public static byte[] Setting(string key, string valueType, JsonElement? value)
    {
        var writer = new CanonicalPayloadWriter()
            .StringField("key", key)
            .StringField("valueType", valueType);
        switch (valueType)
        {
            case "s":
                writer.StringField("value", value?.GetString());
                break;
            case "i":
                writer.Int64Field("value", value?.GetInt64() ?? 0);
                break;
            case "b":
                writer.BoolField("value", value?.GetBoolean() ?? false);
                break;
            default:
                writer.NullField("value");
                break;
        }

        return writer.ToArray();
    }

    /// <summary>Default-template pointer canonical (setting label, type-marked target, S1).</summary>
    public static byte[] DefaultTemplate(SyncDefaultTemplatePayload? payload)
    {
        var writer = new CanonicalPayloadWriter()
            .StringField("key", SyncSettingWhitelist.DefaultTemplateObjectId);
        if (payload is null)
        {
            writer.NullField("kind").NullField("id").NullField("builtInKey");
        }
        else
        {
            writer.StringField("kind", payload.Kind)
                .StringField("id", payload.Id)
                .StringField("builtInKey", payload.Key);
        }

        return writer.ToArray();
    }

    /// <summary>Label per object type (freeze 1 label separation).</summary>
    public static string LabelFor(string objectType) => objectType switch
    {
        SyncObjectType.Entry => SyncKeyDerivation.EntryLabel,
        SyncObjectType.Template => SyncKeyDerivation.TemplateLabel,
        SyncObjectType.Category => SyncKeyDerivation.CategoryLabel,
        SyncObjectType.Directory => SyncKeyDerivation.DirectoryLabel,
        SyncObjectType.Book => SyncKeyDerivation.BookLabel,
        SyncObjectType.Setting => SyncKeyDerivation.SettingLabel,
        _ => throw new ArgumentOutOfRangeException(nameof(objectType), objectType, "Unknown sync object type."),
    };

    public static string FormatTimestamp(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public static DateTimeOffset ParseTimestamp(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind);
}

/// <summary>
/// Decodes and validates the encrypted attachment metadata of one
/// wire reference (stage 2). Any defect — missing envelope,
/// tampering, transplant, malformed fields, missing wrapped DEK —
/// raises <see cref="AttachmentDecryptionException"/>: the
/// attachment cannot be opened and sync stops explicitly instead
/// of landing something unverifiable.
/// </summary>
public static class SyncAttachmentMetadataCodec
{
    public static SyncAttachmentMetadata Decode(
        IDiaryEncryptionSession session, Guid entryId, SyncAttachmentRef reference)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(reference);
        if (string.IsNullOrWhiteSpace(reference.Obj)
            || reference.Obj.Length != 32
            || reference.Obj.Any(c => !Uri.IsHexDigit(c)))
        {
            throw new AttachmentDecryptionException(
                "Attachment sync reference is missing its object id; the attachment cannot be opened.");
        }

        var json = session.DecryptAttachmentMetadata(entryId, reference.Obj, reference.Enc);
        SyncAttachmentMetadata? metadata;
        try
        {
            metadata = System.Text.Json.JsonSerializer.Deserialize(
                json, SyncJsonContext.Default.SyncAttachmentMetadata);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new AttachmentDecryptionException(
                "Attachment sync metadata is malformed; the attachment cannot be opened.", ex);
        }

        // A source-missing attachment may have no encryption
        // metadata yet (the file was gone before it was ever
        // encrypted): the reference is annotated missing and the
        // receiver records the row without bytes. A present
        // attachment must carry full metadata — anything less
        // stops sync explicitly.
        if (metadata is null
            || !Guid.TryParse(metadata.AttachmentId, out _)
            || string.IsNullOrWhiteSpace(metadata.FileName)
            || (!reference.Missing
                && (metadata.EncryptionVersion != AttachmentCrypto.CurrentVersion
                    || string.IsNullOrWhiteSpace(metadata.WrappedDek)))
            || (metadata.ContentHash is not null
                && (metadata.ContentHash.Length != 64
                    || metadata.ContentHash.Any(c => !Uri.IsHexDigit(c)))))
        {
            throw new AttachmentDecryptionException(
                "Attachment sync metadata is incomplete; the attachment cannot be opened.");
        }

        if (!string.IsNullOrWhiteSpace(metadata.WrappedDek))
        {
            try
            {
                // 12-byte nonce + 32-byte DEK + 16-byte tag.
                if (Convert.FromBase64String(metadata.WrappedDek).Length != 60)
                {
                    throw new FormatException("Wrapped DEK has the wrong length.");
                }
            }
            catch (FormatException ex)
            {
                throw new AttachmentDecryptionException(
                    "Attachment encryption metadata is malformed; the attachment cannot be opened.", ex);
            }
        }

        return metadata;
    }

    /// <summary>
    /// Verifies downloaded/local ciphertext against its metadata:
    /// unwraps the DEK and decrypts in memory, checking the
    /// plaintext hash. Tampered ciphertext or metadata raises
    /// <see cref="AttachmentDecryptionException"/>.
    /// </summary>
    public static async Task VerifyCiphertextAsync(
        IDiaryEncryptionSession session, Guid entryId,
        SyncAttachmentMetadata metadata, byte[] ciphertext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(ciphertext);
        if (!AttachmentCrypto.HasEncryptedMagic(ciphertext))
        {
            throw new AttachmentDecryptionException(
                "Attachment object is not encrypted attachment data; refusing it.");
        }

        var dek = session.UnwrapAttachmentDek(
            Guid.Parse(metadata.AttachmentId), entryId,
            Convert.FromBase64String(metadata.WrappedDek!));
        try
        {
            using var stream = new MemoryStream(ciphertext, writable: false);
            var plain = await AttachmentCrypto.DecryptToBytesAsync(
                stream, dek, cancellationToken).ConfigureAwait(false);
            if (metadata.ContentHash is not null
                && !string.Equals(
                    SyncKeyDerivation.Sha256Hex(plain), metadata.ContentHash,
                    StringComparison.Ordinal))
            {
                throw new AttachmentDecryptionException(
                    "Attachment plaintext checksum mismatch (damaged or tampered).");
            }

            if (metadata.SizeBytes is { } size && plain.LongLength != size)
            {
                throw new AttachmentDecryptionException(
                    "Attachment size mismatch (damaged or tampered).");
            }
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(dek);
        }
    }
}

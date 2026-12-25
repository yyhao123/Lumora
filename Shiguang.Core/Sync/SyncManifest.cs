using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shiguang.Core.Sync;

/// <summary>Sync mode recorded in <c>library.json</c> / manifest (plan §四): a property of the library, not the device.</summary>
public static class SyncMode
{
    public const string Central = "central";
    public const string Sharded = "sharded";
}

/// <summary>Object types carried by descriptors/tombstones/conflicts (S2 <c>t</c> field).</summary>
public static class SyncObjectType
{
    public const string Entry = "entry";
    public const string Template = "template";
    public const string Category = "category";
    public const string Directory = "directory";
    public const string Book = "book";
    public const string Setting = "setting";
}

/// <summary>
/// One object's version descriptor (sign-off S2 short-key model,
/// frozen): <c>t</c> object type, <c>id</c> Guid string or setting
/// key, <c>h</c> semantic hash (base64url, S1), <c>p</c> parent
/// hash (the editor's LastSyncedHash, null for a first version),
/// <c>d</c> authoring device id, <c>hlc</c> edit hybrid logical
/// clock (S3 int64), <c>del</c> soft-delete flag (entries only),
/// <c>disp</c> displayUpdatedAt (display only — never a merge
/// input), <c>pl</c> inline payload for small objects
/// (category/book/setting; entries and templates carry no
/// <c>pl</c>, their payload is the hash-addressed version file).
/// A setting deletion / default-pointer clear is an ordinary
/// version with <c>pl = null</c>, not a tombstone (S2).
/// Unknown nested fields ride the extension bag and are written
/// back verbatim — never dropped.
/// </summary>
public sealed record SyncObjectDescriptor
{
    // Explicit parameterless constructor: STJ extension data
    // cannot bind to a constructor parameter.
    [JsonConstructor]
    public SyncObjectDescriptor()
    {
    }

    [JsonPropertyName("t")] public string ObjectType { get; init; } = "";
    [JsonPropertyName("id")] public string ObjectId { get; init; } = "";
    [JsonPropertyName("h")] public string SemanticHash { get; init; } = "";
    [JsonPropertyName("p")] public string? ParentHash { get; init; }
    [JsonPropertyName("d")] public string DeviceId { get; init; } = "";
    [JsonPropertyName("hlc")] public long EditHlc { get; init; }

    /// <summary>
    /// First-publish logical sequence (publish-order policy,
    /// schema 2): stamped by the authoring device the first
    /// time this version enters sync (observed maximum + 1),
    /// immutable afterwards, persisted locally before upload
    /// so a retry never re-stamps. Adjudication order is
    /// (seq, deviceId, semanticHash) — the version published
    /// later wins. Legacy schema-1 descriptors carry 0.
    ///
    /// Wire form is the extension bag key <c>seq</c>, NOT a
    /// known field: a schema-1 client parses it as an unknown
    /// field, preserves it verbatim, and its canonical
    /// re-serialization is byte-identical, so HMAC verifies
    /// and the schema gate (not an integrity error) stops the
    /// old client with an upgrade prompt.
    /// </summary>
    [JsonIgnore]
    public long PublishSeq
    {
        get => ExtensionData is not null
               && ExtensionData.TryGetValue("seq", out var element)
               && element.ValueKind == JsonValueKind.Number
               && element.TryGetInt64(out var seq)
            ? seq
            : 0;
        init
        {
            if (value != 0)
            {
                ExtensionData ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                ExtensionData["seq"] = JsonDocument.Parse(
                    value.ToString(System.Globalization.CultureInfo.InvariantCulture))
                    .RootElement.Clone();
            }
        }
    }

    [JsonPropertyName("del")] public bool Deleted { get; init; }
    [JsonPropertyName("disp")] public string? DisplayUpdatedAt { get; init; }
    [JsonPropertyName("pl")] public JsonElement? Payload { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

}

/// <summary>
/// Permanent-deletion tombstone (S2): <c>{t,id,lastHash,
/// deletedHlc,deviceId}</c>. Category/template deletions are
/// tombstones; a tombstone for an id is terminal and outranks
/// the total-order adjudication (S3/M9). Retained 90 days, then
/// folded into <see cref="SyncManifest.TombstoneHorizon"/>.
/// </summary>
public sealed record SyncTombstoneRecord
{
    // Explicit parameterless constructor: STJ extension data
    // cannot bind to a constructor parameter.
    [JsonConstructor]
    public SyncTombstoneRecord()
    {
    }

    [JsonPropertyName("t")] public string ObjectType { get; init; } = "";
    [JsonPropertyName("id")] public string ObjectId { get; init; } = "";
    [JsonPropertyName("lastHash")] public string? LastHash { get; init; }
    [JsonPropertyName("deletedHlc")] public long DeletedHlc { get; init; }
    [JsonPropertyName("deviceId")] public string DeviceId { get; init; } = "";

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>
/// A retained conflict loser (S2): <c>{t,id,winnerHash,loserHash,
/// loserDeviceId,loserTitle,detectedHlc}</c>, idempotently
/// deduplicated by (t,id,winnerHash,loserHash). The loser payload
/// itself is its hash-addressed version file — no copy is made.
/// </summary>
public sealed record SyncConflictRecord
{
    // Explicit parameterless constructor: STJ extension data
    // cannot bind to a constructor parameter.
    [JsonConstructor]
    public SyncConflictRecord()
    {
    }

    [JsonPropertyName("t")] public string ObjectType { get; init; } = "";
    [JsonPropertyName("id")] public string ObjectId { get; init; } = "";
    [JsonPropertyName("winnerHash")] public string WinnerHash { get; init; } = "";
    [JsonPropertyName("loserHash")] public string LoserHash { get; init; } = "";
    [JsonPropertyName("loserDeviceId")] public string LoserDeviceId { get; init; } = "";
    [JsonPropertyName("loserTitle")] public string? LoserTitle { get; init; }
    [JsonPropertyName("detectedHlc")] public long DetectedHlc { get; init; }

    /// <summary>
    /// B3: inline loser payload for small objects
    /// (category/book/setting), whose loser has no version
    /// file to recover from — without this the 「保留对方」
    /// adjudication could not restore them. Entry/template
    /// losers stay hash-addressed version files; this stays
    /// null for them. Optional on the wire: older manifests
    /// simply lack it (those small-object losers can only be
    /// dismissed, and the UI says so).
    /// </summary>
    [JsonPropertyName("loserPayload")] public JsonElement? LoserPayload { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    /// <summary>The deduplication quadruple (S2).</summary>
    public SyncResolvedConflictKey Key => new()
    {
        ObjectType = ObjectType,
        ObjectId = ObjectId,
        WinnerHash = WinnerHash,
        LoserHash = LoserHash,
    };
}

/// <summary>
/// A resolved conflict's key (S2): written to
/// <see cref="SyncManifest.ResolvedConflicts"/> when the user
/// adjudicates, the conflict record removed, retained 90 days so
/// another device never re-reports the same conflict.
/// </summary>
public sealed record SyncResolvedConflictKey
{
    [JsonPropertyName("t")] public string ObjectType { get; init; } = "";
    [JsonPropertyName("id")] public string ObjectId { get; init; } = "";
    [JsonPropertyName("winnerHash")] public string WinnerHash { get; init; } = "";
    [JsonPropertyName("loserHash")] public string LoserHash { get; init; } = "";
}

/// <summary>
/// Wrapped Diary Key material carried in the manifest (freeze 3):
/// lets a joining device unwrap the library's Diary Key with the
/// library password. The password itself never syncs.
/// <see cref="WrappedKeyGeneration"/> only ever moves forward on
/// the device that changed the password (S5 carry-forward).
/// </summary>
public sealed record SyncKeyMaterial
{
    // Explicit parameterless constructor: STJ extension data
    // cannot bind to a constructor parameter.
    [JsonConstructor]
    public SyncKeyMaterial()
    {
    }

    [JsonPropertyName("wrappedKeyGeneration")] public long WrappedKeyGeneration { get; init; }
    [JsonPropertyName("formatVersion")] public int FormatVersion { get; init; }
    [JsonPropertyName("keyVersion")] public int KeyVersion { get; init; }
    [JsonPropertyName("kdfParameters")] public string KdfParameters { get; init; } = "";
    [JsonPropertyName("wrappedDiaryKey")] public string WrappedDiaryKey { get; init; } = "";
    [JsonPropertyName("verificationBlob")] public string VerificationBlob { get; init; } = "";
    [JsonPropertyName("changedByDeviceId")] public string ChangedByDeviceId { get; init; } = "";
    [JsonPropertyName("changedAt")] public string ChangedAt { get; init; } = "";

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }

    /// <summary>
    /// Validates and converts to the local meta record shape the
    /// encryption session adopts/verifies against. Null when the
    /// material is structurally unusable (bad base64, empty or
    /// oversized fields, unparseable timestamp) — callers must
    /// stop the join, never guess.
    /// </summary>
    public DiaryEncryption.DiaryEncryptionMetaRecord? TryToMetaRecord()
    {
        if (FormatVersion != DiaryEncryption.DiaryEncryptionMetaRecord.CurrentFormatVersion
            || KeyVersion != DiaryEncryption.DiaryEncryptionMetaRecord.CurrentKeyVersion
            || string.IsNullOrWhiteSpace(KdfParameters) || KdfParameters.Length > 1024
            || string.IsNullOrWhiteSpace(WrappedDiaryKey) || WrappedDiaryKey.Length > 4096
            || string.IsNullOrWhiteSpace(VerificationBlob) || VerificationBlob.Length > 4096)
        {
            return null;
        }

        try
        {
            var changedAt = SyncCanonicalPayloads.ParseTimestamp(ChangedAt);
            var wrapped = Convert.FromBase64String(WrappedDiaryKey);
            var verification = Convert.FromBase64String(VerificationBlob);
            if (wrapped.Length == 0 || verification.Length == 0)
            {
                return null;
            }

            return new DiaryEncryption.DiaryEncryptionMetaRecord(
                FormatVersion, KeyVersion, KdfParameters,
                wrapped, verification, changedAt, changedAt);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>
/// The manifest (central mode) / one device shard (sharded mode)
/// — one DTO, no fork (S2). Top-level field set and order are
/// frozen: schemaVersion, libraryId, mode, [shardDeviceId,
/// retired — sharded only], keyFingerprint, manifestRevision,
/// prevManifestHash, tombstoneHorizon, keyMaterial, descriptors,
/// tombstones, conflicts, resolvedConflicts, ext, hmac.
///
/// <see cref="Extension"/> is the unknown-field bag: fields a
/// newer client wrote that this build does not know are moved
/// here on read, preserved verbatim, included in the HMAC, and
/// written back — dropping them is forbidden (S2). A manifest
/// whose <see cref="SchemaVersion"/> exceeds this build's maximum
/// is read-only: sync stops with an upgrade prompt instead of
/// rewriting a format it does not fully understand (M2).
/// </summary>
public sealed record SyncManifest
{
    /// <summary>Highest manifest schema this build may write.</summary>
    // Schema 2 = publish-order adjudication (seq on
    // descriptors, no conflict records). A schema-1 client
    // reading a schema-2 manifest stops with UpgradeRequired
    // instead of adjudicating by the old edit-HLC order and
    // picking a different winner.
    // Schema 3 = attachment encryption stage 2 wire format
    // (ciphertext objects under random ids, encrypted
    // attachment metadata). A schema-2 client reading a
    // schema-3 manifest stops with UpgradeRequired instead of
    // pulling references it cannot decrypt or re-pushing
    // plaintext attachment blobs over them.
    public const int MaxSupportedSchemaVersion = 3;

    // Same gate for adoption, key alignment and publication. V1 reads upgrade on write.
    public static bool SupportsSchema(int schema) => schema is >= 1 and <= MaxSupportedSchemaVersion;

    public int SchemaVersion { get; init; } = MaxSupportedSchemaVersion;
    public string LibraryId { get; init; } = "";
    public string Mode { get; init; } = SyncMode.Central;

    /// <summary>Sharded mode only: the shard owner's device id. Null in central mode.</summary>
    public string? ShardDeviceId { get; init; }

    /// <summary>Sharded mode only: retired shards are kept, never deleted (plan §四). Written by the shard owner only (S4).</summary>
    public bool Retired { get; init; }

    public string KeyFingerprint { get; init; } = "";

    /// <summary>Monotonic revision, incremented by the writer under conditional-write protection (M2).</summary>
    public long ManifestRevision { get; init; }

    /// <summary>SHA-256 lowercase hex of the previous manifest file's raw bytes; null for the first revision (S2).</summary>
    public string? PrevManifestHash { get; init; }

    /// <summary>Latest deletedHlc of cleared tombstones; only moves forward (M10/S2).</summary>
    public long TombstoneHorizon { get; init; }

    public SyncKeyMaterial? KeyMaterial { get; init; }
    public List<SyncObjectDescriptor> Descriptors { get; init; } = [];
    public List<SyncTombstoneRecord> Tombstones { get; init; } = [];
    public List<SyncConflictRecord> Conflicts { get; init; } = [];
    public List<SyncResolvedConflictKey> ResolvedConflicts { get; init; } = [];

    /// <summary>Unknown-field extension bag (<c>ext</c>), raw JSON values preserved verbatim.</summary>
    public Dictionary<string, JsonElement> Extension { get; init; } = new();

    /// <summary>Base64url HMAC over the canonical form with this field blanked (S2). Null until sealed.</summary>
    public string? Hmac { get; init; }
}

/// <summary>
/// <c>library.json</c> initialization marker (plan §一/§四):
/// libraryId / keyFingerprint / mode / schemaVersion. Written
/// create-only (<c>If-None-Match: *</c>); a 412 means another
/// device initialized first and the flow re-reads into the join
/// decision (S5).
/// </summary>
public sealed record SyncLibraryMarker
{
    // Explicit parameterless constructor: STJ extension data
    // cannot bind to a constructor parameter.
    [JsonConstructor]
    public SyncLibraryMarker()
    {
    }

    [JsonPropertyName("libraryId")] public string LibraryId { get; init; } = "";
    [JsonPropertyName("keyFingerprint")] public string KeyFingerprint { get; init; } = "";
    [JsonPropertyName("mode")] public string Mode { get; init; } = SyncMode.Central;
    [JsonRequired, JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; } = SyncManifest.MaxSupportedSchemaVersion;

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? ExtensionData { get; set; }
}

/// <summary>Thrown when manifest/marker bytes are not a well-formed document of the frozen shape.</summary>
public sealed class SyncManifestFormatException(string message) : Exception(message);

/// <summary>
/// Manifest wire codec + HMAC canonicalization (sign-off S2,
/// frozen). Canonical form: <c>hmac</c> blanked to the empty
/// string, top-level fields in the frozen order, descriptors
/// sorted by (t,id) ordinal, tombstones by (t,id), conflicts and
/// resolvedConflicts by their quadruple, ext by key with raw
/// JSON values, no whitespace, invariant numbers — the STJ
/// serialization of exactly that arrangement, UTF-8. The wire
/// bytes are the same form with the real hmac in place, so what
/// is hashed is what is stored, modulo the blanked field.
/// Nested DTOs serialize through <see cref="SyncJsonContext"/>
/// (source-generated; own-code IL2026 stays zero).
/// </summary>
public static class SyncManifestCodec
{
    private static readonly HashSet<string> KnownTopLevelFields = new(StringComparer.Ordinal)
    {
        "schemaVersion", "libraryId", "mode", "shardDeviceId", "retired",
        "keyFingerprint", "manifestRevision", "prevManifestHash",
        "tombstoneHorizon", "keyMaterial", "descriptors", "tombstones",
        "conflicts", "resolvedConflicts", "ext", "hmac",
    };

    /// <summary>Wire bytes: canonical form carrying the manifest's current hmac (empty when unsealed).</summary>
    public static byte[] Serialize(SyncManifest manifest) =>
        WriteCanonical(manifest, manifest.Hmac ?? "");

    /// <summary>The exact bytes the HMAC covers: canonical form with hmac blanked (S2).</summary>
    public static byte[] CanonicalBytesForHmac(SyncManifest manifest) =>
        WriteCanonical(manifest, "");

    /// <summary>Seals the manifest in place of a copy: returns the manifest with its hmac set.</summary>
    public static SyncManifest Seal(SyncManifest manifest, ReadOnlySpan<byte> syncKey)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var hmac = SyncKeyDerivation.ComputeManifestHmac(
            syncKey, CanonicalBytesForHmac(manifest));
        return manifest with { Hmac = hmac };
    }

    /// <summary>Constant-time HMAC verification against the canonical form.</summary>
    public static bool VerifyHmac(SyncManifest manifest, ReadOnlySpan<byte> syncKey)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (string.IsNullOrEmpty(manifest.Hmac))
        {
            return false;
        }

        var expected = SyncKeyDerivation.ComputeManifestHmac(
            syncKey, CanonicalBytesForHmac(manifest));
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(manifest.Hmac));
    }

    /// <summary>
    /// Parses wire bytes. Unknown top-level fields move into
    /// <see cref="SyncManifest.Extension"/> verbatim (S2); known
    /// fields are type-checked. Malformed input throws
    /// <see cref="SyncManifestFormatException"/> — the caller
    /// stops sync, local data untouched (M2).
    /// </summary>
    public static SyncManifest Deserialize(ReadOnlySpan<byte> bytes)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes.ToArray());
        }
        catch (JsonException ex)
        {
            throw new SyncManifestFormatException($"Manifest is not valid JSON: {ex.Message}");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new SyncManifestFormatException("Manifest root is not a JSON object.");
            }

            var extension = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (root.TryGetProperty("ext", out var extElement)
                && extElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in extElement.EnumerateObject())
                {
                    extension[property.Name] = property.Value.Clone();
                }
            }

            foreach (var property in root.EnumerateObject())
            {
                if (!KnownTopLevelFields.Contains(property.Name))
                {
                    // Unknown field from a newer client: preserve
                    // verbatim in ext (S2). It participates in the
                    // HMAC through ext on every later rewrite.
                    extension[property.Name] = property.Value.Clone();
                }
            }

            return new SyncManifest
            {
                SchemaVersion = RequiredInt(root, "schemaVersion"),
                LibraryId = RequiredString(root, "libraryId"),
                Mode = RequiredString(root, "mode"),
                ShardDeviceId = OptionalString(root, "shardDeviceId"),
                Retired = root.TryGetProperty("retired", out var retired)
                    && retired.ValueKind == JsonValueKind.True,
                KeyFingerprint = RequiredString(root, "keyFingerprint"),
                ManifestRevision = RequiredLong(root, "manifestRevision"),
                PrevManifestHash = OptionalString(root, "prevManifestHash"),
                TombstoneHorizon = OptionalLong(root, "tombstoneHorizon"),
                KeyMaterial = OptionalObject(root, "keyMaterial", SyncJsonContext.Default.SyncKeyMaterial),
                Descriptors = OptionalList(root, "descriptors", SyncJsonContext.Default.ListSyncObjectDescriptor),
                Tombstones = OptionalList(root, "tombstones", SyncJsonContext.Default.ListSyncTombstoneRecord),
                Conflicts = OptionalList(root, "conflicts", SyncJsonContext.Default.ListSyncConflictRecord),
                ResolvedConflicts = OptionalList(root, "resolvedConflicts", SyncJsonContext.Default.ListSyncResolvedConflictKey),
                Extension = extension,
                Hmac = OptionalString(root, "hmac"),
            };
        }
    }

    public static byte[] SerializeLibraryMarker(SyncLibraryMarker marker)
    {
        ArgumentNullException.ThrowIfNull(marker);
        return JsonSerializer.SerializeToUtf8Bytes(marker, SyncJsonContext.Default.SyncLibraryMarker);
    }

    public static SyncLibraryMarker DeserializeLibraryMarker(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return JsonSerializer.Deserialize(bytes, SyncJsonContext.Default.SyncLibraryMarker)
                ?? throw new SyncManifestFormatException("Library marker is empty.");
        }
        catch (JsonException ex)
        {
            throw new SyncManifestFormatException($"Library marker is not valid JSON: {ex.Message}");
        }
    }

    private static byte[] WriteCanonical(SyncManifest manifest, string hmacValue)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", manifest.SchemaVersion);
            writer.WriteString("libraryId", manifest.LibraryId);
            writer.WriteString("mode", manifest.Mode);
            if (manifest.ShardDeviceId is not null)
            {
                writer.WriteString("shardDeviceId", manifest.ShardDeviceId);
                writer.WriteBoolean("retired", manifest.Retired);
            }

            writer.WriteString("keyFingerprint", manifest.KeyFingerprint);
            writer.WriteNumber("manifestRevision", manifest.ManifestRevision);
            if (manifest.PrevManifestHash is null)
            {
                writer.WriteNull("prevManifestHash");
            }
            else
            {
                writer.WriteString("prevManifestHash", manifest.PrevManifestHash);
            }

            writer.WriteNumber("tombstoneHorizon", manifest.TombstoneHorizon);

            writer.WritePropertyName("keyMaterial");
            if (manifest.KeyMaterial is null)
            {
                writer.WriteNullValue();
            }
            else
            {
                writer.WriteRawValue(JsonSerializer.SerializeToUtf8Bytes(
                    SortedExtensionCopy(manifest.KeyMaterial),
                    SyncJsonContext.Default.SyncKeyMaterial));
            }

            writer.WritePropertyName("descriptors");
            writer.WriteStartArray();
            foreach (var descriptor in manifest.Descriptors
                         .OrderBy(d => d.ObjectType, StringComparer.Ordinal)
                         .ThenBy(d => d.ObjectId, StringComparer.Ordinal))
            {
                writer.WriteRawValue(JsonSerializer.SerializeToUtf8Bytes(
                    SortedExtensionCopy(descriptor),
                    SyncJsonContext.Default.SyncObjectDescriptor));
            }

            writer.WriteEndArray();

            writer.WritePropertyName("tombstones");
            writer.WriteStartArray();
            foreach (var tombstone in manifest.Tombstones
                         .OrderBy(t => t.ObjectType, StringComparer.Ordinal)
                         .ThenBy(t => t.ObjectId, StringComparer.Ordinal))
            {
                writer.WriteRawValue(JsonSerializer.SerializeToUtf8Bytes(
                    SortedExtensionCopy(tombstone),
                    SyncJsonContext.Default.SyncTombstoneRecord));
            }

            writer.WriteEndArray();

            writer.WritePropertyName("conflicts");
            writer.WriteStartArray();
            foreach (var conflict in manifest.Conflicts
                         .OrderBy(c => c.ObjectType, StringComparer.Ordinal)
                         .ThenBy(c => c.ObjectId, StringComparer.Ordinal)
                         .ThenBy(c => c.WinnerHash, StringComparer.Ordinal)
                         .ThenBy(c => c.LoserHash, StringComparer.Ordinal))
            {
                writer.WriteRawValue(JsonSerializer.SerializeToUtf8Bytes(
                    SortedExtensionCopy(conflict),
                    SyncJsonContext.Default.SyncConflictRecord));
            }

            writer.WriteEndArray();

            writer.WritePropertyName("resolvedConflicts");
            writer.WriteStartArray();
            foreach (var resolved in manifest.ResolvedConflicts
                         .OrderBy(r => r.ObjectType, StringComparer.Ordinal)
                         .ThenBy(r => r.ObjectId, StringComparer.Ordinal)
                         .ThenBy(r => r.WinnerHash, StringComparer.Ordinal)
                         .ThenBy(r => r.LoserHash, StringComparer.Ordinal))
            {
                writer.WriteRawValue(JsonSerializer.SerializeToUtf8Bytes(
                    resolved, SyncJsonContext.Default.SyncResolvedConflictKey));
            }

            writer.WriteEndArray();

            writer.WritePropertyName("ext");
            writer.WriteStartObject();
            foreach (var (key, value) in manifest.Extension.OrderBy(
                         pair => pair.Key, StringComparer.Ordinal))
            {
                writer.WritePropertyName(key);
                writer.WriteRawValue(value.GetRawText());
            }

            writer.WriteEndObject();

            writer.WriteString("hmac", hmacValue);
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    // Nested extension bags serialize in dictionary order; sort
    // them so the canonical form does not depend on the order a
    // previous writer happened to emit.
    private static SyncObjectDescriptor SortedExtensionCopy(SyncObjectDescriptor value) =>
        value.ExtensionData is null ? value : value with { ExtensionData = Sorted(value.ExtensionData) };

    private static SyncTombstoneRecord SortedExtensionCopy(SyncTombstoneRecord value) =>
        value.ExtensionData is null ? value : value with { ExtensionData = Sorted(value.ExtensionData) };

    private static SyncConflictRecord SortedExtensionCopy(SyncConflictRecord value) =>
        value.ExtensionData is null ? value : value with { ExtensionData = Sorted(value.ExtensionData) };

    internal static SyncKeyMaterial SortedExtensionCopy(SyncKeyMaterial value) =>
        value.ExtensionData is null ? value : value with { ExtensionData = Sorted(value.ExtensionData) };

    private static Dictionary<string, JsonElement> Sorted(Dictionary<string, JsonElement> bag) =>
        bag.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

    private static int RequiredInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element)
            || element.ValueKind != JsonValueKind.Number
            || !element.TryGetInt32(out var value))
        {
            throw new SyncManifestFormatException($"Manifest field '{name}' is missing or not an integer.");
        }

        return value;
    }

    private static long RequiredLong(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element)
            || element.ValueKind != JsonValueKind.Number
            || !element.TryGetInt64(out var value))
        {
            throw new SyncManifestFormatException($"Manifest field '{name}' is missing or not an integer.");
        }

        return value;
    }

    private static long OptionalLong(JsonElement root, string name) =>
        root.TryGetProperty(name, out var element)
        && element.ValueKind == JsonValueKind.Number
        && element.TryGetInt64(out var value)
            ? value
            : 0;

    private static string RequiredString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element)
            || element.ValueKind != JsonValueKind.String)
        {
            throw new SyncManifestFormatException($"Manifest field '{name}' is missing or not a string.");
        }

        return element.GetString() ?? "";
    }

    private static string? OptionalString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var element)
        && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;

    private static T? OptionalObject<T>(
        JsonElement root, string name, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
        where T : class
    {
        if (!root.TryGetProperty(name, out var element)
            || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        try
        {
            return element.Deserialize(typeInfo);
        }
        catch (JsonException ex)
        {
            throw new SyncManifestFormatException($"Manifest field '{name}' is malformed: {ex.Message}");
        }
    }

    private static List<T> OptionalList<T>(
        JsonElement root, string name, System.Text.Json.Serialization.Metadata.JsonTypeInfo<List<T>> typeInfo)
    {
        if (!root.TryGetProperty(name, out var element)
            || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return [];
        }

        try
        {
            return element.Deserialize(typeInfo) ?? [];
        }
        catch (JsonException ex)
        {
            throw new SyncManifestFormatException($"Manifest field '{name}' is malformed: {ex.Message}");
        }
    }
}

/// <summary>
/// Local rollback watermark (M2/S2): the highest manifest
/// revision this install has accepted, plus the SHA-256 hex of
/// that manifest file's raw bytes. Sharded mode keeps one per
/// shardDeviceId (S2/S4); central mode one per server binding.
/// Persisted in SyncMeta by B2.
/// </summary>
public sealed record ManifestWatermark(long Revision, string FileSha256Hex);

public enum ManifestAcceptance
{
    /// <summary>Verified; may merge and may write the next revision.</summary>
    Accepted,

    /// <summary>Schema newer than this build: readable, never rewritten — prompt upgrade (M2).</summary>
    AcceptedReadOnlyUnknownSchema,

    /// <summary>HMAC mismatch: tampered or wrong key. Stop sync, local data untouched.</summary>
    RejectedHmacMismatch,

    /// <summary>Revision behind (or forked at) the local watermark: a replayed old manifest. Stop sync.</summary>
    RejectedRollback,

    /// <summary>The prev-hash chain does not link to the watermarked predecessor. Stop sync.</summary>
    RejectedChainMismatch,

    /// <summary>Structurally invalid (revision &lt; 1, missing prev hash past the first revision, …).</summary>
    RejectedMalformed,
}

public sealed record ManifestValidationResult(ManifestAcceptance Acceptance)
{
    public bool CanMerge => Acceptance is ManifestAcceptance.Accepted
        or ManifestAcceptance.AcceptedReadOnlyUnknownSchema;

    public bool CanWrite => Acceptance == ManifestAcceptance.Accepted;
}

/// <summary>
/// Manifest integrity gate (plan M2, sign-off S2). Order matters:
/// structure first, then HMAC (a tampered manifest is rejected
/// whatever its revision claims), then schema writability, then
/// the rollback watermark and prev-hash chain. A revision gap
/// (jump of more than one past the watermark) is accepted — the
/// intermediate links are simply unseen; forging a higher
/// revision still requires the sync key for the HMAC.
/// </summary>
public static class SyncManifestValidator
{
    public static ManifestValidationResult Validate(
        SyncManifest manifest,
        ReadOnlySpan<byte> manifestFileBytes,
        ReadOnlySpan<byte> syncKey,
        ManifestWatermark? watermark)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        if (manifest.ManifestRevision < 1
            || (manifest.ManifestRevision > 1 && string.IsNullOrEmpty(manifest.PrevManifestHash))
            || (manifest.ManifestRevision == 1 && manifest.PrevManifestHash is not null)
            || string.IsNullOrEmpty(manifest.LibraryId)
            || manifest.Mode is not (SyncMode.Central or SyncMode.Sharded))
        {
            return new ManifestValidationResult(ManifestAcceptance.RejectedMalformed);
        }

        if (!SyncManifestCodec.VerifyHmac(manifest, syncKey))
        {
            return new ManifestValidationResult(ManifestAcceptance.RejectedHmacMismatch);
        }

        if (!SyncManifest.SupportsSchema(manifest.SchemaVersion))
        {
            return new ManifestValidationResult(
                ManifestAcceptance.AcceptedReadOnlyUnknownSchema);
        }

        if (watermark is not null)
        {
            if (manifest.ManifestRevision < watermark.Revision)
            {
                return new ManifestValidationResult(ManifestAcceptance.RejectedRollback);
            }

            if (manifest.ManifestRevision == watermark.Revision
                && !string.Equals(
                    SyncKeyDerivation.Sha256Hex(manifestFileBytes),
                    watermark.FileSha256Hex,
                    StringComparison.Ordinal))
            {
                // Same revision, different bytes: a fork or a
                // replay with edits — never silently accept.
                return new ManifestValidationResult(ManifestAcceptance.RejectedRollback);
            }

            if (manifest.ManifestRevision == watermark.Revision + 1
                && !string.Equals(
                    manifest.PrevManifestHash, watermark.FileSha256Hex, StringComparison.Ordinal))
            {
                return new ManifestValidationResult(ManifestAcceptance.RejectedChainMismatch);
            }
        }

        return new ManifestValidationResult(ManifestAcceptance.Accepted);
    }

    /// <summary>
    /// Cross-check after joining / on every sync (S5): the
    /// manifest's libraryId/mode/keyFingerprint must agree with
    /// <c>library.json</c> (and, for an already-joined install,
    /// with the SyncMeta binding). Any disagreement stops sync —
    /// it means the directory was swapped or re-initialized under
    /// us.
    /// </summary>
    public static bool IsConsistentWithLibrary(
        SyncManifest manifest, SyncLibraryMarker marker, SyncServerBinding? binding = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(marker);
        if (!string.Equals(manifest.LibraryId, marker.LibraryId, StringComparison.Ordinal)
            || !string.Equals(manifest.Mode, marker.Mode, StringComparison.Ordinal)
            || !string.Equals(manifest.KeyFingerprint, marker.KeyFingerprint, StringComparison.Ordinal))
        {
            return false;
        }

        return binding is null
            || ((binding.LibraryId is null
                    || string.Equals(binding.LibraryId, marker.LibraryId, StringComparison.Ordinal))
                && (binding.Mode is null
                    || string.Equals(binding.Mode, marker.Mode, StringComparison.Ordinal))
                && (binding.KeyFingerprint is null
                    || string.Equals(
                        binding.KeyFingerprint, marker.KeyFingerprint, StringComparison.Ordinal)));
    }
}

/// <summary>
/// Persistence seam for rollback watermarks (B2 backs this with
/// SyncMeta). Keyed by server binding fingerprint, plus the
/// shard device id in sharded mode (S2: per-shard watermarks).
/// </summary>
public interface IManifestWatermarkStore
{
    Task<ManifestWatermark?> LoadAsync(
        string serverBindingFingerprint, string? shardDeviceId,
        CancellationToken cancellationToken = default);

    Task SaveAsync(
        string serverBindingFingerprint, string? shardDeviceId, ManifestWatermark watermark,
        CancellationToken cancellationToken = default);
}

/// <summary>In-memory watermark store for tests and the probe harness; B2 replaces it with SyncMeta.</summary>
public sealed class InMemoryManifestWatermarkStore : IManifestWatermarkStore
{
    private readonly Dictionary<string, ManifestWatermark> _watermarks = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    public Task<ManifestWatermark?> LoadAsync(
        string serverBindingFingerprint, string? shardDeviceId,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return Task.FromResult(
                _watermarks.GetValueOrDefault(Key(serverBindingFingerprint, shardDeviceId)));
        }
    }

    public Task SaveAsync(
        string serverBindingFingerprint, string? shardDeviceId, ManifestWatermark watermark,
        CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            _watermarks[Key(serverBindingFingerprint, shardDeviceId)] = watermark;
        }

        return Task.CompletedTask;
    }

    private static string Key(string binding, string? shard) => binding + "|" + (shard ?? "");
}

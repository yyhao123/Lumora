namespace Shiguang.Core.Sync;

/// <summary>Which section of the enable-sync disclosure page an item belongs to (visual spec 03, order frozen).</summary>
public enum SyncDisclosureSection
{
    /// <summary>服务端看不到 (green card first — the reassurance anchor).</summary>
    Ciphertext,

    /// <summary>服务端明文可见 (amber dots, item by item).</summary>
    Plaintext,

    /// <summary>还需知道 (offline guessing, hash confirmability, server-side residue, accounting/vault lines).</summary>
    Risks,
}

/// <summary>
/// One disclosure line. <see cref="DtoFields"/> names every wire
/// field this line accounts for, as <c>DtoType.jsonField</c> —
/// the B3 对账 test reflects over the sync DTOs and fails when a
/// field exists that no disclosure line covers (plan M7:
/// 字段增删同步改文案，入 CR 检查单）. <see cref="ResourceKey"/>
/// is the localized copy the confirmation page renders.
/// </summary>
public sealed record SyncDisclosureItem(
    string Id,
    SyncDisclosureSection Section,
    string ResourceKey,
    IReadOnlyList<string> DtoFields);

/// <summary>
/// The M7 disclosure catalogue, frozen against the DTO field
/// set. Decisions baked in (韩峻定稿 2026-12-14): the settings
/// whitelist is editor/theme 6 keys + default-template pointer
/// only — nickname and reminder copy are user text and never
/// sync, reminder times stay device-local; attachments sync by
/// default with full disclosure and no separate opt-in switch.
/// </summary>
public static class SyncDisclosure
{
    public static readonly IReadOnlyList<SyncDisclosureItem> Items =
    [
        // ---- ① 服务端看不到 ----
        new("body-ciphertext", SyncDisclosureSection.Ciphertext,
            "Sync.Disclosure.BodyCiphertext",
            ["SyncEntryPayload.contentEnvelope", "SyncEntryPayload.encryption",
             "SyncEncryptionInfo.alg", "SyncEncryptionInfo.keyVersion"]),
        new("template-body-ciphertext", SyncDisclosureSection.Ciphertext,
            "Sync.Disclosure.TemplateBodyCiphertext",
            ["SyncTemplatePayload.contentEnvelope", "SyncTemplatePayload.encryption"]),
        new("password-itself", SyncDisclosureSection.Ciphertext,
            "Sync.Disclosure.PasswordItself",
            []),
        // Stage 2: attachment ciphertext under random object ids,
        // metadata (name/type/size/hash/wrapped DEK) inside the
        // encrypted envelope — the server cannot read the file or
        // confirm a known file against its name.
        new("attachments-ciphertext", SyncDisclosureSection.Ciphertext,
            "Sync.Disclosure.AttachmentsCiphertext",
            ["SyncEntryPayload.attachments", "SyncAttachmentRef.obj",
             "SyncAttachmentRef.enc"]),

        // ---- ② 服务端明文可见 ----
        new("entry-metadata", SyncDisclosureSection.Plaintext,
            "Sync.Disclosure.EntryMetadata",
            ["SyncEntryPayload.title", "SyncEntryPayload.diaryDate",
             "SyncEntryPayload.mood", "SyncEntryPayload.weather",
             "SyncEntryPayload.editorMode", "SyncEntryPayload.isPinned",
             "SyncEntryPayload.isFavorite", "SyncEntryPayload.deletedAt",
             "SyncEntryPayload.directoryId", "SyncEntryPayload.source"]),
        new("names", SyncDisclosureSection.Plaintext,
            "Sync.Disclosure.Names",
            ["SyncCategoryPayload.name", "SyncEntryPayload.tags",
             "SyncBookPayload.name", "SyncTemplatePayload.name",
             "SyncDirectoryPayload.name", "SyncDirectoryPayload.purpose"]),
        new("attachments-missing-flag", SyncDisclosureSection.Plaintext,
            "Sync.Disclosure.AttachmentsMissingFlag",
            ["SyncAttachmentRef.missing"]),
        new("counts-and-times", SyncDisclosureSection.Plaintext,
            "Sync.Disclosure.CountsAndTimes",
            ["SyncEntryPayload.wordCount", "SyncEntryPayload.createdAt",
             "SyncEntryPayload.updatedAt", "SyncTemplatePayload.createdAt",
             "SyncTemplatePayload.updatedAt", "SyncTemplatePayload.sortOrder",
             "SyncCategoryPayload.createdAt", "SyncCategoryPayload.sortOrder",
             "SyncBookPayload.createdAt",
             "SyncDirectoryPayload.kind", "SyncDirectoryPayload.sortOrder",
             "SyncDirectoryPayload.isDefault", "SyncDirectoryPayload.icon",
             "SyncDirectoryPayload.color", "SyncDirectoryPayload.createdAt",
             "SyncDirectoryPayload.deletedAt"]),
        new("settings-whitelist", SyncDisclosureSection.Plaintext,
            "Sync.Disclosure.SettingsWhitelist",
            ["SyncSettingPayload.key", "SyncSettingPayload.vt",
             "SyncSettingPayload.v", "SyncDefaultTemplatePayload.kind",
             "SyncDefaultTemplatePayload.id", "SyncDefaultTemplatePayload.key"]),
        new("ids-and-rhythm", SyncDisclosureSection.Plaintext,
            "Sync.Disclosure.IdsAndRhythm",
            ["SyncEntryPayload.id", "SyncEntryPayload.bookId",
             "SyncEntryPayload.categoryId", "SyncTemplatePayload.id",
             "SyncCategoryPayload.id", "SyncCategoryPayload.bookId",
             "SyncBookPayload.id", "SyncDirectoryPayload.id",
             "SyncDirectoryPayload.parentId",
             "SyncObjectDescriptor.t", "SyncObjectDescriptor.id",
             "SyncObjectDescriptor.h", "SyncObjectDescriptor.p",
             "SyncObjectDescriptor.d", "SyncObjectDescriptor.hlc",
             "SyncObjectDescriptor.del", "SyncObjectDescriptor.disp",
             "SyncObjectDescriptor.pl",
             "SyncTombstoneRecord.t", "SyncTombstoneRecord.id",
             "SyncTombstoneRecord.lastHash", "SyncTombstoneRecord.deletedHlc",
             "SyncTombstoneRecord.deviceId",
             "SyncConflictRecord.t", "SyncConflictRecord.id",
             "SyncConflictRecord.winnerHash", "SyncConflictRecord.loserHash",
             "SyncConflictRecord.loserDeviceId", "SyncConflictRecord.loserTitle",
             "SyncConflictRecord.detectedHlc", "SyncConflictRecord.loserPayload",
             "SyncResolvedConflictKey.t", "SyncResolvedConflictKey.id",
             "SyncResolvedConflictKey.winnerHash", "SyncResolvedConflictKey.loserHash"]),

        // ---- ③ 还需知道 ----
        new("offline-password-guessing", SyncDisclosureSection.Risks,
            "Sync.Disclosure.OfflineGuessing",
            ["SyncKeyMaterial.wrappedKeyGeneration", "SyncKeyMaterial.formatVersion",
             "SyncKeyMaterial.keyVersion", "SyncKeyMaterial.kdfParameters",
             "SyncKeyMaterial.wrappedDiaryKey", "SyncKeyMaterial.verificationBlob",
             "SyncKeyMaterial.changedByDeviceId", "SyncKeyMaterial.changedAt",
             "SyncLibraryMarker.libraryId", "SyncLibraryMarker.keyFingerprint",
             "SyncLibraryMarker.mode", "SyncLibraryMarker.schemaVersion"]),
        new("attachment-size-and-rhythm", SyncDisclosureSection.Risks,
            "Sync.Disclosure.AttachmentSizeRhythm",
            []),
        new("server-residue", SyncDisclosureSection.Risks,
            "Sync.Disclosure.ServerResidue",
            []),
        // Unified single-entry sync (2026-12-19): the master switch
        // covers diary + accounting + vault, so the one-time
        // disclosure names the other two lines' boundaries too.
        // (Diary DTO对账 only — accounting/vault wire fields are
        // covered by their own disclosure catalogues, rendered
        // alongside on the same page.)
        new("accounting-included", SyncDisclosureSection.Risks,
            "Sync.Disclosure.AccountingIncluded",
            []),
        new("vault-included", SyncDisclosureSection.Risks,
            "Sync.Disclosure.VaultIncluded",
            []),
        // Publish-order policy (schema 2): last-sync wins,
        // the other version is overwritten and unrecoverable.
        // Same sentence the status page shows permanently.
        new("publish-order-overwrite", SyncDisclosureSection.Risks,
            "Sync.PublishOrder.Note",
            []),
    ];

    /// <summary>Every DTO field accounted for, for the 对账 test.</summary>
    public static IReadOnlySet<string> CoveredDtoFields =>
        Items.SelectMany(item => item.DtoFields).ToHashSet(StringComparer.Ordinal);
}

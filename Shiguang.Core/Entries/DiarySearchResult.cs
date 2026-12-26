namespace Shiguang.Core.Entries;

/// <summary>
/// One search hit. <see cref="Preview"/> is a plain-text snippet centered on
/// the first keyword occurrence when the body matched, so the UI can
/// highlight the keyword inside it.
///
/// Phase 3 B4 (plan §六.3/§六.4): <see cref="IsEncrypted"/> marks a
/// ciphertext row — its preview is empty while locked (the UI renders
/// the 「已加密」 mark instead) and built from decrypted plaintext
/// while unlocked; <see cref="DecryptionFailed"/> marks a row whose
/// ciphertext fails authentication (the UI renders 「无法解密」).
/// Neither flag is ever derived from ciphertext bytes.
/// </summary>
public sealed record DiarySearchResult(
    Guid EntryId,
    string Title,
    string Preview,
    DateOnly DiaryDate,
    string? Mood,
    DateTimeOffset UpdatedAt,
    bool IsEncrypted = false,
    bool DecryptionFailed = false,
    // Search always spans every directory; the owning directory
    // rides along so results can be labelled with it.
    Guid DirectoryId = default,
    string DirectoryName = "");
